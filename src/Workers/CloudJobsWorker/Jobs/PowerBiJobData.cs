using CloudJobsWorker.Options;
using Milvasoft.Fulow.Sdk.Worker.Attributes;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace CloudJobsWorker.Jobs;

/// <summary>
/// Fields every Power BI job has: the tenant connection and the workspace.
/// </summary>
public interface IPowerBiJobData
{
    /// <summary>Power BI connection configured on the worker.</summary>
    string ConnectionName { get; }

    /// <summary>Connection fields that fill or override the named connection.</summary>
    PowerBiConnection Connection { get; }

    /// <summary>Workspace id, or its name (looked up).</summary>
    string Workspace { get; }
}

/// <summary>
/// What an enhanced refresh processes.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PowerBiRefreshType
{
    /// <summary>Processes the data and recalculates everything (the service's default).</summary>
    Full,

    /// <summary>Processes only what needs it, like a scheduled refresh.</summary>
    Automatic,

    /// <summary>Loads the data without recalculating.</summary>
    DataOnly,

    /// <summary>Recalculates without loading data.</summary>
    Calculate,

    /// <summary>Empties the objects.</summary>
    ClearValues,

    /// <summary>Defragments the dictionaries.</summary>
    Defragment
}

/// <summary>
/// How an enhanced refresh commits.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PowerBiCommitMode
{
    /// <summary>All objects or none (the service's default).</summary>
    Transactional,

    /// <summary>Each batch commits on its own; a failure keeps what was already committed.</summary>
    PartialBatch
}

/// <summary>
/// A table, or one partition of it, for an enhanced refresh.
/// </summary>
public class PowerBiRefreshObject
{
    /// <summary>Table name.</summary>
    [Required]
    [Description("Table name")]
    public string Table { get; set; }

    /// <summary>Partition name; empty refreshes the whole table.</summary>
    [Description("Partition name (empty = the whole table)")]
    public string Partition { get; set; }
}

/// <summary>
/// Refreshes a Power BI semantic model (dataset) and waits until the refresh ends.
/// </summary>
public class PowerBiDatasetRefreshJobData : WaitableJobDataBase, IPowerBiJobData
{
    /// <summary>Dynamic enum key of the Power BI connection names.</summary>
    public const string ConnectionsKey = "CloudJobsWorker:PowerBi";

    /// <summary>Power BI connection configured on the worker.</summary>
    [Description("Power BI connection configured on the worker")]
    [DynamicEnum(ConnectionsKey)]
    public string ConnectionName { get; set; }

    /// <summary>Connection fields that fill or override the named connection.</summary>
    [Description("Connection fields (override the named connection). Use {{secret:name}} for the client secret")]
    public PowerBiConnection Connection { get; set; }

    /// <summary>Workspace id, or its name.</summary>
    [Required]
    [Description("Workspace id or name")]
    public string Workspace { get; set; }

    /// <summary>Semantic model (dataset) id, or its name.</summary>
    [Required]
    [Description("Semantic model (dataset) id or name")]
    public string Dataset { get; set; }

    /// <summary>
    /// Uses the enhanced refresh API even without its options. Any of the options below turns it on by itself. Enhanced refresh
    /// needs a Premium, Premium per user or Fabric capacity; it can be stopped and reports per-object progress.
    /// </summary>
    [DefaultValue(false)]
    [Description("Use the enhanced refresh API (Premium/Fabric capacity); any option below turns it on")]
    public bool Enhanced { get; set; }

    /// <summary>Enhanced refresh: what to process. Empty is Full.</summary>
    [Description("Enhanced: refresh type (empty = Full)")]
    public PowerBiRefreshType? Type { get; set; }

    /// <summary>Enhanced refresh: how to commit. Empty is Transactional.</summary>
    [Description("Enhanced: commit mode (empty = Transactional)")]
    public PowerBiCommitMode? CommitMode { get; set; }

    /// <summary>Enhanced refresh: most objects processed at once.</summary>
    [Range(1, 30)]
    [Description("Enhanced: most objects processed in parallel (empty = 10)")]
    public int? MaxParallelism { get; set; }

    /// <summary>Enhanced refresh: how often the service retries before the refresh fails.</summary>
    [Range(0, 10)]
    [Description("Enhanced: retries inside Power BI before the refresh fails (empty = 0)")]
    public int? RetryCount { get; set; }

