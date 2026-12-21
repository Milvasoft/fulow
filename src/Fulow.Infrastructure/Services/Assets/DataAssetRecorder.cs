using Fulow.Application.Workflows;
using Fulow.Domain;
using Fulow.Infrastructure.Persistence.Context;
using Microsoft.EntityFrameworkCore;

namespace Fulow.Infrastructure.Services.Assets;

/// <summary>
/// A step that completed and writes data assets.
/// </summary>
/// <param name="Run">The run.</param>
/// <param name="Step">The step of the run's definition.</param>
/// <param name="StepRunId">The step run that completed.</param>
/// <param name="Result">What the step returned, for the row count.</param>
/// <param name="At">When it completed.</param>
public sealed record CompletedAssetStep(WorkflowRun Run, WorkflowStepDefinition Step, Guid? StepRunId, string Result, DateTime At);

/// <summary>
/// Records the materializations of the data assets that completed steps write, in the engine's transaction.
/// </summary>
public static class DataAssetRecorder
{
    /// <summary>
    /// Whether a step that has just completed in a run records materializations: it writes assets, and the run is not a
    /// test run from the editor.
    /// </summary>
    public static bool Records(WorkflowRun run, WorkflowStepDefinition step) => !run.IsTest && step.Assets?.Writes is { Count: > 0 };

    /// <summary>
    /// Creates the assets on first sight, moves their last materialization time forward and adds a materialization of
    /// each asset the steps write. The materializations are added to the context; the caller saves them.
    /// </summary>
    /// <returns>The materializations added.</returns>
    public static async Task<List<DataAssetMaterialization>> RecordAsync(FulowDbContext dbContext, IReadOnlyCollection<CompletedAssetStep> steps, CancellationToken cancellationToken)
    {
        var added = new List<DataAssetMaterialization>();

        if (steps.Count == 0)
            return added;

        var writes = steps.SelectMany(s => s.Step.Assets.Writes.Where(WorkflowAssets.IsValidKey).Distinct(StringComparer.Ordinal).Select(key => (Step: s, Key: key))).ToList();

        // In one order, so two passes that write the same assets lock their rows in the same order.
        var latest = writes.GroupBy(w => (w.Step.Run.ProjectId, w.Key))
                           .Select(g => (g.Key.ProjectId, g.Key.Key, At: g.Max(w => w.Step.At)))
                           .OrderBy(a => a.ProjectId)
                           .ThenBy(a => a.Key, StringComparer.Ordinal)
                           .ToList();

        var ids = new Dictionary<(int, string), Guid>();

        foreach (var (projectId, key, at) in latest)
        {
            var id = Guid.CreateVersion7();

            // ON CONFLICT: two instances may see the same asset first at once.
            var stored = await dbContext.Database.SqlQuery<Guid>($"""
                INSERT INTO "DataAssets" ("Id", "ProjectId", "Key", "CreatedAt", "LastMaterializedAt")
                VALUES ({id}, {projectId}, {key}, {at}, {at})
                ON CONFLICT ("ProjectId", "Key") DO UPDATE SET "LastMaterializedAt" = GREATEST("DataAssets"."LastMaterializedAt", EXCLUDED."LastMaterializedAt")
                RETURNING "Id" AS "Value"
                """).ToListAsync(cancellationToken);

            ids[(projectId, key)] = stored[0];
        }

        foreach (var (step, key) in writes)
        {
            var materialization = new DataAssetMaterialization
            {
                Id = Guid.CreateVersion7(),
                ProjectId = step.Run.ProjectId,
                AssetId = ids[(step.Run.ProjectId, key)],
                AssetKey = key,
                WorkflowId = step.Run.WorkflowId,
                RunId = step.Run.Id,
                StepId = step.Step.Id,
                StepKey = step.Step.Key?.Length > 100 ? step.Step.Key[..100] : step.Step.Key,
                StepRunId = step.StepRunId,
                LogicalDate = step.Run.LogicalDate,
                MaterializedAt = step.At,
                RowCount = WorkflowAssets.ReadRowCount(step.Result),
            };

            dbContext.Entry(materialization).State = EntityState.Added;
            added.Add(materialization);
        }

        return added;
    }

    /// <summary>
    /// Removes the materializations of the assets beyond the newest <see cref="DataAssetMaterialization.KeptPerAsset"/>.
    /// </summary>
    public static Task<int> PruneAsync(FulowDbContext dbContext, IReadOnlyCollection<Guid> assetIds, CancellationToken cancellationToken)
    {
        var ids = assetIds.Distinct().ToArray();

        if (ids.Length == 0)
            return Task.FromResult(0);

        var keep = DataAssetMaterialization.KeptPerAsset;

        return dbContext.Database.ExecuteSqlAsync($"""
            DELETE FROM "DataAssetMaterializations" m
            WHERE m."AssetId" = ANY({ids})
              AND m."MaterializedAt" < (SELECT x."MaterializedAt" FROM "DataAssetMaterializations" x
                                        WHERE x."AssetId" = m."AssetId"
                                        ORDER BY x."MaterializedAt" DESC
                                        OFFSET {keep - 1} LIMIT 1)
            """, cancellationToken);
    }
}
