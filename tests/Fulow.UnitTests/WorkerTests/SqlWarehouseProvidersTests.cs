using FluentAssertions;
using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using SqlWorker.Jobs;
using SqlWorker.Options;
using SqlWorker.Services;
using System.Numerics;
using System.Text;

namespace Fulow.UnitTests.WorkerTests;

[Trait("SQL Worker", "Warehouses: Synapse, Fabric, Snowflake, BigQuery, ClickHouse, DuckDB and Databricks.")]
public class SqlWarehouseProvidersTests
{
    private static Dictionary<string, object> Values(params (string Name, object Value)[] values) => values.ToDictionary(v => v.Name, v => v.Value);

    #region Parameters

    [Fact]
    public void Rewrite_ShouldLeaveAtNamesAlone_ForSqlServerFamilyAndPostgreSql()
    {
        foreach (var provider in new[] { SqlProviderType.SqlServer, SqlProviderType.AzureSynapse, SqlProviderType.MicrosoftFabric, SqlProviderType.PostgreSql, SqlProviderType.BigQuery })
        {
            var rewritten = SqlParameterRewriter.Rewrite("SELECT * FROM t WHERE id = @Id", provider, Values(("Id", 5)));

            rewritten.Sql.Should().Be("SELECT * FROM t WHERE id = @Id");
            rewritten.Parameters.Should().ContainSingle(p => p.Name == "Id" && (int)p.Value == 5);
        }
    }

    [Fact]
    public void Rewrite_ShouldBindByPosition_ForSnowflake_AndKeepStagesStringsAndComments()
    {
        var rewritten = SqlParameterRewriter.Rewrite(
            "SELECT '@Id', $1 FROM @my_stage -- @Id\nWHERE a = @Id AND b = @name OR c = @id",
            SqlProviderType.Snowflake,
            Values(("Id", 7), ("Name", "x")));

        rewritten.Sql.Should().Be("SELECT '@Id', $1 FROM @my_stage -- @Id\nWHERE a = ? AND b = ? OR c = ?");
        rewritten.Parameters.Select(p => (p.Name, p.Value)).Should().Equal(("1", (object)7), ("2", "x"), ("3", 7));
    }

    [Fact]
    public void Rewrite_ShouldUseDollarNames_ForDuckDb_OnceEach()
    {
        var rewritten = SqlParameterRewriter.Rewrite("SELECT @a + @a, 'C:\\' AS p, @b", SqlProviderType.DuckDb, Values(("a", 1), ("b", "x"), ("unused", 3)));

        rewritten.Sql.Should().Be("SELECT $a + $a, 'C:\\' AS p, $b");
        rewritten.Parameters.Select(p => p.Name).Should().Equal("a", "b");
    }

    [Fact]
    public void Rewrite_ShouldWriteTypedPlaceholders_ForClickHouse()
    {
        var rewritten = SqlParameterRewriter.Rewrite("SELECT * FROM t WHERE id = @id AND name = @name AND x = @x AND ok = @ok AND n = @n",
                                                      SqlProviderType.ClickHouse,
                                                      Values(("id", 42L), ("name", "a"), ("x", 1.5), ("ok", true), ("n", null)));

        rewritten.Sql.Should().Be("SELECT * FROM t WHERE id = {id:Int64} AND name = {name:String} AND x = {x:Float64} AND ok = {ok:Bool} AND n = {n:Nullable(String)}");
        rewritten.Parameters.Should().HaveCount(5);
    }

    [Fact]
    public void Rewrite_ShouldUseColonNames_WithTypes_ForDatabricks()
    {
        var rewritten = SqlParameterRewriter.Rewrite("SELECT * FROM `t@x` WHERE id = @id AND d = @day", SqlProviderType.Databricks, Values(("id", 3), ("day", "2026-01-31")));

        rewritten.Sql.Should().Be("SELECT * FROM `t@x` WHERE id = :id AND d = :day");
        rewritten.Parameters.Select(p => (p.Name, p.TypeName)).Should().Equal(("id", "INT"), ("day", "STRING"));
    }

    [Fact]
    public void Rewrite_ShouldRefuseParameterNamesThatAreNotPlain()
        => FluentActions.Invoking(() => SqlParameterRewriter.Rewrite("SELECT 1", SqlProviderType.Snowflake, Values(("a b", 1))))
                        .Should().Throw<PermanentJobException>().WithMessage("*a b*");

