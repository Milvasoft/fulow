using FluentAssertions;
using Fulow.Application.Workflows;
using Milvasoft.Fulow.Sdk.Domain.Enums;
using Milvasoft.Fulow.Sdk.Domain.JsonModels;
using System.Text.Json.Nodes;

namespace Fulow.UnitTests.ApplicationTests.Workflows;

public class WorkflowDataQualityTests
{
    private static readonly DateTime _now = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

    private const string _rows = """
        {
          "steps": {
            "load": {
              "result": {
                "rows": [
                  { "id": 1, "email": "ada@example.com", "status": "paid", "amount": 10, "created": "2026-12-21T11:30:00Z", "customer": { "country": "TR" } },
                  { "id": 2, "email": "", "status": "new", "amount": -5, "created": "2026-12-21T10:00:00Z", "customer": { "country": "FR" } },
                  { "id": 2, "email": "bad-mail", "status": "lost", "amount": "12", "created": "2026-12-20T10:00:00Z", "customer": {} }
                ]
              }
            }
          }
        }
        """;

    private static JsonObject Config(string checks, string source = "steps.load.result.rows")
        => JsonNode.Parse($$"""{ "mode": "quality", "source": "{{source}}", "checks": {{checks}} }""").AsObject();

    private static (JsonObject Report, string Error) Run(string checks, string document = _rows)
    {
        var outcome = WorkflowDataQuality.Run(Config(checks), document, _now);

        return (JsonNode.Parse(outcome.Result).AsObject(), outcome.Error);
    }

    private static JsonObject Check(JsonObject report, int index) => report["checks"]![index]!.AsObject();

    [Fact]
    public void RowCount_ShouldCheckBothBounds()
    {
        Run("""[ { "kind": "rowCount", "min": 1, "max": 3 } ]""").Error.Should().BeNull();

        var (report, error) = Run("""[ { "kind": "rowCount", "min": 5 } ]""");

        error.Should().Contain("rowCount");
        report["passed"]!.GetValue<bool>().Should().BeFalse();
        report["rows"]!.GetValue<int>().Should().Be(3);
    }

    [Fact]
    public void NotNull_ShouldCountMissingAndEmptyValues()
    {
        var (report, _) = Run("""[ { "kind": "notNull", "field": "email" }, { "kind": "notNull", "field": "customer.country" } ]""");

        Check(report, 0)["failing"]!.GetValue<int>().Should().Be(1);
        Check(report, 0)["samples"]![0]!["row"]!.GetValue<int>().Should().Be(1);
        Check(report, 1)["failing"]!.GetValue<int>().Should().Be(1);
        Check(report, 1)["name"]!.GetValue<string>().Should().Be("notNull customer.country");
    }

    [Fact]
    public void Unique_ShouldFindRepeatedValues()
    {
        var (report, error) = Run("""[ { "kind": "unique", "field": "id" } ]""");

        Check(report, 0)["failing"]!.GetValue<int>().Should().Be(1);
        Check(report, 0)["samples"]![0]!["row"]!.GetValue<int>().Should().Be(2);
        error.Should().Contain("1 data quality check(s) failed");
    }

