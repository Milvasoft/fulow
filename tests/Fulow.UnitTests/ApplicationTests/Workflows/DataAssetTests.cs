using FluentAssertions;
using Fulow.Application.Features.Assets;
using Fulow.Application.Features.Workflows.WorkflowTriggers.Events;
using Fulow.Application.Workflows;
using Fulow.Domain.Enums;
using Milvasoft.Fulow.Sdk.Domain.Enums;
using Milvasoft.Fulow.Sdk.Domain.JsonModels;
using System.Text.Json.Nodes;

namespace Fulow.UnitTests.ApplicationTests.Workflows;

/// <summary>
/// Data assets: the keys steps declare, the asset trigger's settings and its "all" mode, and the lineage with staleness.
/// </summary>
public class DataAssetTests
{
    private static readonly DateTime _t0 = new(2026, 12, 21, 6, 0, 0, DateTimeKind.Utc);
    private static readonly Guid _producer = Guid.CreateVersion7();
    private static readonly Guid _consumer = Guid.CreateVersion7();

    #region Keys

    [Theory]
    [InlineData("orders")]
    [InlineData("dwh.mart.daily_sales")]
    [InlineData("s3.raw.events-2026")]
    [InlineData("a1.b_2.c-3")]
    public void IsValidKey_ShouldAcceptLowercaseDottedNames(string key) => WorkflowAssets.IsValidKey(key).Should().BeTrue();

    [Theory]
    [InlineData("")]
    [InlineData("Orders")]
    [InlineData("dwh..sales")]
    [InlineData(".dwh")]
    [InlineData("dwh.")]
    [InlineData("dwh sales")]
    [InlineData("_hidden")]
    [InlineData("dwh/sales")]
    public void IsValidKey_ShouldRefuseOtherNames(string key) => WorkflowAssets.IsValidKey(key).Should().BeFalse();

    [Fact]
    public void IsValidKey_ShouldRefuseTooLongKeys() => WorkflowAssets.IsValidKey(new string('a', WorkflowAssets.MaxKeyLength + 1)).Should().BeFalse();

    [Fact]
    public void Validate_ShouldRefuseRepeatedAndInvalidKeysAndTooManyKeys()
    {
        var twice = () => WorkflowAssets.Validate(new WorkflowStepAssets { Writes = ["dwh.sales", "dwh.sales"] });
        var invalid = () => WorkflowAssets.Validate(new WorkflowStepAssets { Reads = ["DWH.Sales"] });
        var many = () => WorkflowAssets.Validate(new WorkflowStepAssets { Reads = [.. Enumerable.Range(0, 21).Select(i => $"t{i}")] });

        twice.Should().Throw<FormatException>().WithMessage("Assets.writes:*twice*");
        invalid.Should().Throw<FormatException>().WithMessage("Assets.reads:*not an asset key*");
        many.Should().Throw<FormatException>().WithMessage("*At most 20*");
    }

    [Fact]
    public void Normalize_ShouldTrimDedupeAndDropEmptyLists()
    {
        WorkflowAssets.Normalize(new WorkflowStepAssets { Reads = [" a.b ", "a.b", ""], Writes = [] })
                      .Should().BeEquivalentTo(new WorkflowStepAssets { Reads = ["a.b"], Writes = null });

        WorkflowAssets.Normalize(new WorkflowStepAssets { Reads = [], Writes = [" "] }).Should().BeNull();
    }

    [Theory]
    [InlineData("""[1,2,3]""", 3L)]
    [InlineData("""{"rowCount":42}""", 42L)]
    [InlineData("""{"row_count":7.0}""", 7L)]
    [InlineData("""{"rowsAffected":5}""", 5L)]
    [InlineData("""{"rows":[{"id":1},{"id":2}]}""", 2L)]
    [InlineData("""{"status":"ok"}""", null)]
    [InlineData("""not json""", null)]
    [InlineData(null, null)]
    public void ReadRowCount_ShouldReadWhatTheResultSaysAboutRows(string result, long? expected) => WorkflowAssets.ReadRowCount(result).Should().Be(expected);

