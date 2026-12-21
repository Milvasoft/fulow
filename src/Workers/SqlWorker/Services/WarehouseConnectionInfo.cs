using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SqlWorker.Services;

/// <summary>
/// A BigQuery connection, read from a connection string. Two forms are accepted:
/// <list type="bullet">
/// <item><c>ProjectId=my-project;Location=EU;DefaultDataset=analytics;MaximumBytesBilled=10000000000;CredentialsFile=/secrets/sa.json</c>
/// (or <c>CredentialsBase64=</c> the key file in base64; neither = Application Default Credentials, such as workload identity)</item>
/// <item>a JSON object: <c>{"projectId": "...", "location": "EU", "defaultDataset": "...", "maximumBytesBilled": 10000000000, "credentials": { ...key file... }}</c></item>
/// </list>
/// </summary>
public sealed class BigQueryConnectionInfo
{
    /// <summary>Project the query jobs run (and are billed) in.</summary>
    public string ProjectId { get; init; }

    /// <summary>Location of the jobs, e.g. EU or us-central1. Null = BigQuery decides.</summary>
    public string Location { get; init; }

    /// <summary>Dataset unqualified table names are looked up in, as <c>dataset</c> or <c>project.dataset</c>.</summary>
    public string DefaultDataset { get; init; }

    /// <summary>Most bytes a query may bill; it fails instead of going over. Null = no limit.</summary>
    public long? MaximumBytesBilled { get; init; }

    /// <summary>Credential JSON (service account key, external account for workload identity federation), or null.</summary>
    public string CredentialsJson { get; init; }

    /// <summary>Path of a credential file on the worker, or null.</summary>
    public string CredentialsFile { get; init; }

    /// <summary>
    /// Reads a connection string. Never puts the connection string or the credentials into an error message.
    /// </summary>
    public static BigQueryConnectionInfo Parse(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new PermanentJobException("The BigQuery connection string is empty.");

        var text = connectionString.Trim();

        BigQueryConnectionInfo info;

        if (text.StartsWith('{'))
        {
            JsonElement root;

            try
            {
                root = JsonDocument.Parse(text).RootElement;
            }
            catch (JsonException)
            {
                throw new PermanentJobException("The BigQuery connection string starts with '{' but is not valid JSON.");
            }

            info = new BigQueryConnectionInfo
            {
                ProjectId = StringOf(root, "projectId"),
                Location = StringOf(root, "location"),
                DefaultDataset = StringOf(root, "defaultDataset"),
                MaximumBytesBilled = Find(root, "maximumBytesBilled") is { ValueKind: JsonValueKind.Number } bytes ? bytes.GetInt64() : ParseLong(StringOf(root, "maximumBytesBilled")),
                CredentialsJson = Find(root, "credentials") switch
                {
                    { ValueKind: JsonValueKind.Object } credentials => credentials.GetRawText(),
                    { ValueKind: JsonValueKind.String } credentials => credentials.GetString(),
                    _ => null
                },
                CredentialsFile = StringOf(root, "credentialsFile"),
            };
        }
        else
        {
            var builder = Builder(text, "BigQuery");
            var base64 = Value(builder, "CredentialsBase64");
            string json = null;

            if (!string.IsNullOrWhiteSpace(base64))
            {
                try
                {
                    json = Encoding.UTF8.GetString(Convert.FromBase64String(base64.Trim()));
                }
                catch (FormatException)
                {
                    throw new PermanentJobException("CredentialsBase64 of the BigQuery connection string is not base64.");
                }
            }

            info = new BigQueryConnectionInfo
            {
                ProjectId = Value(builder, "ProjectId") ?? Value(builder, "Project"),
                Location = Value(builder, "Location"),
                DefaultDataset = Value(builder, "DefaultDataset") ?? Value(builder, "Dataset"),
                MaximumBytesBilled = ParseLong(Value(builder, "MaximumBytesBilled")),
                CredentialsJson = json ?? Value(builder, "CredentialsJson"),
                CredentialsFile = Value(builder, "CredentialsFile"),
            };
        }

        var projectId = info.ProjectId;

        if (string.IsNullOrWhiteSpace(projectId) && info.CredentialsJson != null)
        {
            // A service account key names its project.
            try
            {
                projectId = StringOf(JsonDocument.Parse(info.CredentialsJson).RootElement, "project_id");
            }
            catch (JsonException)
            {
                throw new PermanentJobException("The BigQuery credentials are not valid JSON.");
            }
        }

        if (string.IsNullOrWhiteSpace(projectId))
            throw new PermanentJobException("The BigQuery connection string needs ProjectId.");

        return new BigQueryConnectionInfo
        {
            ProjectId = projectId.Trim(),
            Location = info.Location,
            DefaultDataset = info.DefaultDataset,
            MaximumBytesBilled = info.MaximumBytesBilled,
            CredentialsJson = info.CredentialsJson,
            CredentialsFile = info.CredentialsFile,
        };
    }

    private static JsonElement? Find(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        }

        return null;
    }

    private static string StringOf(JsonElement root, string name) => Find(root, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static long? ParseLong(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return long.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number > 0
            ? number
            : throw new PermanentJobException("MaximumBytesBilled of the BigQuery connection string is not a positive whole number.");
    }

    internal static DbConnectionStringBuilder Builder(string connectionString, string database)
    {
        try
        {
            return new DbConnectionStringBuilder { ConnectionString = connectionString };
        }
        catch (ArgumentException)
        {
            throw new PermanentJobException($"The {database} connection string is not in key=value; form.");
        }
    }

    internal static string Value(DbConnectionStringBuilder builder, string key)
        => builder.TryGetValue(key, out var value) && value?.ToString() is { Length: > 0 } text ? text.Trim() : null;
}

