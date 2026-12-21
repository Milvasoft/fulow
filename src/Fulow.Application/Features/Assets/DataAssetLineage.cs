using Fulow.Application.Workflows;

namespace Fulow.Application.Features.Assets;

/// <summary>
/// A workflow as the lineage reads it: its current definition.
/// </summary>
/// <param name="Id">Id of the workflow.</param>
/// <param name="Name">Its name.</param>
/// <param name="IsActive">Whether it is on.</param>
/// <param name="Definition">Its current (published) definition.</param>
public sealed record LineageWorkflow(Guid Id, string Name, bool IsActive, WorkflowDefinition Definition);

/// <summary>
/// The last materialization of an asset, as the lineage shows it.
/// </summary>
public sealed record DataAssetLastMaterialization
{
    /// <summary>When it was materialized.</summary>
    public DateTime At { get; init; }

    /// <summary>The workflow whose step wrote it.</summary>
    public Guid WorkflowId { get; init; }

    /// <summary>Name of the workflow; null when it is gone.</summary>
    public string WorkflowName { get; init; }

    /// <summary>The run.</summary>
    public Guid RunId { get; init; }

    /// <summary>Key of the step.</summary>
    public string StepKey { get; init; }

    /// <summary>The time the run is for.</summary>
    public DateTime? LogicalDate { get; init; }

    /// <summary>Rows the step reported.</summary>
    public long? RowCount { get; init; }

    /// <summary>Status of the run that wrote it (Running, Completed, Failed, ...); null when the run is gone.</summary>
    public string RunStatus { get; init; }
}

/// <summary>
/// A node of the lineage graph: an asset or a workflow step that reads or writes assets.
/// </summary>
public sealed record DataAssetLineageNode
{
    /// <summary>Id in the graph: <c>asset:key</c> or <c>step:workflowId:stepId</c>.</summary>
    public string Id { get; init; }

    /// <summary><c>asset</c> or <c>step</c>.</summary>
    public string Type { get; init; }

    /// <summary>Asset: its key.</summary>
    public string AssetKey { get; init; }

    /// <summary>Asset: id of the stored asset; null for one declared but never materialized.</summary>
    public Guid? AssetId { get; init; }

    /// <summary>Asset: its last materialization.</summary>
    public DataAssetLastMaterialization LastMaterialization { get; init; }

    /// <summary>Asset: an asset it is made from was materialized after it.</summary>
    public bool Stale { get; init; }

    /// <summary>Asset: the upstream assets materialized after it.</summary>
    public List<string> StaleBecause { get; init; }

    /// <summary>Step: its workflow.</summary>
    public Guid? WorkflowId { get; init; }

    /// <summary>Step: name of its workflow.</summary>
    public string WorkflowName { get; init; }

    /// <summary>Step: whether its workflow is on.</summary>
    public bool? WorkflowActive { get; init; }

    /// <summary>Step: its id in the definition.</summary>
    public Guid? StepId { get; init; }

    /// <summary>Step: its key.</summary>
    public string StepKey { get; init; }

    /// <summary>Step: its name.</summary>
    public string StepName { get; init; }
}

/// <summary>
/// An edge of the lineage graph: an asset a step reads (asset → step) or one it writes (step → asset).
/// </summary>
/// <param name="Source">Id of the source node.</param>
/// <param name="Target">Id of the target node.</param>
/// <param name="Kind"><c>reads</c> or <c>writes</c>.</param>
public sealed record DataAssetLineageEdge(string Source, string Target, string Kind);

/// <summary>
/// The lineage graph of data assets: which steps read and write which assets.
/// </summary>
public sealed record DataAssetLineageDto
{
    /// <summary>The asset the graph is centred on; null for the whole project.</summary>
    public string Focus { get; init; }

    /// <summary>Assets and steps.</summary>
    public List<DataAssetLineageNode> Nodes { get; init; } = [];

    /// <summary>Reads and writes.</summary>
    public List<DataAssetLineageEdge> Edges { get; init; } = [];
}

/// <summary>
/// Builds the lineage of data assets from the declarations of the current workflow definitions, and decides which assets
/// are stale.
/// </summary>
/// <remarks>
/// An asset is stale when an asset it is made from (one that a step writing it reads) was materialized after it. An asset
/// never materialized is not stale; it has no last materialization.
/// </remarks>
public static class DataAssetLineage
{
    /// <summary>Id of the node of an asset.</summary>
    public static string AssetNodeId(string key) => $"asset:{key}";

    /// <summary>Id of the node of a step.</summary>
    public static string StepNodeId(Guid workflowId, Guid stepId) => $"step:{workflowId:N}:{stepId:N}";