    #endregion

    #region Trigger settings

    [Fact]
    public void AssetConfig_ShouldParseWithAnyAsTheDefaultMode()
    {
        var config = EventTriggerConfig.Parse(WorkflowTriggerKind.Asset, JsonNode.Parse("""{"assets":["dwh.orders"," dwh.customers "]}"""), out var errors);

        errors.Should().BeEmpty();
        config.Should().BeOfType<AssetTriggerConfig>().Which.Should().BeEquivalentTo(new { Assets = new[] { "dwh.orders", "dwh.customers" }, Mode = "any" });
    }

    [Theory]
    [InlineData("""{"assets":[]}""", "assets:*")]
    [InlineData("""{"assets":["Bad Key"]}""", "assets:*not an asset key*")]
    [InlineData("""{"assets":["a.b","a.b"]}""", "assets:*twice*")]
    [InlineData("""{"assets":["a.b"],"mode":"some"}""", "mode*")]
    public void AssetConfig_ShouldRefuseBadSettings(string json, string message)
    {
        EventTriggerConfig.Parse(WorkflowTriggerKind.Asset, JsonNode.Parse(json), out var errors);

        errors.Should().ContainMatch(message);
    }

    #endregion

    #region Firing

    private static AssetMaterializationEvent Materialized(string key, int minutes, Guid? workflowId = null, int depth = 0, DateTime? logicalDate = null)
        => new(Guid.CreateVersion7(), key, workflowId ?? _producer, Guid.CreateVersion7(), "load", logicalDate, _t0.AddMinutes(minutes), 10, depth, 1);

    private static AssetTriggerConfig Config(string mode, params string[] assets) => new() { Assets = [.. assets], Mode = mode };

    [Fact]
    public void Decide_AnyMode_ShouldFireForEveryMaterialization()
    {
        var m = Materialized("dwh.orders", 0);

        var decision = AssetTriggerEvents.Decide(Config("any", "dwh.orders", "dwh.customers"), null, m);

        decision.Fire.Should().ContainSingle().Which.Should().Be(m);
        decision.State.Should().BeNull();
    }

    [Fact]
    public void Decide_AllMode_ShouldWaitUntilEveryAssetIsMaterializedThenFireOnceAndStartOver()
    {
        var config = Config("all", "dwh.orders", "dwh.customers");

        var first = AssetTriggerEvents.Decide(config, null, Materialized("dwh.orders", 0));
        first.Fire.Should().BeNull();
        first.State.Should().NotBeNull();

        // A newer materialization of the same asset replaces the older one and still waits.
        var again = Materialized("dwh.orders", 5);
        var second = AssetTriggerEvents.Decide(config, first.State, again);
        second.Fire.Should().BeNull();
        AssetTriggerEvents.ReadState(second.State).Should().ContainKey("dwh.orders").WhoseValue.Id.Should().Be(again.Id);

        var customers = Materialized("dwh.customers", 10);
        var third = AssetTriggerEvents.Decide(config, second.State, customers);
        third.Fire.Should().HaveCount(2);
        third.Fire.Select(m => m.Id).Should().BeEquivalentTo([again.Id, customers.Id]);
        third.State.Should().BeNull();

        // After firing it waits for all of them again.
        AssetTriggerEvents.Decide(config, third.State, Materialized("dwh.customers", 20)).Fire.Should().BeNull();
    }

