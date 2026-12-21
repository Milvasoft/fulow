using FluentAssertions;
using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using SqlWorker.Jobs;
using SqlWorker.Options;
using SqlWorker.Services;

namespace Fulow.UnitTests.WorkerTests;

[Trait("SQL Worker", "Which connection a job uses: a configured one or its own connection string.")]
public class SqlConnectionResolverTests
{
    private static Resolver Factory(bool allowConnectionStrings = true, SqlConnectionConfig defaults = null) => new(new SqlWorkerOptions
    {
        Connections = new() { ["Reports"] = new SqlConnectionConfig { ConnectionString = "Host=reports", Provider = SqlProviderType.PostgreSql, ReadOnly = true } },
        AllowConnectionStrings = allowConnectionStrings,
        ConnectionStringDefaults = defaults ?? new SqlConnectionConfig(),
    });

    private sealed record Resolver(SqlWorkerOptions Options)
    {
        public SqlConnectionConfig Resolve(SqlJobData jobData) => SqlConnectionResolver.Resolve(Options, jobData);
    }

    [Fact]
    public void JobData_ShouldReadTheProviderByName_AsTheWorkflowFormWritesIt()
        => System.Text.Json.JsonSerializer.Deserialize<SqlJobData>("""{"ConnectionString":"Host=x","Provider":"PostgreSql","Query":"SELECT 1"}""")
                 .Provider.Should().Be(SqlProviderType.PostgreSql);

    [Fact]
    public void Resolve_ShouldUseTheConfiguredConnection_WhenOneIsNamed()
        => Factory().Resolve(new SqlJobData { ConnectionName = "Reports", ConnectionString = "Host=other", Provider = SqlProviderType.MySql })
                    .ConnectionString.Should().Be("Host=reports");

    [Fact]
    public void Resolve_ShouldRefuseAnUnknownName()
        => FluentActions.Invoking(() => Factory().Resolve(new SqlJobData { ConnectionName = "Nope" })).Should().Throw<PermanentJobException>().WithMessage("*Reports*");

    [Fact]
    public void Resolve_ShouldUseTheConnectionString_WithTheDefaultGuardrails()
    {
        var config = Factory(defaults: new SqlConnectionConfig { MaxRowsHardLimit = 500, AllowStoredProcedures = false })
            .Resolve(new SqlJobData { ConnectionString = "Server=orders;Database=Shop", Provider = SqlProviderType.SqlServer });

        config.ConnectionString.Should().Be("Server=orders;Database=Shop");
        config.Provider.Should().Be(SqlProviderType.SqlServer);
        config.MaxRowsHardLimit.Should().Be(500);
        config.AllowStoredProcedures.Should().BeFalse();
    }

    [Fact]
    public void Resolve_ShouldRefuseAConnectionString_WhenTheWorkerDoesNotAllowThem()
        => FluentActions.Invoking(() => Factory(allowConnectionStrings: false).Resolve(new SqlJobData { ConnectionString = "Host=x", Provider = SqlProviderType.PostgreSql }))
                        .Should().Throw<PermanentJobException>().WithMessage("*AllowConnectionStrings*");

    [Fact]
    public void Resolve_ShouldRefuseAConnectionString_WithoutProvider()
        => FluentActions.Invoking(() => Factory().Resolve(new SqlJobData { ConnectionString = "Host=x" })).Should().Throw<PermanentJobException>().WithMessage("*Provider*");

    [Fact]
    public void Resolve_ShouldRefuseASecretReferenceThatWasNotResolved()
        => FluentActions.Invoking(() => Factory().Resolve(new SqlJobData { ConnectionString = "{{secret:orders-db}}", Provider = SqlProviderType.PostgreSql }))
                        .Should().Throw<PermanentJobException>().WithMessage("*not resolved*");

    [Fact]
    public void Resolve_ShouldAskForAConnection_WhenThereIsNone()
        => FluentActions.Invoking(() => Factory().Resolve(new SqlJobData())).Should().Throw<PermanentJobException>();

    // GHSA-3jf9-774q-24xp: a job's own connection string cannot make the driver use files of the worker.
    [Theory]
    [InlineData(SqlProviderType.MySql, "Server=evil.example;User=a;Password=b;AllowLoadLocalInfile=true")]
    [InlineData(SqlProviderType.MySql, "Server=evil.example;User=a;Password=b;Allow Load Local Infile=true")]
    [InlineData(SqlProviderType.MySql, "Server=evil.example;User=a;Password=b;SslCa=/etc/passwd")]
    [InlineData(SqlProviderType.MySql, "Server=/var/run/mysqld/mysqld.sock;User=a")]
    [InlineData(SqlProviderType.PostgreSql, "Host=db;Username=a;Passfile=/app/.pgpass")]
    [InlineData(SqlProviderType.PostgreSql, "Host=/tmp;Username=a")]
    [InlineData(SqlProviderType.SqlServer, "Server=db;AttachDbFilename=/data/x.mdf")]
    [InlineData(SqlProviderType.Snowflake, "account=a;user=u;private_key_file=/keys/k.p8")]
    public void GuardJobConnectionString_ShouldRefuseFileKeywords(SqlProviderType provider, string connectionString)
    {
        var act = () => SqlConnectionResolver.GuardJobConnectionString(provider, connectionString);

        act.Should().Throw<PermanentJobException>();
    }

    [Fact]
    public void GuardJobConnectionString_ShouldTurnOffLocalInfileForMySql()
        => SqlConnectionResolver.GuardJobConnectionString(SqlProviderType.MySql, "Server=db.example;User=a;Password=b").Should().Contain("AllowLoadLocalInfile=false");

    [Theory]
    [InlineData(SqlProviderType.PostgreSql, "Host=db.example;Username=a;Password=b;SSL Mode=Require")]
    [InlineData(SqlProviderType.ClickHouse, "Host=ch.example;Protocol=https;Username=a;Password=b")]
    [InlineData(SqlProviderType.SqlServer, "Server=tcp:db.example,1433;Database=x;User Id=a;Password=b;Encrypt=true")]
    public void GuardJobConnectionString_ShouldKeepOrdinaryStrings(SqlProviderType provider, string connectionString)
    {
        var act = () => SqlConnectionResolver.GuardJobConnectionString(provider, connectionString);

        act.Should().NotThrow();
    }
}
