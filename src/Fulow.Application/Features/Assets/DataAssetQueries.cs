using Microsoft.EntityFrameworkCore;
using Milvasoft.Components.CQRS.Query;
using Milvasoft.Components.Rest.MilvaResponse;
using Milvasoft.Components.Rest.Request;
using Milvasoft.Core.Abstractions;
using Milvasoft.DataAccess.EfCore.Bulk;

namespace Fulow.Application.Features.Assets;

/// <summary>
/// A step that reads or writes an asset.
/// </summary>
/// <param name="WorkflowId">Its workflow.</param>
/// <param name="WorkflowName">Name of the workflow.</param>
/// <param name="StepKey">Key of the step.</param>
/// <param name="StepName">Name of the step.</param>
public sealed record DataAssetStepRef(Guid WorkflowId, string WorkflowName, string StepKey, string StepName);

/// <summary>
/// A data asset in the list.
/// </summary>
public record DataAssetListItemDto
{
    /// <summary>Id of the stored asset; null for one that steps declare but no run has materialized yet.</summary>
    public Guid? Id { get; init; }

    /// <summary>Its key.</summary>
    public string Key { get; init; }

    /// <summary>Its last materialization; null before the first.</summary>
    public DataAssetLastMaterialization LastMaterialization { get; init; }

    /// <summary>An asset it is made from was materialized after it.</summary>
    public bool Stale { get; init; }

    /// <summary>The upstream assets materialized after it.</summary>
    public List<string> StaleBecause { get; init; }

    /// <summary>Steps of the current workflow versions that write it.</summary>
    public List<DataAssetStepRef> Producers { get; init; } = [];

    /// <summary>Steps of the current workflow versions that read it.</summary>
    public List<DataAssetStepRef> Consumers { get; init; } = [];
}

/// <summary>
/// One materialization of an asset.
/// </summary>
public record DataAssetMaterializationDto
{
    /// <summary>Id of the materialization.</summary>
    public Guid Id { get; init; }

    /// <summary>When the step completed.</summary>
    public DateTime MaterializedAt { get; init; }

    /// <summary>The workflow.</summary>
    public Guid WorkflowId { get; init; }

    /// <summary>Name of the workflow; null when it is gone.</summary>
    public string WorkflowName { get; init; }

    /// <summary>The run.</summary>
    public Guid RunId { get; init; }

    /// <summary>Status of the run; null when it is gone.</summary>
    public string RunStatus { get; init; }

    /// <summary>Key of the step.</summary>
    public string StepKey { get; init; }

    /// <summary>The time the run is for.</summary>
    public DateTime? LogicalDate { get; init; }

    /// <summary>Rows the step reported.</summary>
    public long? RowCount { get; init; }
}

/// <summary>
/// An asset with its materializations, newest first.
/// </summary>
public record DataAssetDetailDto : DataAssetListItemDto
{
    /// <summary>When the asset was first materialized.</summary>
    public DateTime? CreatedAt { get; init; }

    /// <summary>Materializations kept, newest first.</summary>
    public List<DataAssetMaterializationDto> History { get; init; } = [];
}

/// <summary>
/// The data assets of the project: those runs materialized and those steps declare.
/// </summary>
public record GetDataAssetListQuery : ListRequest, IListRequestQuery<DataAssetListItemDto>
{
    /// <summary>Part of the key.</summary>
    public string SearchTerm { get; set; }

    /// <summary>Only stale assets.</summary>
    public bool StaleOnly { get; set; }
}

/// <summary>
/// One asset with its materializations.
/// </summary>
public record GetDataAssetDetailQuery : IQuery<DataAssetDetailDto>
{
    /// <summary>The key of the asset.</summary>
    public string Key { get; set; }

    /// <summary>Most materializations to return, 1 to 500. Default 50.</summary>
    public int Take { get; set; } = 50;
}

/// <summary>
/// The lineage graph of the project's data assets, or the part around one.
/// </summary>
public record GetDataAssetLineageQuery : IQuery<DataAssetLineageDto>
{
    /// <summary>The asset to centre on; empty for every asset.</summary>
    public string Key { get; set; }

    /// <summary>With a key: how many assets up and down to follow, 1 to 10. Default 3.</summary>
    public int Depth { get; set; } = 3;
}