/// <summary>
/// How the worker signs in to a Databricks workspace.
/// </summary>
public enum DatabricksAuthentication
{
    /// <summary>A personal access token (or any bearer token): <c>Token=</c>.</summary>
    Token,

    /// <summary>A Databricks service principal with an OAuth secret (machine-to-machine): <c>ClientId=</c>, <c>ClientSecret=</c>.</summary>
    OAuth,

    /// <summary>A Microsoft Entra ID service principal (Azure Databricks): <c>TenantId=</c>, <c>ClientId=</c>, <c>ClientSecret=</c>.</summary>
    ServicePrincipal,

    /// <summary>The managed identity of the worker's Azure host; <c>ClientId=</c> picks a user-assigned one.</summary>
    ManagedIdentity,

    /// <summary>Azure's default credential chain (environment, workload identity, managed identity, Azure CLI).</summary>
    Default,
}

/// <summary>
/// A Databricks SQL warehouse connection, read from a connection string such as
/// <c>Host=https://adb-123.4.azuredatabricks.net;WarehouseId=abc123;Token=dapi...;Catalog=main;Schema=sales</c> or, with Microsoft Entra ID,
/// <c>Host=...;WarehouseId=...;Authentication=ServicePrincipal;TenantId=...;ClientId=...;ClientSecret=...</c>.
/// </summary>
public sealed class DatabricksConnectionInfo
{
    /// <summary>Workspace URL.</summary>
    public Uri Host { get; init; }

    /// <summary>SQL warehouse id (the last part of its HTTP path, /sql/1.0/warehouses/&lt;id&gt;).</summary>
    public string WarehouseId { get; init; }

    /// <summary>Default catalog, or null.</summary>
    public string Catalog { get; init; }

    /// <summary>Default schema, or null.</summary>
    public string Schema { get; init; }

    /// <summary>How the worker signs in.</summary>
    public DatabricksAuthentication Authentication { get; init; }

    /// <summary>Personal access token.</summary>
    public string Token { get; init; }

    /// <summary>Entra tenant id.</summary>
    public string TenantId { get; init; }

    /// <summary>Client (application) id.</summary>
    public string ClientId { get; init; }

    /// <summary>Client secret.</summary>
    public string ClientSecret { get; init; }

    /// <summary>
    /// Reads a connection string. Never puts the connection string or the secrets into an error message.
    /// </summary>
    public static DatabricksConnectionInfo Parse(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new PermanentJobException("The Databricks connection string is empty.");

        var builder = BigQueryConnectionInfo.Builder(connectionString.Trim(), "Databricks");
        string Value(string key) => BigQueryConnectionInfo.Value(builder, key);

        var hostText = Value("Host") ?? Value("Server") ?? Value("Workspace");

        if (string.IsNullOrWhiteSpace(hostText))
            throw new PermanentJobException("The Databricks connection string needs Host (the workspace URL).");

        if (!hostText.Contains("://", StringComparison.Ordinal))
            hostText = "https://" + hostText;

        if (!Uri.TryCreate(hostText.TrimEnd('/'), UriKind.Absolute, out var host) || host.Scheme is not ("https" or "http"))
            throw new PermanentJobException("Host of the Databricks connection string is not a workspace URL.");

        var warehouseId = Value("WarehouseId");

        if (string.IsNullOrWhiteSpace(warehouseId) && Value("HttpPath") is { } httpPath)
            warehouseId = httpPath.TrimEnd('/').Split('/').LastOrDefault();

        if (string.IsNullOrWhiteSpace(warehouseId))
            throw new PermanentJobException("The Databricks connection string needs WarehouseId (or HttpPath=/sql/1.0/warehouses/<id>).");

        var token = Value("Token") ?? Value("Password") ?? Value("PWD");
        var authenticationText = Value("Authentication");
        DatabricksAuthentication authentication;

        if (string.IsNullOrWhiteSpace(authenticationText))
            authentication = token != null ? DatabricksAuthentication.Token : DatabricksAuthentication.Default;
        else if (!Enum.TryParse(authenticationText.Replace(" ", string.Empty), ignoreCase: true, out authentication) || !Enum.IsDefined(authentication))
            throw new PermanentJobException($"Authentication '{authenticationText}' of the Databricks connection string is not one of {string.Join(", ", Enum.GetNames<DatabricksAuthentication>())}.");

        var info = new DatabricksConnectionInfo
        {
            Host = host,
            WarehouseId = warehouseId.Trim(),
            Catalog = Value("Catalog"),
            Schema = Value("Schema"),
            Authentication = authentication,
            Token = token,
            TenantId = Value("TenantId"),
            ClientId = Value("ClientId"),
            ClientSecret = Value("ClientSecret"),
        };

        var missing = authentication switch
        {
            DatabricksAuthentication.Token when string.IsNullOrWhiteSpace(info.Token) => "Token",
            DatabricksAuthentication.OAuth when string.IsNullOrWhiteSpace(info.ClientId) || string.IsNullOrWhiteSpace(info.ClientSecret) => "ClientId and ClientSecret",
            DatabricksAuthentication.ServicePrincipal when string.IsNullOrWhiteSpace(info.TenantId) || string.IsNullOrWhiteSpace(info.ClientId) || string.IsNullOrWhiteSpace(info.ClientSecret) => "TenantId, ClientId and ClientSecret",
            _ => null
        };

        if (missing != null)
            throw new PermanentJobException($"Authentication={authentication} of the Databricks connection string needs {missing}.");

        return info;
    }
}
