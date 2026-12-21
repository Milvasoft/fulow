using Azure.Core;
using Azure.Identity;
using Google;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Bigquery.v2.Data;
using Google.Cloud.BigQuery.V2;
using Milvasoft.Fulow.Sdk.Worker.Abstractions;
using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using SqlWorker.Jobs;
using SqlWorker.Options;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace SqlWorker.Services;

/// <summary>
/// Runs SQL jobs on the warehouses that are not ADO.NET databases: BigQuery and Databricks SQL warehouses.
/// </summary>
public interface IWarehouseRunners
{
    /// <summary>
    /// Runs the job's query and returns the job's JSON result.
    /// </summary>
    Task<string> RunAsync(SqlConnectionConfig connection, SqlJobData jobData, SqlRewrittenQuery query, int timeoutSeconds, IJobContext context);
}

/// <summary>
/// Default <see cref="IWarehouseRunners"/>.
/// </summary>
public sealed class WarehouseRunners : IWarehouseRunners, IDisposable
{
    // The Azure Databricks resource; a token for it signs in to any Azure Databricks workspace the principal may use.
    private const string AzureDatabricksScope = "2ff814a6-3304-4ab8-85cb-cd0e6f879c1d/.default";

    private readonly HttpClient _http = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromMinutes(5) };
    private readonly ConcurrentDictionary<string, TokenCredential> _azureCredentials = new();
    private readonly ConcurrentDictionary<string, (string Token, DateTimeOffset ExpiresAt)> _oauthTokens = new();

    /// <inheritdoc/>
    public Task<string> RunAsync(SqlConnectionConfig connection, SqlJobData jobData, SqlRewrittenQuery query, int timeoutSeconds, IJobContext context)
    {
        var maxRows = SqlStatementGuard.GetEffectiveMaxRows(jobData.MaxRows, connection.MaxRowsHardLimit);

        return connection.Provider switch
        {
            SqlProviderType.Databricks => new DatabricksSqlRunner(_http, GetDatabricksTokenAsync)
                                              .RunAsync(DatabricksConnectionInfo.Parse(connection.ConnectionString), query, jobData.QueryType, maxRows, connection.MaxResultBytes, timeoutSeconds, context),
            SqlProviderType.BigQuery => RunBigQueryAsync(BigQueryConnectionInfo.Parse(connection.ConnectionString), connection.ReadOnly, query, jobData.QueryType, maxRows, connection.MaxResultBytes, timeoutSeconds, context),
            _ => throw new PermanentJobException($"{connection.Provider} has no warehouse runner.")
        };
    }

    #region Databricks

    private async Task<string> GetDatabricksTokenAsync(DatabricksConnectionInfo connection, CancellationToken cancellationToken)
    {
        switch (connection.Authentication)
        {
            case DatabricksAuthentication.Token:
                return connection.Token;

            case DatabricksAuthentication.OAuth:
                return await GetDatabricksOAuthTokenAsync(connection, cancellationToken);

            default:
                var key = $"{connection.Authentication}|{connection.TenantId}|{connection.ClientId}|{connection.ClientSecret?.GetHashCode()}";
                var credential = _azureCredentials.GetOrAdd(key, _ => connection.Authentication switch
                {
                    DatabricksAuthentication.ServicePrincipal => new ClientSecretCredential(connection.TenantId, connection.ClientId, connection.ClientSecret),
                    DatabricksAuthentication.ManagedIdentity => string.IsNullOrWhiteSpace(connection.ClientId)
                        ? new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned)
                        : new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(connection.ClientId)),
                    _ => new DefaultAzureCredential(),
                });

                try
                {
                    var token = await credential.GetTokenAsync(new TokenRequestContext([AzureDatabricksScope]), cancellationToken);
                    return token.Token;
                }
                catch (AuthenticationFailedException ex)
                {
                    throw new PermanentJobException($"Microsoft Entra ID sign-in for Databricks failed: {ex.Message}");
                }
        }
    }

    /// <summary>
    /// Databricks OAuth machine-to-machine: client credentials at the workspace's /oidc/v1/token, cached until shortly before expiry.
    /// </summary>
    private async Task<string> GetDatabricksOAuthTokenAsync(DatabricksConnectionInfo connection, CancellationToken cancellationToken)
    {
        var key = $"{connection.Host}|{connection.ClientId}|{connection.ClientSecret.GetHashCode()}";

        if (_oauthTokens.TryGetValue(key, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2))
            return cached.Token;

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(connection.Host, "/oidc/v1/token"))
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials", ["scope"] = "all-apis" }),
        };

        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{connection.ClientId}:{connection.ClientSecret}")));

        using var response = await _http.SendAsync(request, cancellationToken);

        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new PermanentJobException($"Databricks OAuth sign-in failed ({(int)response.StatusCode}). Check ClientId and ClientSecret.");

        response.EnsureSuccessStatusCode();

        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var token = body?["access_token"]?.GetValue<string>() ?? throw new InvalidOperationException("Databricks OAuth returned no access token.");
        var lifetime = body["expires_in"]?.GetValue<int>() ?? 3600;

        _oauthTokens[key] = (token, DateTimeOffset.UtcNow.AddSeconds(lifetime));

        return token;
    }

    #endregion

    #region BigQuery

    private static async Task<string> RunBigQueryAsync(BigQueryConnectionInfo info,
                                                       bool readOnly,
                                                       SqlRewrittenQuery query,
                                                       SqlQueryType queryType,
                                                       int maxRows,
                                                       long maxResultBytes,
                                                       int timeoutSeconds,
                                                       IJobContext context)
    {
        using var timeout = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, timeout.Token);

        if (timeoutSeconds > 0)
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        var cancellationToken = linked.Token;

        var credential = await CreateGoogleCredentialAsync(info, cancellationToken);
        using var client = await BigQueryClient.CreateAsync(info.ProjectId, credential);

        var parameters = query.Parameters.Select(ToBigQueryParameter).ToList();

        QueryOptions Options(bool dryRun) => new()
        {
            DryRun = dryRun,
            DefaultDataset = string.IsNullOrWhiteSpace(info.DefaultDataset) ? null : ParseDataset(info.ProjectId, info.DefaultDataset),
            MaximumBytesBilled = info.MaximumBytesBilled,
            JobLocation = info.Location,
            ParameterMode = BigQueryParameterMode.Named,
        };

        BigQueryJob job = null;

        try
        {
            if (readOnly)
            {
                // BigQuery says what the statement is without running it: the read-only check does not rest on parsing alone.
                var dryRun = await client.CreateQueryJobAsync(query.Sql, parameters, Options(true), cancellationToken);
                var statementType = dryRun.Resource?.Statistics?.Query?.StatementType;

                if (!string.Equals(statementType, "SELECT", StringComparison.OrdinalIgnoreCase))
                    throw new PermanentJobException($"The BigQuery connection is read-only, and this is a {statementType ?? "statement of unknown type"}, not a SELECT.");
            }

            job = await client.CreateQueryJobAsync(query.Sql, parameters, Options(false), cancellationToken);

            context.LogInformation($"BigQuery job {job.Reference.JobId} started in project {info.ProjectId}");

            var results = await job.GetQueryResultsAsync(new GetQueryResultsOptions { Timeout = timeoutSeconds > 0 ? TimeSpan.FromSeconds(timeoutSeconds) : null }, cancellationToken);

            var finished = job;
            job = null; // done: nothing to cancel any more

            switch (queryType)
            {
                case SqlQueryType.NonQuery:
                {
                    var affected = results.NumDmlAffectedRows ?? 0;

                    context.LogInformation($"NonQuery executed: {affected} row(s) affected");

                    return SqlResults.NonQuery(affected);
                }

                case SqlQueryType.Scalar:
                {
                    object value = null;

                    await foreach (var row in results.GetRowsAsync().WithCancellation(cancellationToken))
                    {
                        value = results.Schema.Fields.Count > 0 ? row[0] : null;
                        break;
                    }

                    context.LogInformation($"Scalar executed: {value ?? "null"}");

                    return SqlResults.Scalar(value);
                }

                default:
                {
                    var rows = new SqlRowCollector(maxRows, maxResultBytes);
                    var names = results.Schema.Fields.Select(f => f.Name).ToList();

                    await foreach (var row in results.GetRowsAsync().WithCancellation(cancellationToken))
                    {
                        var values = new Dictionary<string, object>(StringComparer.Ordinal);

                        for (var i = 0; i < names.Count; i++)
                            values[names[i]] = SqlValueNormalizer.Normalize(row[i]);

                        if (!rows.Add(values))
                            break;
                    }

                    context.LogInformation($"Reader executed: {rows.Rows.Count} row(s) returned{(maxRows > 0 ? $" (max: {maxRows})" : "")}{(rows.Truncated ? " (truncated)" : "")} (job {finished.Reference.JobId})");

                    return SqlResults.Reader(rows);
                }
            }
        }
        catch (OperationCanceledException) when (job != null)
        {
            try
            {
                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await client.CancelJobAsync(job.Reference, cancellationToken: cancel.Token);
            }
            catch (Exception)
            {
                // Best effort
            }

            if (timeout.IsCancellationRequested && !context.CancellationToken.IsCancellationRequested)
                throw new TimeoutException($"The BigQuery job did not finish within {timeoutSeconds} seconds and was cancelled.");

            throw;
        }
        catch (GoogleApiException ex) when (ex.HttpStatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            // Invalid query, no access, missing table, bytes-billed limit reached: a retry gives the same answer.
            throw new PermanentJobException($"BigQuery: {ex.Error?.Message ?? ex.Message}", ex);
        }
    }

    private static async Task<GoogleCredential> CreateGoogleCredentialAsync(BigQueryConnectionInfo info, CancellationToken cancellationToken)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(info.CredentialsJson))
                return CredentialFactory.FromJson<GoogleCredential>(info.CredentialsJson);

            if (!string.IsNullOrWhiteSpace(info.CredentialsFile))
                return await CredentialFactory.FromFileAsync<GoogleCredential>(info.CredentialsFile, cancellationToken);

            return await GoogleCredential.GetApplicationDefaultAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or Newtonsoft.Json.JsonException)
        {
            // The message names the problem (unknown type, missing file), not the key.
            throw new PermanentJobException($"The BigQuery credentials could not be read: {ex.Message}");
        }
    }

    private static DatasetReference ParseDataset(string projectId, string dataset)
    {
        var parts = dataset.Trim().Split('.', 2);

        return parts.Length == 2
            ? new DatasetReference { ProjectId = parts[0], DatasetId = parts[1] }
            : new DatasetReference { ProjectId = projectId, DatasetId = parts[0] };
    }

    /// <summary>
    /// A job parameter as a BigQuery named parameter.
    /// </summary>
    public static BigQueryParameter ToBigQueryParameter(SqlBoundParameter parameter) => ToBigQueryParameter(parameter.Name.TrimStart('@'), parameter.Value);

    private static BigQueryParameter ToBigQueryParameter(string name, object value) => value switch
    {
        null => new BigQueryParameter(name, BigQueryDbType.String, null),
        bool b => new BigQueryParameter(name, BigQueryDbType.Bool, b),
        int or long or short or byte => new BigQueryParameter(name, BigQueryDbType.Int64, Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)),
        double or float => new BigQueryParameter(name, BigQueryDbType.Float64, Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture)),
        decimal d => new BigQueryParameter(name, BigQueryDbType.Numeric, BigQueryNumeric.Parse(d.ToString(System.Globalization.CultureInfo.InvariantCulture))),
        DateTime dt => new BigQueryParameter(name, BigQueryDbType.Timestamp, dt),
        _ => new BigQueryParameter(name, BigQueryDbType.String, Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)),
    };

    #endregion

    /// <inheritdoc/>
    public void Dispose() => _http.Dispose();
}
