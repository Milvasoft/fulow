using FluentAssertions;
using Fulow.Application.Features.Workflows.WorkflowTriggers.Events;
using Fulow.Domain.Enums;
using Fulow.Infrastructure.Services.Triggers.Sources;
using System.Text.Json.Nodes;

namespace Fulow.UnitTests.ApplicationTests.Workflows;

public class SqlServerChangeTriggerTests
{
    private static DatabaseTriggerConfig Parse(string json, out List<string> errors)
        => (DatabaseTriggerConfig)EventTriggerConfig.Parse(WorkflowTriggerKind.Database, JsonNode.Parse(json), out errors);

    [Fact]
    public void Settings_ShouldAcceptSqlServer()
    {
        var config = Parse("""{"engine":"sqlserver","connectionSecret":"dwh","tables":["dbo.orders","items"],"pollSeconds":10}""", out var errors);

        errors.Should().BeEmpty();
        config.IsSqlServer.Should().BeTrue();
        config.PollSeconds.Should().Be(10);
        DatabaseTriggerConfig.SplitTable("items", "dbo").Should().Be(("dbo", "items"));
    }

    [Theory]
    [InlineData("""{"engine":"sqlserver","connectionSecret":"db","tables":["t"],"operations":["truncate"]}""", "operations")]
    [InlineData("""{"engine":"sqlserver","connectionSecret":"db","tables":["t"],"slot":"s1"}""", "publication, slot")]
    [InlineData("""{"engine":"sqlserver","connectionSecret":"db","tables":["t"],"pollSeconds":0}""", "pollSeconds")]
    public void Settings_ShouldRejectWhatSqlServerHasNot(string json, string field)
    {
        Parse(json, out var errors);

        errors.Should().Contain(e => e.StartsWith(field + ":"), because: string.Join(" | ", errors));
    }

    [Theory]
    [InlineData("tcp:sql.example.com,1433", "sql.example.com")]
    [InlineData("sql.example.com\\SQLEXPRESS", "sql.example.com")]
    [InlineData("10.0.0.5,14330", "10.0.0.5")]
    [InlineData("myserver.database.windows.net", "myserver.database.windows.net")]
    public void HostOfDataSource_ShouldDropProtocolPortAndInstance(string dataSource, string host)
        => SqlServerChangeConsumer.HostOfDataSource(dataSource).Should().Be(host);

    [Fact]
    public void Lsn_ShouldFormatParseAndIncrement()
    {
        var lsn = Convert.FromHexString("0000002A000001F000FF");

        SqlServerChangeConsumer.FormatLsn(lsn).Should().Be("0x0000002A000001F000FF");
        SqlServerChangeConsumer.TryParseLsn("0x0000002A000001F000FF", out var parsed).Should().BeTrue();
        parsed.Should().Equal(lsn);
        SqlServerChangeConsumer.FormatLsn(SqlServerChangeConsumer.Increment(lsn)).Should().Be("0x0000002A000001F00100");
        SqlServerChangeConsumer.TryParseLsn("0/16B3748", out _).Should().BeFalse();
    }

    [Fact]
    public void Convert_ShouldKeepTypes()
    {
        SqlServerChangeConsumer.Convert(42).GetValue<long>().Should().Be(42);
        SqlServerChangeConsumer.Convert(12.5m).GetValue<decimal>().Should().Be(12.5m);
        SqlServerChangeConsumer.Convert(true).GetValue<bool>().Should().BeTrue();
        SqlServerChangeConsumer.Convert(DBNull.Value).Should().BeNull();
        SqlServerChangeConsumer.Convert(new DateTime(2026, 12, 21, 10, 0, 0)).GetValue<string>().Should().Be("2026-12-21T10:00:00");
        SqlServerChangeConsumer.Convert(new byte[] { 1, 2 }).GetValue<string>().Should().Be("AQI=");
    }
}

/// <summary>
/// Reads real changes from a SQL Server with change data capture on dbo.orders. Runs only when FULOW_TEST_SQLSERVER_CDC
/// holds a connection string to such a database; otherwise it passes without doing anything.
/// </summary>
public class SqlServerChangeConsumerLiveTests
{
    [Fact]
    public async Task Consumer_ShouldReadInsertsUpdatesAndDeletes_AndResumeAfterItsPosition()
    {
        var connectionString = Environment.GetEnvironmentVariable("FULOW_TEST_SQLSERVER_CDC");

        if (string.IsNullOrEmpty(connectionString))
            return;

        var config = (DatabaseTriggerConfig)EventTriggerConfig.Parse(WorkflowTriggerKind.Database,
            JsonNode.Parse("""{"engine":"sqlserver","connectionSecret":"db","tables":["orders"],"pollSeconds":1}"""), out _);
        var trigger = new Fulow.Domain.WorkflowTrigger { Id = Guid.CreateVersion7() };

        await using var consumer = await SqlServerChangeConsumer.CreateAsync(trigger, config, connectionString, allowPrivate: true, CancellationToken.None);

        // The first read only takes the starting point.
        (await consumer.ReceiveAsync(10, TimeSpan.FromSeconds(1), CancellationToken.None)).Should().BeEmpty();
        var start = consumer.Position;
        start.Should().StartWith("0x");

        await Execute(connectionString, """
            DELETE FROM dbo.orders;
            INSERT INTO dbo.orders (id, status, amount) VALUES (1, N'new', 10.50);
            UPDATE dbo.orders SET status = N'paid' WHERE id = 1;
            DELETE FROM dbo.orders WHERE id = 1;
            """);

        var received = new List<QueueMessage>();

        for (var i = 0; i < 60 && received.Count < 3; i++)
        {
            var batch = await consumer.ReceiveAsync(10, TimeSpan.FromSeconds(1), CancellationToken.None);
            received.AddRange(batch);

            foreach (var message in batch)
                await consumer.AckAsync(message, CancellationToken.None);
        }

        received.Select(m => m.Event["operation"]!.GetValue<string>()).Should().Equal("insert", "update", "delete");
        received[0].Event["row"]!["amount"]!.GetValue<decimal>().Should().Be(10.50m);
        received[1].Event["oldRow"]!["status"]!.GetValue<string>().Should().Be("new");
        received[1].Event["row"]!["status"]!.GetValue<string>().Should().Be("paid");
        received[2].Event["oldRow"]!["id"]!.GetValue<long>().Should().Be(1);
        received[0].Event["table"]!.GetValue<string>().Should().Be("orders");
        received[0].Event["commitTime"].Should().NotBeNull();

        // Once all are acknowledged the position moves past them; a consumer started there reads nothing again.
        await consumer.ReceiveAsync(10, TimeSpan.FromSeconds(2), CancellationToken.None);
        consumer.Position.Should().NotBe(start);

        trigger.Watermark = consumer.Position;
        await using var again = await SqlServerChangeConsumer.CreateAsync(trigger, config, connectionString, allowPrivate: true, CancellationToken.None);
        (await again.ReceiveAsync(10, TimeSpan.FromSeconds(1), CancellationToken.None)).Should().BeEmpty();

        var (description, _) = await again.DescribeAsync(1, CancellationToken.None);
        description.Should().Contain("dbo_orders");
    }

    private static async Task Execute(string connectionString, string sql)
    {
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new Microsoft.Data.SqlClient.SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
