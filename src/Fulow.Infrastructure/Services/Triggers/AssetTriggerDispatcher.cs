using Fulow.Application.Features.Workflows.WorkflowTriggers.Events;
using Fulow.Application.Interfaces.Workflows;
using Fulow.Domain;
using Fulow.Infrastructure.Persistence.Context;
using Fulow.Infrastructure.Services.Assets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fulow.Infrastructure.Services.Triggers;

/// <summary>
/// Starts the runs of asset triggers when the assets they watch are materialized. Called by the workflow engine right
/// after it committed the materializations, so it is driven by the event, not by polling. Also keeps the history of each
/// asset at <see cref="DataAssetMaterialization.KeptPerAsset"/> rows.
/// </summary>
/// <remarks>
/// <para>Each materialization starts at most one run per trigger: it is recorded as an event of the trigger before the run
/// starts. In <c>all</c> mode the materializations waited on are kept in the trigger's runtime state, which is read and
/// written under a lock of the trigger's row, so two instances do not lose one another's.</para>
/// <para>A run started by an asset trigger is one deeper than the run that wrote the asset, and a chain stops at
/// <see cref="EventTriggerOptions.MaxFlowDepth"/>. A workflow is never started by an asset it writes itself.</para>
/// </remarks>
public sealed class AssetTriggerDispatcher(IServiceScopeFactory scopeFactory,
                                           EventTriggerFirer firer,
                                           EventTriggerStore store,
                                           IOptions<EventTriggerOptions> options,
                                           ILogger<AssetTriggerDispatcher> logger) : IAssetTriggerDispatcher
{
    private readonly int _maxDepth = Math.Max(1, options.Value.MaxFlowDepth);

    /// <inheritdoc/>
    public async Task MaterializedAsync(IReadOnlyCollection<Guid> materializationIds, CancellationToken cancellationToken)
    {
        if (materializationIds.Count == 0)
            return;

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<FulowDbContext>();
            var ids = materializationIds.Distinct().ToList();

            var rows = await dbContext.DataAssetMaterializations.IgnoreQueryFilters([FulowDbContext.ProjectFilterName]).AsNoTracking()
                                      .Where(m => ids.Contains(m.Id))
                                      .ToListAsync(cancellationToken);

            if (rows.Count == 0)
                return;

            await DataAssetRecorder.PruneAsync(dbContext, [.. rows.Select(r => r.AssetId)], cancellationToken);

            if (!options.Value.Enabled)
                return;

            var projectIds = rows.Select(r => r.ProjectId).Distinct().ToList();
            var triggers = await (from t in dbContext.WorkflowTriggers.IgnoreQueryFilters([FulowDbContext.ProjectFilterName]).AsNoTracking()
                                  join w in dbContext.Workflows.IgnoreQueryFilters([FulowDbContext.ProjectFilterName]) on t.WorkflowId equals w.Id
                                  join p in dbContext.Projects on t.ProjectId equals p.Id
                                  where t.Kind == WorkflowTriggerKind.Asset && t.IsEnabled && projectIds.Contains(t.ProjectId) && w.IsActive && p.ArchivedAt == null
                                  select t).ToListAsync(cancellationToken);

            if (triggers.Count == 0)
                return;

            var runIds = rows.Select(r => r.RunId).Distinct().ToList();
            var depths = await dbContext.WorkflowRuns.IgnoreQueryFilters([FulowDbContext.ProjectFilterName]).Where(r => runIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.TriggerDepth, cancellationToken);

            var events = rows.OrderBy(r => r.MaterializedAt)
                             .Select(r => new AssetMaterializationEvent(r.Id, r.AssetKey, r.WorkflowId, r.RunId, r.StepKey, r.LogicalDate, r.MaterializedAt, r.RowCount, depths.GetValueOrDefault(r.RunId), r.ProjectId))
                             .ToList();

            foreach (var trigger in triggers)
                await DispatchAsync(dbContext, trigger, events, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Asset triggers could not handle {Count} materializations", materializationIds.Count);
        }
    }

    private async Task DispatchAsync(FulowDbContext dbContext, WorkflowTrigger trigger, List<AssetMaterializationEvent> events, CancellationToken cancellationToken)
    {
        AssetTriggerConfig config;

        try
        {
            config = EventTriggerConfig.Read<AssetTriggerConfig>(trigger.Config);
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException)
        {
            await store.SaveStateAsync(trigger.Id, null, new TriggerStateChange { Checked = false, Error = $"The settings cannot be read: {ex.Message}" }, cancellationToken);
            return;
        }

        // A trigger fires only for materializations in its own project.
        foreach (var materialization in events.Where(e => e.ProjectId == trigger.ProjectId && AssetTriggerEvents.Matches(config, e)))
        {
            var fire = await DecideAsync(dbContext, trigger, config, materialization, cancellationToken);

            if (fire == null)
            {
                await store.SaveStateAsync(trigger.Id, null, new TriggerStateChange(), cancellationToken);
                continue;
            }

            var refusal = AssetTriggerEvents.Refusal(fire, trigger.WorkflowId, _maxDepth);

            if (refusal != null)
            {
                logger.LogInformation("Asset trigger {TriggerId} did not start a run for {Materialization}: {Reason}", trigger.Id, materialization.Id, refusal);
                await store.SaveStateAsync(trigger.Id, null, new TriggerStateChange { Error = refusal }, cancellationToken);
                continue;
            }

            var result = await firer.FireAsync(trigger,
                                               config,
                                               AssetTriggerEvents.ToEvent(fire, materialization),
                                               AssetTriggerEvents.KeyOf(materialization),
                                               AssetTriggerEvents.DepthOf(fire) + 1,
                                               cancellationToken,
                                               AssetTriggerEvents.LogicalDateOf(fire, materialization));

            await store.SaveStateAsync(trigger.Id, null, new TriggerStateChange { Error = result.Error }, cancellationToken);
        }
    }

    /// <summary>
    /// The materializations a run starts for, or null when it waits for more. In <c>all</c> mode the state is changed
    /// under a lock of the trigger's row.
    /// </summary>
    private static async Task<IReadOnlyList<AssetMaterializationEvent>> DecideAsync(FulowDbContext dbContext, WorkflowTrigger trigger, AssetTriggerConfig config, AssetMaterializationEvent materialization, CancellationToken cancellationToken)
    {
        if (config.Mode != "all")
            return AssetTriggerEvents.Decide(config, null, materialization).Fire;

        IReadOnlyList<AssetMaterializationEvent> fire = null;

        await dbContext.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);

            var state = (await dbContext.Database.SqlQuery<string>($"""SELECT "RuntimeState" AS "Value" FROM "WorkflowTriggers" WHERE "Id" = {trigger.Id} FOR UPDATE""").ToListAsync(ct)).FirstOrDefault();
            var decision = AssetTriggerEvents.Decide(config, state, materialization);

            await dbContext.WorkflowTriggers.IgnoreQueryFilters([FulowDbContext.ProjectFilterName])
                           .Where(t => t.Id == trigger.Id)
                           .ExecuteUpdateAsync(s => s.SetProperty(t => t.RuntimeState, decision.State), ct);

            await transaction.CommitAsync(ct);

            fire = decision.Fire;
        }, cancellationToken);

        return fire;
    }
}