    [Fact]
    public void Decide_AllMode_ShouldKeepTheNewerOfTwoMaterializationsAndDropUnwatchedAssets()
    {
        var config = Config("all", "a.one", "a.two");
        var newer = Materialized("a.one", 10);
        var state = AssetTriggerEvents.Decide(Config("all", "a.one", "a.two", "a.gone"), null, Materialized("a.gone", 0)).State;
        state = AssetTriggerEvents.Decide(config, state, newer).State;
        state = AssetTriggerEvents.Decide(config, state, Materialized("a.one", 5)).State;

        var kept = AssetTriggerEvents.ReadState(state);
        kept.Keys.Should().BeEquivalentTo(["a.one"]);
        kept["a.one"].Id.Should().Be(newer.Id);
    }

    [Fact]
    public void Decide_AllMode_ShouldStartOverFromAnUnreadableState()
        => AssetTriggerEvents.Decide(Config("all", "a.one"), "{not json", Materialized("a.one", 0)).Fire.Should().ContainSingle();

    [Fact]
    public void Refusal_ShouldStopAWorkflowStartingItselfAndLongChains()
    {
        AssetTriggerEvents.Refusal([Materialized("a.one", 0, workflowId: _consumer)], _consumer, 5).Should().Contain("itself");
        AssetTriggerEvents.Refusal([Materialized("a.one", 0, depth: 5)], _consumer, 5).Should().Contain("at most 5");
        AssetTriggerEvents.Refusal([Materialized("a.one", 0, depth: 4)], _consumer, 5).Should().BeNull();
    }

    [Fact]
    public void ToEvent_ShouldCarryTheMaterializationsAndTheLogicalDate()
    {
        var day = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
        var a = Materialized("a.one", 0, logicalDate: day);
        var b = Materialized("a.two", 5, depth: 2);

        var @event = AssetTriggerEvents.ToEvent([a, b], b);

        @event["assets"]!.AsArray().Should().HaveCount(2);
        @event["asset"]!["assetKey"]!.GetValue<string>().Should().Be("a.two");
        @event["depth"]!.GetValue<int>().Should().Be(2);
        AssetTriggerEvents.LogicalDateOf([a, b], b).Should().Be(day);
        AssetTriggerEvents.LogicalDateOf([a, b], a).Should().Be(day);
        AssetTriggerEvents.KeyOf(b).Should().Be($"asset:{b.Id:N}");
    }

    #endregion

    #region Lineage

    private static WorkflowStepDefinition Step(string key, string[] reads = null, string[] writes = null) => new()
    {
        Id = Guid.CreateVersion7(),
        Key = key,
        NodeType = WorkflowNodeType.Task,
        Assets = new WorkflowStepAssets { Reads = reads?.ToList(), Writes = writes?.ToList() },
    };

    private static LineageWorkflow Workflow(Guid id, string name, params WorkflowStepDefinition[] steps)
        => new(id, name, true, new WorkflowDefinition { Steps = [.. steps] });

    private static DataAssetLastMaterialization At(int minutes) => new() { At = _t0.AddMinutes(minutes), WorkflowId = _producer, RunId = Guid.CreateVersion7(), StepKey = "load", RunStatus = "Completed" };

    private static readonly LineageWorkflow[] _pipeline =
    [
        Workflow(_producer, "Load", Step("load", reads: ["raw.orders"], writes: ["dwh.orders"])),
        Workflow(_consumer, "Mart", Step("build", reads: ["dwh.orders", "dwh.customers"], writes: ["mart.daily_sales"]), Step("notify")),
    ];

    [Fact]
    public void Build_ShouldLinkAssetsThroughTheStepsThatReadAndWriteThem()
    {
        var graph = DataAssetLineage.Build(_pipeline, new Dictionary<string, DataAssetLastMaterialization>());

        graph.Nodes.Where(n => n.Type == "asset").Select(n => n.AssetKey).Should().BeEquivalentTo(["raw.orders", "dwh.orders", "dwh.customers", "mart.daily_sales"]);
        graph.Nodes.Where(n => n.Type == "step").Select(n => n.StepKey).Should().BeEquivalentTo(["load", "build"], "a step without assets is not in the graph");

        var build = graph.Nodes.Single(n => n.StepKey == "build").Id;
        graph.Edges.Should().Contain(new DataAssetLineageEdge("asset:dwh.orders", build, "reads"));
        graph.Edges.Should().Contain(new DataAssetLineageEdge(build, "asset:mart.daily_sales", "writes"));
        graph.Edges.Should().HaveCount(5);
    }

