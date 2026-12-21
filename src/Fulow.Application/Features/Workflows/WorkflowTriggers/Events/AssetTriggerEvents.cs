using Fulow.Application.Workflows;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fulow.Application.Features.Workflows.WorkflowTriggers.Events;

/// <summary>
/// Settings of a <see cref="WorkflowTriggerKind.Asset"/> trigger: a run starts when data assets are materialized, that is
/// when a workflow step that writes them completes.
/// </summary>
/// <remarks>
/// <para>With <see cref="Mode"/> <c>any</c> every materialization of one of the assets starts a run. With <c>all</c> a run
/// starts once every asset has been materialized since the trigger last fired.</para>
/// <para>The event: <c>{ assets: [ { assetKey, workflowId, runId, stepKey, logicalDate, at, rowCount } ], asset,
/// logicalDate, depth }</c>, where <c>asset</c> is the materialization that completed the set. The run that starts gets
/// the same <c>run.logicalDate</c>.</para>
/// </remarks>
public sealed class AssetTriggerConfig : EventTriggerConfig
{
    /// <summary>Most assets one trigger watches.</summary>
    public const int MaxAssets = 20;

    /// <summary>Keys of the assets to watch.</summary>
    public List<string> Assets { get; set; } = [];

    /// <summary><c>any</c> (the default) or <c>all</c>.</summary>
    public string Mode { get; set; } = "any";

    /// <inheritdoc/>
    public override void Validate(List<string> errors)
    {
        base.Validate(errors);

        Assets = [.. (Assets ?? []).Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim())];

        if (Assets.Count == 0)
            errors.Add("assets: Name at least one asset to watch.");

        try
        {
            WorkflowAssets.ValidateKeys(Assets, "assets", MaxAssets);
        }
        catch (FormatException ex)
        {
            errors.Add(ex.Message);
        }

        Mode = OneOf(string.IsNullOrWhiteSpace(Mode) ? "any" : Mode, "mode", errors, "any", "all");
    }
}

/// <summary>
/// A materialization of a data asset, as an asset trigger sees it.
/// </summary>
/// <param name="Id">Id of the materialization.</param>
/// <param name="AssetKey">Key of the asset.</param>
/// <param name="WorkflowId">The workflow whose step wrote it.</param>
/// <param name="RunId">The run.</param>
/// <param name="StepKey">Key of the step.</param>
/// <param name="LogicalDate">The time the run is for, when it has one.</param>
/// <param name="At">When the step completed.</param>
/// <param name="RowCount">Rows the step reported.</param>
/// <param name="Depth">How many triggers led to the run that wrote it.</param>
/// <param name="ProjectId">Its project.</param>
public sealed record AssetMaterializationEvent(Guid Id,
                                               string AssetKey,
                                               Guid WorkflowId,
                                               Guid RunId,
                                               string StepKey,
                                               DateTime? LogicalDate,
                                               DateTime At,
                                               long? RowCount,
                                               int Depth,
                                               int ProjectId);

/// <summary>
/// What an asset trigger decides about a materialization.
/// </summary>
/// <param name="Fire">The materializations the run starts for; null when no run starts.</param>
/// <param name="State">The state to keep for the trigger (the materializations still waited on in <c>all</c> mode); null
/// for none.</param>
public sealed record AssetTriggerDecision(IReadOnlyList<AssetMaterializationEvent> Fire, string State);