    #endregion

    #region Values

    [Fact]
    public void Normalize_ShouldTurnDriverTypesIntoJsonSafeValues()
    {
        SqlValueNormalizer.Normalize(new BigInteger(12)).Should().Be(12L);
        SqlValueNormalizer.Normalize(BigInteger.Parse("123456789012345678901234567890")).Should().Be("123456789012345678901234567890");
        SqlValueNormalizer.Normalize(Int128.MaxValue).Should().Be(Int128.MaxValue.ToString());
        SqlValueNormalizer.Normalize(ulong.MaxValue).Should().Be(ulong.MaxValue.ToString());
        SqlValueNormalizer.Normalize(DBNull.Value).Should().BeNull();
        SqlValueNormalizer.Normalize(System.Net.IPAddress.Loopback).Should().Be("127.0.0.1");
        SqlValueNormalizer.Normalize(new List<object> { 1, BigInteger.One }).Should().BeEquivalentTo(new List<object> { 1, 1L });
        SqlValueNormalizer.Normalize(Tuple.Create(1, "a")).Should().BeEquivalentTo(new List<object> { 1, "a" });
    }

    [Fact]
    public void RowCollector_ShouldStopAtTheRowLimit_AndMarkTruncated()
    {
        var rows = new SqlRowCollector(2, 0);

        rows.Add(new Dictionary<string, object> { ["a"] = 1 }).Should().BeTrue();
        rows.Add(new Dictionary<string, object> { ["a"] = 2 }).Should().BeTrue();
        rows.Add(new Dictionary<string, object> { ["a"] = 3 }).Should().BeFalse();

        rows.Truncated.Should().BeTrue();
        SqlResults.Reader(rows).Should().Be("""{"queryType":"Reader","rowCount":2,"data":[{"a":1},{"a":2}],"truncated":true,"success":true}""");
    }

    #endregion

    #region Guardrails

    [Theory]
    [InlineData(SqlProviderType.AzureSynapse, "SELECT 1 WAITFOR DELAY '00:00:05'", "WAITFOR")]
    [InlineData(SqlProviderType.MicrosoftFabric, "SELECT * INTO dbo.copy FROM dbo.t", "INTO")]
    [InlineData(SqlProviderType.Snowflake, "SELECT SYSTEM$CANCEL_ALL_QUERIES(1)", "SYSTEM$CANCEL_ALL_QUERIES")]
    [InlineData(SqlProviderType.ClickHouse, "SELECT * FROM url('http://169.254.169.254/', CSV)", "url")]
    [InlineData(SqlProviderType.Databricks, "SELECT reflect('java.lang.Runtime', 'getRuntime')", "reflect")]
    [InlineData(SqlProviderType.DuckDb, "SELECT 1; DROP TABLE t", "single statement")]
    [InlineData(SqlProviderType.BigQuery, "SELECT 1; DELETE FROM d.t WHERE true", "single statement")]
    public void ReadOnly_ShouldRefuseWritesAndEscapes_OnWarehouses(SqlProviderType provider, string sql, string expected)
        => SqlStatementGuard.FindReadOnlyViolation(sql, provider).Should().Contain(expected);

    [Theory]
    [InlineData(SqlProviderType.AzureSynapse, "SELECT TOP 10 * FROM [dbo].[FactSales]")]
    [InlineData(SqlProviderType.Snowflake, "SELECT $$it's -- fine$$ AS t, col FROM db.sch.t // note")]
    [InlineData(SqlProviderType.BigQuery, "SELECT * FROM `proj.ds.t` # comment")]
    [InlineData(SqlProviderType.ClickHouse, "SELECT count() FROM events WHERE d = today()")]
    [InlineData(SqlProviderType.DuckDb, "SELECT * FROM read_parquet('s3://bucket/x.parquet')")]
    [InlineData(SqlProviderType.Databricks, "SELECT * FROM main.sales.orders LIMIT 10")]
    public void ReadOnly_ShouldAllowPlainReads_OnWarehouses(SqlProviderType provider, string sql)
        => SqlStatementGuard.FindReadOnlyViolation(sql, provider).Should().BeNull();

    [Fact]
    public void EnsureAllowed_ShouldRefuseTransactions_WhereTheDatabaseHasNone()
        => FluentActions.Invoking(() => SqlStatementGuard.EnsureAllowed(new SqlJobData { Query = "SELECT 1", QueryType = SqlQueryType.Reader, UseTransaction = true },
                                                                         new SqlConnectionConfig { Provider = SqlProviderType.ClickHouse, ConnectionString = "Host=ch" }))
                        .Should().Throw<PermanentJobException>().WithMessage("*ClickHouse*UseTransaction*");

