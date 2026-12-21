using Microsoft.EntityFrameworkCore;
using Milvasoft.Core.EntityBases.Concrete;
using Milvasoft.Fulow.Sdk.Domain;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Fulow.Domain;

/// <summary>
/// A data asset of a project: a table, a file or a model that workflow steps read and write, named by a lowercase dotted
/// key such as <c>dwh.mart.daily_sales</c>. Created the first time a step that writes it completes.
/// </summary>
[Table(TableNames.DataAssets)]
[Index(nameof(ProjectId), nameof(Key), IsUnique = true)]
public class DataAsset : BaseEntity<Guid>, IProjectScoped
{
    /// <summary>Longest key.</summary>
    public const int MaxKeyLength = 200;

    /// <inheritdoc/>
    public int ProjectId { get; set; }

    /// <summary>The key: lowercase dotted name.</summary>
    [MaxLength(MaxKeyLength)]
    public string Key { get; set; }

    /// <summary>When it was first seen.</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>When it was last materialized. Null before the first.</summary>
    public DateTime? LastMaterializedAt { get; set; }
}

/// <summary>
/// One refresh of a data asset: a step that writes it completed in a run.
/// </summary>
[Table(TableNames.DataAssetMaterializations)]
[Index(nameof(AssetId), nameof(MaterializedAt))]
[Index(nameof(ProjectId), nameof(MaterializedAt))]
public class DataAssetMaterialization : BaseEntity<Guid>, IProjectScoped
{
    /// <summary>How many materializations of one asset are kept; older ones are removed.</summary>
    public const int KeptPerAsset = 500;

    /// <inheritdoc/>
    public int ProjectId { get; set; }

    /// <summary>The asset.</summary>
    public Guid AssetId { get; set; }

    /// <summary>Key of the asset.</summary>
    [MaxLength(DataAsset.MaxKeyLength)]
    public string AssetKey { get; set; }

    /// <summary>The workflow whose step wrote it.</summary>
    public Guid WorkflowId { get; set; }

    /// <summary>The run.</summary>
    public Guid RunId { get; set; }

    /// <summary>The step of the workflow definition.</summary>
    public Guid StepId { get; set; }

    /// <summary>The key of the step.</summary>
    [MaxLength(100)]
    public string StepKey { get; set; }

    /// <summary>The step run that completed.</summary>
    public Guid? StepRunId { get; set; }

    /// <summary>The time the run is for (<c>run.logicalDate</c>), when it has one.</summary>
    public DateTime? LogicalDate { get; set; }

    /// <summary>When the step completed.</summary>
    public DateTime MaterializedAt { get; set; }

    /// <summary>Rows the step reported (<c>rowCount</c>, or the length of <c>rows</c>), when it did.</summary>
    public long? RowCount { get; set; }
}