/// <summary>
/// What asset triggers decide about materializations of data assets.
/// </summary>
public static class AssetTriggerEvents
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Whether the trigger watches the asset.
    /// </summary>
    public static bool Matches(AssetTriggerConfig config, AssetMaterializationEvent materialization)
        => config.Assets.Contains(materialization.AssetKey, StringComparer.Ordinal);

    /// <summary>
    /// Decides whether a materialization starts a run. In <c>any</c> mode it does. In <c>all</c> mode it is kept in the
    /// state until every asset of the trigger has one; then the run starts with all of them and the state is emptied.
    /// </summary>
    /// <param name="config">The trigger's settings.</param>
    /// <param name="state">What the trigger kept (its runtime state); null or unreadable starts over.</param>
    /// <param name="materialization">The materialization, of an asset the trigger watches.</param>
    public static AssetTriggerDecision Decide(AssetTriggerConfig config, string state, AssetMaterializationEvent materialization)
    {
        if (config.Mode != "all")
            return new AssetTriggerDecision([materialization], null);

        var seen = ReadState(state);

        // Assets the trigger no longer watches are dropped; a newer materialization of an asset replaces an older one.
        seen = seen.Where(kv => config.Assets.Contains(kv.Key, StringComparer.Ordinal)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        if (!seen.TryGetValue(materialization.AssetKey, out var before) || before.At <= materialization.At)
            seen[materialization.AssetKey] = materialization;

        if (config.Assets.All(seen.ContainsKey))
            return new AssetTriggerDecision([.. config.Assets.Select(k => seen[k])], null);

        return new AssetTriggerDecision(null, JsonSerializer.Serialize(seen.Values.OrderBy(m => m.AssetKey, StringComparer.Ordinal), _json));
    }

    /// <summary>
    /// The materializations kept in a state, by asset key.
    /// </summary>
    public static Dictionary<string, AssetMaterializationEvent> ReadState(string state)
    {
        if (string.IsNullOrWhiteSpace(state))
            return new(StringComparer.Ordinal);

        try
        {
            return (JsonSerializer.Deserialize<List<AssetMaterializationEvent>>(state, _json) ?? [])
                   .Where(m => m?.AssetKey != null)
                   .GroupBy(m => m.AssetKey, StringComparer.Ordinal)
                   .ToDictionary(g => g.Key, g => g.MaxBy(m => m.At), StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Why a run must not start, or null when it may: a workflow is never started by an asset it wrote itself, and a chain
    /// of triggers stops at <paramref name="maxDepth"/>.
    /// </summary>
    /// <param name="fire">The materializations the run would start for.</param>
    /// <param name="targetWorkflowId">The workflow the trigger would start.</param>
    /// <param name="maxDepth">Most triggers that may follow each other.</param>
    public static string Refusal(IReadOnlyList<AssetMaterializationEvent> fire, Guid targetWorkflowId, int maxDepth)
    {
        if (fire.FirstOrDefault(m => m.WorkflowId == targetWorkflowId) is { } own)
            return $"A workflow is not started by an asset it writes itself ({own.AssetKey}).";

        var depth = DepthOf(fire);

        if (depth >= maxDepth)
            return $"Not started: {depth} triggers already led to this materialization, and at most {maxDepth} may follow each other.";

        return null;
    }

    /// <summary>
    /// How many triggers led to the materializations: the deepest of them.
    /// </summary>
    public static int DepthOf(IReadOnlyList<AssetMaterializationEvent> fire) => fire.Count == 0 ? 0 : fire.Max(m => m.Depth);

    /// <summary>
    /// The time the started run is for: that of the materialization that completed the set, else the latest one any of
    /// them has.
    /// </summary>
    public static DateTime? LogicalDateOf(IReadOnlyList<AssetMaterializationEvent> fire, AssetMaterializationEvent last)
        => last.LogicalDate ?? fire.Where(m => m.LogicalDate != null).Select(m => m.LogicalDate).Max();

    /// <summary>
    /// The key that makes a materialization start at most one run of a trigger.
    /// </summary>
    public static string KeyOf(AssetMaterializationEvent last) => $"asset:{last.Id:N}";

    /// <summary>
    /// The event the condition and the input template read.
    /// </summary>
    /// <param name="fire">The materializations the run starts for.</param>
    /// <param name="last">The one that completed the set.</param>
    public static JsonObject ToEvent(IReadOnlyList<AssetMaterializationEvent> fire, AssetMaterializationEvent last)
    {
        var assets = new JsonArray();

        foreach (var m in fire)
            assets.Add(ToJson(m));

        return new JsonObject
        {
            ["assets"] = assets,
            ["asset"] = ToJson(last),
            ["logicalDate"] = LogicalDateOf(fire, last),
            ["depth"] = DepthOf(fire),
        };
    }

    private static JsonObject ToJson(AssetMaterializationEvent m) => new()
    {
        ["assetKey"] = m.AssetKey,
        ["workflowId"] = m.WorkflowId.ToString(),
        ["runId"] = m.RunId.ToString(),
        ["stepKey"] = m.StepKey,
        ["logicalDate"] = m.LogicalDate,
        ["at"] = m.At,
        ["rowCount"] = m.RowCount,
    };
}
