using FluentAssertions;
using Fulow.Application.Features.Workflows.WorkflowTriggers.Events;
using Fulow.Domain.Enums;
using System.Text.Json.Nodes;

namespace Fulow.UnitTests.ApplicationTests.Workflows;

public class DebeziumChangeTests
{
    [Fact]
    public void Read_ShouldReadAnUpdateWithTheSchemaEnvelope()
    {
        var change = DebeziumChange.Read("""
            { "schema": {}, "payload": { "op": "u", "before": { "id": 1, "status": "new" }, "after": { "id": 1, "status": "paid" },
              "source": { "connector": "sqlserver", "db": "shop", "schema": "dbo", "table": "orders", "ts_ms": 1766311200000 } } }
            """);

        change["operation"]!.GetValue<string>().Should().Be("update");
        change["table"]!.GetValue<string>().Should().Be("orders");
        change["schema"]!.GetValue<string>().Should().Be("dbo");
        change["row"]!["status"]!.GetValue<string>().Should().Be("paid");
        change["oldRow"]!["status"]!.GetValue<string>().Should().Be("new");
        change["commitTime"]!.GetValue<DateTime>().Should().Be(new DateTime(2025, 12, 21, 10, 0, 0, DateTimeKind.Utc));
    }

    [Theory]
    [InlineData("c", "insert", false)]
    [InlineData("r", "insert", true)]
    [InlineData("d", "delete", false)]
    [InlineData("t", "truncate", false)]
    public void Read_ShouldMapOperations_WithoutTheSchemaEnvelope(string op, string operation, bool snapshot)
    {
        var change = DebeziumChange.Read($$"""{ "op": "{{op}}", "after": null, "source": { "db": "shop", "table": "orders" } }""");

        change["operation"]!.GetValue<string>().Should().Be(operation);
        change["snapshot"]!.GetValue<bool>().Should().Be(snapshot);
        change["schema"]!.GetValue<string>().Should().Be("shop");
    }

    [Fact]
    public void Read_ShouldTellTombstonesAndOtherMessages()
    {
        DebeziumChange.Read("")!["operation"]!.GetValue<string>().Should().Be("tombstone");
        DebeziumChange.Read("""{ "hello": 1 }""").Should().BeNull();
        DebeziumChange.Read("not json").Should().BeNull();
    }

    [Fact]
    public void QueueTrigger_ShouldAcceptTheDebeziumFormat()
    {
        EventTriggerConfig.Parse(WorkflowTriggerKind.Queue, JsonNode.Parse("""{"broker":"kafka","bootstrapServers":"k:9092","queue":"shop.dbo.orders","groupId":"g","bodyFormat":"debezium"}"""), out var errors);

        errors.Should().BeEmpty();
    }
}