/// <summary>
/// Reads what the asset queries share: the workflows and the last materialization of every asset.
/// </summary>
internal static class DataAssetReader
{
    public static async Task<DataAssetLineageDto> LineageAsync(IMilvaBulkDbContextBase context, string focus, int depth, CancellationToken cancellationToken)
    {
        var workflows = await context.Set<Workflow>().AsNoTracking()
                                     .Select(w => new { w.Id, w.Name, w.IsActive, w.Definition })
                                     .ToListAsync(cancellationToken);

        var assets = await context.Set<DataAsset>().AsNoTracking().Select(a => new { a.Id, a.Key, a.LastMaterializedAt }).ToListAsync(cancellationToken);
        var materialized = assets.Where(a => a.LastMaterializedAt != null).Select(a => a.Id).ToList();

        var latest = materialized.Count == 0
            ? []
            : await context.Set<DataAssetMaterialization>().AsNoTracking()
                           .Where(m => materialized.Contains(m.AssetId))
                           .GroupBy(m => m.AssetId)
                           .Select(g => g.OrderByDescending(m => m.MaterializedAt).First())
                           .ToListAsync(cancellationToken);

        var statuses = await RunStatusesAsync(context, latest.Select(m => m.RunId), cancellationToken);
        var names = workflows.ToDictionary(w => w.Id, w => w.Name);

        var last = latest.ToDictionary(m => m.AssetKey, m => new DataAssetLastMaterialization
        {
            At = m.MaterializedAt,
            WorkflowId = m.WorkflowId,
            WorkflowName = names.GetValueOrDefault(m.WorkflowId),
            RunId = m.RunId,
            StepKey = m.StepKey,
            LogicalDate = m.LogicalDate,
            RowCount = m.RowCount,
            RunStatus = statuses.GetValueOrDefault(m.RunId),
        }, StringComparer.Ordinal);

        return DataAssetLineage.Build(workflows.Select(w => new LineageWorkflow(w.Id, w.Name, w.IsActive, w.Definition)),
                                      last,
                                      assets.ToDictionary(a => a.Key, a => a.Id, StringComparer.Ordinal),
                                      focus,
                                      depth);
    }

    public static async Task<Dictionary<Guid, string>> RunStatusesAsync(IMilvaBulkDbContextBase context, IEnumerable<Guid> runIds, CancellationToken cancellationToken)
    {
        var ids = runIds.Distinct().ToList();

        if (ids.Count == 0)
            return [];

        var runs = await context.Set<WorkflowRun>().AsNoTracking().Where(r => ids.Contains(r.Id)).Select(r => new { r.Id, r.Status }).ToListAsync(cancellationToken);

        return runs.ToDictionary(r => r.Id, r => r.Status.ToString());
    }

    /// <summary>
    /// The list items of the assets of a graph, with the steps that read and write each.
    /// </summary>
    public static List<DataAssetListItemDto> Items(DataAssetLineageDto graph)
    {
        var steps = graph.Nodes.Where(n => n.Type == "step").ToDictionary(n => n.Id);
        DataAssetStepRef Ref(string id) => steps.TryGetValue(id, out var s) ? new DataAssetStepRef(s.WorkflowId.Value, s.WorkflowName, s.StepKey, s.StepName) : null;

        var writers = graph.Edges.Where(e => e.Kind == "writes").ToLookup(e => e.Target, e => Ref(e.Source));
        var readers = graph.Edges.Where(e => e.Kind == "reads").ToLookup(e => e.Source, e => Ref(e.Target));

        return [.. graph.Nodes.Where(n => n.Type == "asset").Select(n => new DataAssetListItemDto
        {
            Id = n.AssetId,
            Key = n.AssetKey,
            LastMaterialization = n.LastMaterialization,
            Stale = n.Stale,
            StaleBecause = n.StaleBecause,
            Producers = [.. writers[n.Id].Where(r => r != null)],
            Consumers = [.. readers[n.Id].Where(r => r != null)],
        })];
    }
}

/// <summary>
/// Handles <see cref="GetDataAssetListQuery"/>.
/// </summary>
public record GetDataAssetListQueryHandler(IFulowDbContextAccessor DbContextAccessor) : IInterceptable, IListQueryHandler<GetDataAssetListQuery, DataAssetListItemDto>
{
    /// <inheritdoc/>
    public async Task<ListResponse<DataAssetListItemDto>> Handle(GetDataAssetListQuery request, CancellationToken cancellationToken)
    {
        var graph = await DataAssetReader.LineageAsync(DbContextAccessor.GetDbContext(), null, 3, cancellationToken);
        var items = DataAssetReader.Items(graph).AsEnumerable();

        if (!string.IsNullOrWhiteSpace(request.SearchTerm))
        {
            var term = request.SearchTerm.Trim();

            items = items.Where(i => i.Key.Contains(term, StringComparison.OrdinalIgnoreCase)
                                     || i.Producers.Exists(p => p.WorkflowName?.Contains(term, StringComparison.OrdinalIgnoreCase) == true));
        }

        if (request.StaleOnly)
            items = items.Where(i => i.Stale);

        var list = items.OrderBy(i => i.Key, StringComparer.Ordinal).ToList();
        var rowCount = Math.Clamp(request.RowCount ?? 50, 1, 500);
        var pageNumber = Math.Max(1, request.PageNumber ?? 1);
        var totalPages = Math.Max(1, (int)Math.Ceiling(list.Count / (double)rowCount));
        var page = list.Skip((pageNumber - 1) * rowCount).Take(rowCount).ToList();

        return ListResponse<DataAssetListItemDto>.Success(page, "Operation successful!", pageNumber, totalPages, list.Count);
    }
}