    /// <summary>Enhanced refresh: only these tables or partitions. Empty refreshes the whole model.</summary>
    [Description("Enhanced: tables / partitions to refresh (empty = the whole model)")]
    public List<PowerBiRefreshObject> Objects { get; set; }

    /// <summary>Enhanced refresh: whether incremental refresh policies apply. Empty is the service's default (true).</summary>
    [Description("Enhanced: apply incremental refresh policies (empty = yes)")]
    public bool? ApplyRefreshPolicy { get; set; }

    /// <summary>Enhanced refresh with an incremental refresh policy: the date the policy treats as today (yyyy-MM-dd).</summary>
    [Description("Enhanced: effective date of the incremental refresh policy (yyyy-MM-dd)")]
    public string EffectiveDate { get; set; }
}

/// <summary>
/// Refreshes a Power BI dataflow (Gen1) and waits until the refresh ends.
/// </summary>
public class PowerBiDataflowRefreshJobData : WaitableJobDataBase, IPowerBiJobData
{
    /// <summary>Power BI connection configured on the worker.</summary>
    [Description("Power BI connection configured on the worker")]
    [DynamicEnum(PowerBiDatasetRefreshJobData.ConnectionsKey)]
    public string ConnectionName { get; set; }

    /// <summary>Connection fields that fill or override the named connection.</summary>
    [Description("Connection fields (override the named connection). Use {{secret:name}} for the client secret")]
    public PowerBiConnection Connection { get; set; }

    /// <summary>Workspace id, or its name.</summary>
    [Required]
    [Description("Workspace id or name")]
    public string Workspace { get; set; }

    /// <summary>Dataflow id, or its name.</summary>
    [Required]
    [Description("Dataflow id or name")]
    public string Dataflow { get; set; }
}

/// <summary>
/// Runs a DAX query against a semantic model and returns its rows.
/// </summary>
public class PowerBiExecuteDaxQueryJobData : IPowerBiJobData
{
    /// <summary>Power BI connection configured on the worker.</summary>
    [Description("Power BI connection configured on the worker")]
    [DynamicEnum(PowerBiDatasetRefreshJobData.ConnectionsKey)]
    public string ConnectionName { get; set; }

    /// <summary>Connection fields that fill or override the named connection.</summary>
    [Description("Connection fields (override the named connection). Use {{secret:name}} for the client secret")]
    public PowerBiConnection Connection { get; set; }

    /// <summary>Workspace id, or its name.</summary>
    [Required]
    [Description("Workspace id or name")]
    public string Workspace { get; set; }

    /// <summary>Semantic model (dataset) id, or its name.</summary>
    [Required]
    [Description("Semantic model (dataset) id or name")]
    public string Dataset { get; set; }

    /// <summary>The DAX query, for example EVALUATE SUMMARIZECOLUMNS('Date'[Year], "Sales", [Total Sales]).</summary>
    [Required]
    [Description("DAX query (EVALUATE ...)")]
    [CodeEditor(EditorKinds.Text)]
    public string Query { get; set; }

    /// <summary>Runs the query as this user, so row-level security applies (user principal name).</summary>
    [Description("Run as this user so row-level security applies (UPN)")]
    public string ImpersonatedUserName { get; set; }

    /// <summary>Most rows to return. The worker's MaxDaxRows caps it.</summary>
    [DefaultValue(1000)]
    [Range(1, 100000)]
    [Description("Most rows to return")]
    public int MaxRows { get; set; } = 1000;

    /// <summary>Keeps columns whose value is empty in every row object.</summary>
    [DefaultValue(true)]
    [Description("Keep empty (null) values in the rows")]
    public bool IncludeNulls { get; set; } = true;

    /// <summary>Turns column names such as Sales[Amount] and [Total] into Amount and Total.</summary>
    [DefaultValue(true)]
    [Description("Short column names: Sales[Amount] becomes Amount")]
    public bool ShortColumnNames { get; set; } = true;
}

/// <summary>
/// File format of a report export.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PowerBiExportFormat
{
    /// <summary>PDF (Power BI and paginated reports).</summary>
    PDF,

    /// <summary>PowerPoint (Power BI and paginated reports).</summary>
    PPTX,

    /// <summary>PNG image (Power BI reports: one page).</summary>
    PNG,

    /// <summary>Excel (paginated reports).</summary>
    XLSX,

    /// <summary>Word (paginated reports).</summary>
    DOCX,

    /// <summary>CSV (paginated reports).</summary>
    CSV,

    /// <summary>XML (paginated reports).</summary>
    XML,

    /// <summary>Web archive (paginated reports).</summary>
    MHTML,

    /// <summary>Image, TIFF by default (paginated reports).</summary>
    IMAGE,

    /// <summary>Accessible PDF (paginated reports).</summary>
    ACCESSIBLEPDF
}