    [Fact]
    public void EnsureAllowed_ShouldRefuseStoredProcedureCommands_WhereProceduresAreCalledWithCall()
        => FluentActions.Invoking(() => SqlStatementGuard.EnsureAllowed(new SqlJobData { Query = "refresh", CommandType = SqlCommandType.StoredProcedure },
                                                                         new SqlConnectionConfig { Provider = SqlProviderType.Snowflake, ConnectionString = "account=x" }))
                        .Should().Throw<PermanentJobException>().WithMessage("*CALL*");

    [Theory]
    [InlineData("Active Directory Interactive")]
    [InlineData("active directory device code flow")]
    public void EnsureAllowed_ShouldRefuseEntraSignInsThatNeedAPerson(string mode)
        => FluentActions.Invoking(() => SqlStatementGuard.EnsureAllowed(new SqlJobData { Query = "SELECT 1", QueryType = SqlQueryType.Scalar },
                                                                         new SqlConnectionConfig { Provider = SqlProviderType.MicrosoftFabric, ConnectionString = $"Server=x.datawarehouse.fabric.microsoft.com;Authentication={mode};Database=wh" }))
                        .Should().Throw<PermanentJobException>().WithMessage("*Service Principal*");

    [Theory]
    [InlineData("Server=tcp:ws.sql.azuresynapse.net,1433;Database=dw;Authentication=Active Directory Service Principal;User ID=app-id;Password=secret")]
    [InlineData("Server=ws-ondemand.sql.azuresynapse.net;Database=lake;Authentication=Active Directory Managed Identity")]
    [InlineData("Server=x.datawarehouse.fabric.microsoft.com;Database=wh;Authentication=Active Directory Default")]
    [InlineData("Server=ws.sql.azuresynapse.net;Database=dw;User ID=loader;Password=secret")]
    public void EnsureAllowed_ShouldAcceptWorkerSignIns_OnSynapseAndFabric(string connectionString)
        => FluentActions.Invoking(() => SqlStatementGuard.EnsureAllowed(new SqlJobData { Query = "SELECT 1", QueryType = SqlQueryType.Scalar },
                                                                         new SqlConnectionConfig { Provider = SqlProviderType.AzureSynapse, ConnectionString = connectionString }))
                        .Should().NotThrow();

    [Fact]
    public void ReadOnlyIsolation_ShouldLeaveSynapseFabricAndDuckDbToTheirOwnLevel()
    {
        SqlProviders.ReadOnlyIsolation(SqlProviderType.AzureSynapse).Should().Be(System.Data.IsolationLevel.Unspecified);
        SqlProviders.ReadOnlyIsolation(SqlProviderType.MicrosoftFabric).Should().Be(System.Data.IsolationLevel.Unspecified);
        SqlProviders.ReadOnlyIsolation(SqlProviderType.DuckDb).Should().Be(System.Data.IsolationLevel.Unspecified);
        SqlProviders.ReadOnlyIsolation(SqlProviderType.Snowflake).Should().Be(System.Data.IsolationLevel.ReadCommitted);
    }

    [Fact]
    public void BuildConnectionString_ShouldOpenDuckDbFilesReadOnly_AndTurnOffExternalAccess()
    {
        var text = SqlStatementGuard.BuildConnectionString(new SqlConnectionConfig { Provider = SqlProviderType.DuckDb, ConnectionString = "Data Source=/data/dw.duckdb", ReadOnly = true, DuckDbExternalAccess = false });

        text.Should().Contain("ACCESS_MODE=READ_ONLY").And.Contain("enable_external_access=false");
    }

    [Fact]
    public void BuildConnectionString_ShouldNotAskReadOnly_ForAnInMemoryDuckDb()
        => SqlStatementGuard.BuildConnectionString(new SqlConnectionConfig { Provider = SqlProviderType.DuckDb, ConnectionString = "Data Source=:memory:", ReadOnly = true })
                            .Should().NotContain("ACCESS_MODE");

    #endregion

    #region Connections