/// <summary>
/// Handles <see cref="GetDataAssetDetailQuery"/>.
/// </summary>
public record GetDataAssetDetailQueryHandler(IFulowDbContextAccessor DbContextAccessor) : IInterceptable, IQueryHandler<GetDataAssetDetailQuery, DataAssetDetailDto>
{
    /// <inheritdoc/>
    public async Task<Response<DataAssetDetailDto>> Handle(GetDataAssetDetailQuery request, CancellationToken cancellationToken)
    {
        var key = request.Key?.Trim();

        if (string.IsNullOrEmpty(key))
            return Response<DataAssetDetailDto>.Error(null, "Give the key of the asset.");

        var context = DbContextAccessor.GetDbContext();
        var graph = await DataAssetReader.LineageAsync(context, key, 1, cancellationToken);
        var item = DataAssetReader.Items(graph).Find(i => i.Key == key);

        if (item == null)
            return Response<DataAssetDetailDto>.Error(null, "No step declares this asset and no run has materialized it.");

        var asset = await context.Set<DataAsset>().AsNoTracking().FirstOrDefaultAsync(a => a.Key == key, cancellationToken);
        var history = new List<DataAssetMaterializationDto>();

        if (asset != null)
        {
            var take = Math.Clamp(request.Take, 1, DataAssetMaterialization.KeptPerAsset);
            var rows = await context.Set<DataAssetMaterialization>().AsNoTracking()
                                    .Where(m => m.AssetId == asset.Id)
                                    .OrderByDescending(m => m.MaterializedAt)
                                    .Take(take)
                                    .ToListAsync(cancellationToken);

            var statuses = await DataAssetReader.RunStatusesAsync(context, rows.Select(r => r.RunId), cancellationToken);
            var workflowIds = rows.Select(r => r.WorkflowId).Distinct().ToList();
            var names = await context.Set<Workflow>().AsNoTracking().Where(w => workflowIds.Contains(w.Id)).ToDictionaryAsync(w => w.Id, w => w.Name, cancellationToken);

            history = rows.ConvertAll(m => new DataAssetMaterializationDto
            {
                Id = m.Id,
                MaterializedAt = m.MaterializedAt,
                WorkflowId = m.WorkflowId,
                WorkflowName = names.GetValueOrDefault(m.WorkflowId),
                RunId = m.RunId,
                RunStatus = statuses.GetValueOrDefault(m.RunId),
                StepKey = m.StepKey,
                LogicalDate = m.LogicalDate,
                RowCount = m.RowCount,
            });
        }

        return Response<DataAssetDetailDto>.Success(new DataAssetDetailDto
        {
            Id = item.Id,
            Key = item.Key,
            LastMaterialization = item.LastMaterialization,
            Stale = item.Stale,
            StaleBecause = item.StaleBecause,
            Producers = item.Producers,
            Consumers = item.Consumers,
            CreatedAt = asset?.CreatedAt,
            History = history,
        });
    }
}

/// <summary>
/// Handles <see cref="GetDataAssetLineageQuery"/>.
/// </summary>
public record GetDataAssetLineageQueryHandler(IFulowDbContextAccessor DbContextAccessor) : IInterceptable, IQueryHandler<GetDataAssetLineageQuery, DataAssetLineageDto>
{
    /// <inheritdoc/>
    public async Task<Response<DataAssetLineageDto>> Handle(GetDataAssetLineageQuery request, CancellationToken cancellationToken)
    {
        var key = string.IsNullOrWhiteSpace(request.Key) ? null : request.Key.Trim();

        return Response<DataAssetLineageDto>.Success(await DataAssetReader.LineageAsync(DbContextAccessor.GetDbContext(), key, request.Depth, cancellationToken));
    }
}