/// <summary>
/// Exports a Power BI or paginated report to a file and stores it as a file of the run.
/// </summary>
public class PowerBiExportReportJobData : WaitableJobDataBase, IPowerBiJobData
{
    /// <summary>Power BI connection configured on the worker.</summary>
    [Description("Power BI connection configured on the worker")]
    [DynamicEnum(PowerBiDatasetRefreshJobData.ConnectionsKey)]
    public string ConnectionName { get; set; }

    /// <summary>Connection fields that fill or override the named connection.</summary>
    [Description("Connection fields (override the named connection). Use {{secret:name}} for the client secret")]
    public PowerBiConnection Connection { get; set; }

    /// <summary>Workspace id, or its name.</summary>
    [Required]
    [Description("Workspace id or name")]
    public string Workspace { get; set; }

    /// <summary>Report id, or its name.</summary>
    [Required]
    [Description("Report id or name")]
    public string Report { get; set; }

    /// <summary>File format.</summary>
    [DefaultValue(PowerBiExportFormat.PDF)]
    [Description("File format (XLSX, DOCX, CSV, XML, MHTML, IMAGE, ACCESSIBLEPDF are for paginated reports)")]
    public PowerBiExportFormat Format { get; set; } = PowerBiExportFormat.PDF;

    /// <summary>Power BI report: page names (the page's internal name, such as ReportSection2) to export; empty exports all.</summary>
    [Description("Power BI report: page names to export (empty = all pages)")]
    public List<string> Pages { get; set; }

    /// <summary>Power BI report: a filter in URL filter syntax, for example Store/Territory eq 'NC'.</summary>
    [Description("Power BI report: filter (URL filter syntax, e.g. Store/Territory eq 'NC')")]
    public string Filter { get; set; }

    /// <summary>Power BI report: name of a bookmark to apply.</summary>
    [Description("Power BI report: bookmark name to apply")]
    public string Bookmark { get; set; }

    /// <summary>Paginated report: parameter values by parameter name.</summary>
    [Description("Paginated report: parameter values (name: value)")]
    public Dictionary<string, string> Parameters { get; set; }

    /// <summary>Runs the export as this user, so row-level security applies (user principal name).</summary>
    [Description("Run as this user so row-level security applies (UPN)")]
    public string ImpersonatedUserName { get; set; }

    /// <summary>Name of the stored file; empty uses the report's name and the format's extension.</summary>
    [Description("File name (empty = report name + extension)")]
    public string FileName { get; set; }

    /// <summary>Days to keep the file; empty uses the API's default.</summary>
    [Range(0, 3650)]
    [Description("Days to keep the file (empty = the API's default)")]
    public int? RetentionDays { get; set; }
}

/// <summary>
/// Reads the refresh history of a semantic model.
/// </summary>
public class PowerBiRefreshHistoryJobData : IPowerBiJobData
{
    /// <summary>Power BI connection configured on the worker.</summary>
    [Description("Power BI connection configured on the worker")]
    [DynamicEnum(PowerBiDatasetRefreshJobData.ConnectionsKey)]
    public string ConnectionName { get; set; }

    /// <summary>Connection fields that fill or override the named connection.</summary>
    [Description("Connection fields (override the named connection). Use {{secret:name}} for the client secret")]
    public PowerBiConnection Connection { get; set; }

    /// <summary>Workspace id, or its name.</summary>
    [Required]
    [Description("Workspace id or name")]
    public string Workspace { get; set; }

    /// <summary>Semantic model (dataset) id, or its name.</summary>
    [Required]
    [Description("Semantic model (dataset) id or name")]
    public string Dataset { get; set; }

    /// <summary>Most refreshes to return, newest first.</summary>
    [DefaultValue(10)]
    [Range(1, 100)]
    [Description("Most refreshes to return, newest first")]
    public int Top { get; set; } = 10;

    /// <summary>Fails the job when the newest refresh failed.</summary>
    [DefaultValue(false)]
    [Description("Fail when the newest refresh failed")]
    public bool FailOnLastFailed { get; set; }
}