    [Fact]
    public void Resolve_ShouldRefuseAJobsOwnDuckDbConnection_UnlessTheWorkerAllowsIt()
    {
        var options = new SqlWorkerOptions();

        FluentActions.Invoking(() => SqlConnectionResolver.Resolve(options, new SqlJobData { ConnectionString = "Data Source=:memory:", Provider = SqlProviderType.DuckDb }))
                     .Should().Throw<PermanentJobException>().WithMessage("*AllowDuckDbConnectionStrings*");

        options.AllowDuckDbConnectionStrings = true;

        SqlConnectionResolver.Resolve(options, new SqlJobData { ConnectionString = "Data Source=:memory:", Provider = SqlProviderType.DuckDb })
                             .DuckDbExternalAccess.Should().BeFalse("a job's own DuckDB connection gets no file or URL access unless the defaults say so");
    }

    [Fact]
    public void JobData_ShouldReadTheNewProvidersByName()
        => System.Text.Json.JsonSerializer.Deserialize<SqlJobData>("""{"ConnectionString":"x","Provider":"MicrosoftFabric","Query":"SELECT 1"}""")
                 .Provider.Should().Be(SqlProviderType.MicrosoftFabric);

    [Fact]
    public void BigQuery_ShouldReadKeyValueConnectionStrings_WithBase64Credentials()
    {
        var key = """{"type":"service_account","project_id":"from-key","private_key":"x"}""";
        var info = BigQueryConnectionInfo.Parse($"Location=EU;DefaultDataset=analytics;MaximumBytesBilled=1000000;CredentialsBase64={Convert.ToBase64String(Encoding.UTF8.GetBytes(key))}");

        info.ProjectId.Should().Be("from-key");
        info.Location.Should().Be("EU");
        info.DefaultDataset.Should().Be("analytics");
        info.MaximumBytesBilled.Should().Be(1_000_000);
        info.CredentialsJson.Should().Be(key);
    }

    [Fact]
    public void BigQuery_ShouldReadJsonConnectionStrings()
    {
        var info = BigQueryConnectionInfo.Parse("""{"projectId":"p1","location":"us-central1","credentials":{"type":"service_account","project_id":"other"}}""");

        info.ProjectId.Should().Be("p1");
        info.CredentialsJson.Should().Contain("service_account");
    }

    [Fact]
    public void BigQuery_ShouldUseApplicationDefaultCredentials_WhenNoneAreGiven()
        => BigQueryConnectionInfo.Parse("ProjectId=p").CredentialsJson.Should().BeNull();

    [Fact]
    public void BigQuery_ShouldNeedAProject_WithoutQuotingTheConnectionString()
        => FluentActions.Invoking(() => BigQueryConnectionInfo.Parse("CredentialsFile=/secret/path.json"))
                        .Should().Throw<PermanentJobException>().Where(e => e.Message.Contains("ProjectId") && !e.Message.Contains("/secret/path.json"));

    [Fact]
    public void Databricks_ShouldReadATokenConnection_AndTheWarehouseFromHttpPath()
    {
        var info = DatabricksConnectionInfo.Parse("Host=adb-1.2.azuredatabricks.net;HttpPath=/sql/1.0/warehouses/abc123;Token=dapi-secret;Catalog=main;Schema=sales");

        info.Host.Should().Be(new Uri("https://adb-1.2.azuredatabricks.net"));
        info.WarehouseId.Should().Be("abc123");
        info.Authentication.Should().Be(DatabricksAuthentication.Token);
        info.Catalog.Should().Be("main");
        info.Schema.Should().Be("sales");
    }

    [Fact]
    public void Databricks_ShouldReadEntraServicePrincipalConnections()
    {
        var info = DatabricksConnectionInfo.Parse("Host=https://adb-1.azuredatabricks.net;WarehouseId=w;Authentication=Service Principal;TenantId=t;ClientId=c;ClientSecret=s");

        info.Authentication.Should().Be(DatabricksAuthentication.ServicePrincipal);
        info.TenantId.Should().Be("t");
    }

    [Fact]
    public void Databricks_ShouldNameWhatIsMissing_WithoutTheSecrets()
        => FluentActions.Invoking(() => DatabricksConnectionInfo.Parse("Host=https://adb-1.azuredatabricks.net;WarehouseId=w;Authentication=ServicePrincipal;ClientId=c;ClientSecret=very-secret"))
                        .Should().Throw<PermanentJobException>().Where(e => e.Message.Contains("TenantId") && !e.Message.Contains("very-secret"));

    #endregion
}