    /// <summary>
    /// The whole lineage, or the part connected to one asset.
    /// </summary>
    /// <param name="workflows">The workflows of the project.</param>
    /// <param name="materializations">The last materialization of each asset, by key.</param>
    /// <param name="assetIds">Ids of the stored assets, by key.</param>
    /// <param name="focus">The asset to centre on; null for every asset.</param>
    /// <param name="depth">With a focus: how many assets up and down to follow, 1 to 10.</param>
    public static DataAssetLineageDto Build(IEnumerable<LineageWorkflow> workflows,
                                            IReadOnlyDictionary<string, DataAssetLastMaterialization> materializations,
                                            IReadOnlyDictionary<string, Guid> assetIds = null,
                                            string focus = null,
                                            int depth = 3)
    {
        var steps = new Dictionary<string, DataAssetLineageNode>(StringComparer.Ordinal);
        var edges = new HashSet<DataAssetLineageEdge>();
        var keys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var workflow in workflows ?? [])
        {
            foreach (var step in WorkflowInlineBody.Flatten(workflow.Definition?.Steps))
            {
                var reads = (step.Assets?.Reads ?? []).Where(WorkflowAssets.IsValidKey).Distinct(StringComparer.Ordinal).ToList();
                var writes = (step.Assets?.Writes ?? []).Where(WorkflowAssets.IsValidKey).Distinct(StringComparer.Ordinal).ToList();

                if (reads.Count == 0 && writes.Count == 0)
                    continue;

                var id = StepNodeId(workflow.Id, step.Id);

                steps[id] = new DataAssetLineageNode
                {
                    Id = id,
                    Type = "step",
                    WorkflowId = workflow.Id,
                    WorkflowName = workflow.Name,
                    WorkflowActive = workflow.IsActive,
                    StepId = step.Id,
                    StepKey = step.Key,
                    StepName = string.IsNullOrWhiteSpace(step.StepName) ? step.Key : step.StepName,
                };

                foreach (var key in reads)
                {
                    keys.Add(key);
                    edges.Add(new DataAssetLineageEdge(AssetNodeId(key), id, "reads"));
                }

                foreach (var key in writes)
                {
                    keys.Add(key);
                    edges.Add(new DataAssetLineageEdge(id, AssetNodeId(key), "writes"));
                }
            }
        }

        // Assets that runs recorded but no current definition declares any more are shown alone.
        foreach (var key in materializations?.Keys ?? [])
            keys.Add(key);

        var upstream = Upstream(edges);
        var nodes = new List<DataAssetLineageNode>();

        foreach (var key in keys)
        {
            var last = materializations?.GetValueOrDefault(key);
            var newer = last == null
                ? []
                : upstream.GetValueOrDefault(key, []).Where(u => u != key && materializations.GetValueOrDefault(u) is { } up && up.At > last.At).Order(StringComparer.Ordinal).ToList();

            nodes.Add(new DataAssetLineageNode
            {
                Id = AssetNodeId(key),
                Type = "asset",
                AssetKey = key,
                AssetId = assetIds?.TryGetValue(key, out var assetId) == true ? assetId : null,
                LastMaterialization = last,
                Stale = newer.Count > 0,
                StaleBecause = newer.Count > 0 ? newer : null,
            });
        }

        nodes.AddRange(steps.Values);

        var graph = new DataAssetLineageDto { Focus = focus, Nodes = nodes, Edges = [.. edges] };

        return focus == null ? Sort(graph) : Sort(Around(graph, focus, Math.Clamp(depth, 1, 10)));
    }

    /// <summary>
    /// For every asset, the assets it is made from: those read by the steps that write it.
    /// </summary>
    public static Dictionary<string, HashSet<string>> Upstream(IEnumerable<DataAssetLineageEdge> edges)
    {
        var list = edges.ToList();
        var readsOfStep = list.Where(e => e.Kind == "reads").ToLookup(e => e.Target, e => e.Source);
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (var write in list.Where(e => e.Kind == "writes"))
        {
            var key = write.Target["asset:".Length..];

            if (!result.TryGetValue(key, out var set))
                result[key] = set = new HashSet<string>(StringComparer.Ordinal);

            foreach (var read in readsOfStep[write.Source])
                set.Add(read["asset:".Length..]);
        }

        return result;
    }

    /// <summary>
    /// The part of the graph within <paramref name="depth"/> assets up and down from the focus.
    /// </summary>
    private static DataAssetLineageDto Around(DataAssetLineageDto graph, string focus, int depth)
    {
        var start = AssetNodeId(focus);

        if (!graph.Nodes.Exists(n => n.Id == start))
            return graph with { Nodes = [], Edges = [] };

        var outgoing = graph.Edges.ToLookup(e => e.Source);
        var incoming = graph.Edges.ToLookup(e => e.Target);
        var keep = new HashSet<string> { start };

        Walk(start, depth * 2, id => outgoing[id].Select(e => e.Target));
        Walk(start, depth * 2, id => incoming[id].Select(e => e.Source));

        return graph with
        {
            Nodes = [.. graph.Nodes.Where(n => keep.Contains(n.Id))],
            Edges = [.. graph.Edges.Where(e => keep.Contains(e.Source) && keep.Contains(e.Target))],
        };

        // A step between two assets is one hop, so depth assets are twice as many hops.
        void Walk(string from, int hops, Func<string, IEnumerable<string>> next)
        {
            var frontier = new List<string> { from };

            for (var i = 0; i < hops && frontier.Count > 0; i++)
                frontier = [.. frontier.SelectMany(next).Where(keep.Add)];
        }
    }

    private static DataAssetLineageDto Sort(DataAssetLineageDto graph) => graph with
    {
        Nodes = [.. graph.Nodes.OrderBy(n => n.Type, StringComparer.Ordinal).ThenBy(n => n.Id, StringComparer.Ordinal)],
        Edges = [.. graph.Edges.OrderBy(e => e.Source, StringComparer.Ordinal).ThenBy(e => e.Target, StringComparer.Ordinal)],
    };
}