    [Fact]
    public void Range_ShouldReadNumbersAndNumericText()
    {
        var (report, _) = Run("""[ { "kind": "range", "field": "amount", "min": 0 } ]""");

        // -5 fails, "12" is read as a number and passes.
        Check(report, 0)["failing"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public void AcceptedAndPattern_ShouldCheckEveryValue()
    {
        var (report, _) = Run("""
            [
              { "kind": "accepted", "field": "status", "values": [ "paid", "new" ] },
              { "kind": "pattern", "field": "email", "pattern": "^[^@]+@[^@]+$" }
            ]
            """);

        Check(report, 0)["failing"]!.GetValue<int>().Should().Be(1);
        // The empty email is missing, which only notNull counts.
        Check(report, 1)["failing"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public void Freshness_ShouldMeasureTheNewestRow()
    {
        Run("""[ { "kind": "freshness", "field": "created", "maxAgeMinutes": 60 } ]""").Error.Should().BeNull();

        var (report, error) = Run("""[ { "kind": "freshness", "field": "created", "maxAgeMinutes": 10 } ]""");

        error.Should().NotBeNull();
        Check(report, 0)["message"]!.GetValue<string>().Should().Contain("30 minutes ago");
    }

    [Fact]
    public void Warnings_ShouldNotFailTheStep()
    {
        var (report, error) = Run("""[ { "kind": "unique", "field": "id", "severity": "warn" } ]""");

        error.Should().BeNull();
        report["passed"]!.GetValue<bool>().Should().BeTrue();
        report["warnings"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public void SameCheckTwice_ShouldGetDistinctNames()
    {
        var (report, _) = Run("""[ { "kind": "notNull", "field": "id" }, { "kind": "notNull", "field": "id" } ]""");

        Check(report, 1)["name"]!.GetValue<string>().Should().Be("notNull id (2)");
    }

    [Theory]
    [InlineData("""[]""", "Config.checks")]
    [InlineData("""[ { "kind": "nope" } ]""", "kind")]
    [InlineData("""[ { "kind": "notNull" } ]""", "field")]
    [InlineData("""[ { "kind": "rowCount" } ]""", "min, max")]
    [InlineData("""[ { "kind": "range", "field": "a", "min": 5, "max": 1 } ]""", "larger")]
    [InlineData("""[ { "kind": "pattern", "field": "a", "pattern": "(" } ]""", "pattern")]
    [InlineData("""[ { "kind": "freshness", "field": "a" } ]""", "maxAgeMinutes")]
    [InlineData("""[ { "kind": "notNull", "field": "a", "severity": "info" } ]""", "severity")]
    public void Validate_ShouldRejectMalformedChecks(string checks, string expected)
    {
        var act = () => WorkflowDataQuality.Validate(Config(checks));

        act.Should().Throw<FormatException>().WithMessage($"*{expected}*");
    }

    [Fact]
    public void ASourceThatIsNotAList_ShouldFail()
    {
        var act = () => WorkflowDataQuality.Run(Config("""[ { "kind": "rowCount", "min": 1 } ]""", "steps.load.result"), _rows, _now);

        act.Should().Throw<FormatException>().WithMessage("*not a list*");
    }

    [Fact]
    public void Planner_ShouldFailTheStepAndKeepTheReport()
    {
        var steps = new Dictionary<Guid, WorkflowStepDefinition>();
        var edges = new List<WorkflowEdgeDefinition>();
        var tasks = new Dictionary<Guid, WorkflowTaskState>();
        var start = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);

        var load = Add(steps, WorkflowNodeType.Task, "load", null);
        tasks[load] = new WorkflowTaskState(WorkflowStepStatus.Completed, start, """{ "rows": [ { "id": 1 }, { "id": 1 } ] }""");

        var ok = Add(steps, WorkflowNodeType.Transform, "ok", """{ "mode": "quality", "source": "steps.load.result.rows", "checks": [ { "kind": "rowCount", "min": 1 } ] }""");
        var bad = Add(steps, WorkflowNodeType.Transform, "bad", """{ "mode": "quality", "source": "steps.load.result.rows", "checks": [ { "kind": "unique", "field": "id" } ] }""");

        edges.Add(new WorkflowEdgeDefinition { SourceStepId = load, TargetStepId = ok });
        edges.Add(new WorkflowEdgeDefinition { SourceStepId = load, TargetStepId = bad });

        var plan = WorkflowRunPlanner.Plan(Guid.CreateVersion7(), start, steps, edges, tasks, start.AddMinutes(1));

        plan.Nodes[ok].Status.Should().Be(WorkflowStepStatus.Completed);
        plan.Nodes[ok].Port.Should().Be("success");
        plan.Nodes[bad].Status.Should().Be(WorkflowStepStatus.Failed);
        plan.Nodes[bad].Error.Should().Contain("unique id");
        JsonNode.Parse(plan.Nodes[bad].Result)!["passed"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public void Rules_ShouldAcceptAQualityConfiguration()
    {
        var act = () => WorkflowTransform.Validate(Config("""[ { "kind": "notNull", "field": "id" } ]"""));

        act.Should().NotThrow();
    }

    private static Guid Add(Dictionary<Guid, WorkflowStepDefinition> steps, WorkflowNodeType type, string key, string config)
    {
        var id = Guid.CreateVersion7();

        steps[id] = new WorkflowStepDefinition { Id = id, Key = key, NodeType = type, StepName = key, Config = config == null ? null : JsonNode.Parse(config).AsObject() };

        return id;
    }
}