    [Fact]
    public void Build_ShouldMarkAnAssetStaleWhenAnUpstreamAssetIsNewer()
    {
        var last = new Dictionary<string, DataAssetLastMaterialization>
        {
            ["dwh.orders"] = At(30),
            ["dwh.customers"] = At(5),
            ["mart.daily_sales"] = At(10),
        };

        var graph = DataAssetLineage.Build(_pipeline, last);
        var mart = graph.Nodes.Single(n => n.AssetKey == "mart.daily_sales");

        mart.Stale.Should().BeTrue();
        mart.StaleBecause.Should().BeEquivalentTo(["dwh.orders"]);
        graph.Nodes.Single(n => n.AssetKey == "dwh.orders").Stale.Should().BeFalse("raw.orders was never materialized");
        graph.Nodes.Single(n => n.AssetKey == "raw.orders").Stale.Should().BeFalse();
    }

    [Fact]
    public void Build_ShouldNotMarkFreshOrNeverMaterializedAssetsStale()
    {
        var fresh = DataAssetLineage.Build(_pipeline, new Dictionary<string, DataAssetLastMaterialization> { ["dwh.orders"] = At(0), ["mart.daily_sales"] = At(10) });
        var never = DataAssetLineage.Build(_pipeline, new Dictionary<string, DataAssetLastMaterialization> { ["dwh.orders"] = At(0) });

        fresh.Nodes.Should().OnlyContain(n => !n.Stale);
        never.Nodes.Single(n => n.AssetKey == "mart.daily_sales").Should().Match<DataAssetLineageNode>(n => !n.Stale && n.LastMaterialization == null);
    }

    [Fact]
    public void Build_ShouldIgnoreAStepThatReadsAndWritesTheSameAsset()
    {
        var graph = DataAssetLineage.Build([Workflow(_producer, "Merge", Step("merge", reads: ["dwh.orders"], writes: ["dwh.orders"]))],
                                           new Dictionary<string, DataAssetLastMaterialization> { ["dwh.orders"] = At(0) });

        graph.Nodes.Single(n => n.AssetKey == "dwh.orders").Stale.Should().BeFalse();
    }

    [Fact]
    public void Build_ShouldKeepAssetsThatOnlyRunsRecorded()
    {
        var graph = DataAssetLineage.Build([], new Dictionary<string, DataAssetLastMaterialization> { ["old.table"] = At(0) });

        graph.Nodes.Should().ContainSingle().Which.AssetKey.Should().Be("old.table");
    }

    [Fact]
    public void Build_WithFocus_ShouldKeepOnlyThePartAroundTheAsset()
    {
        var other = Workflow(Guid.CreateVersion7(), "Other", Step("copy", reads: ["x.in"], writes: ["x.out"]));
        var graph = DataAssetLineage.Build([.. _pipeline, other], new Dictionary<string, DataAssetLastMaterialization>(), focus: "dwh.orders", depth: 1);

        graph.Focus.Should().Be("dwh.orders");
        graph.Nodes.Select(n => n.AssetKey ?? n.StepKey).Should().BeEquivalentTo(["raw.orders", "load", "dwh.orders", "build", "mart.daily_sales"]);
        graph.Edges.Should().OnlyContain(e => graph.Nodes.Any(n => n.Id == e.Source) && graph.Nodes.Any(n => n.Id == e.Target));

        DataAssetLineage.Build(_pipeline, new Dictionary<string, DataAssetLastMaterialization>(), focus: "no.such").Nodes.Should().BeEmpty();
    }

    #endregion
}
