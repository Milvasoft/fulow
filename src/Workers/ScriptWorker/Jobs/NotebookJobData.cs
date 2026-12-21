using Milvasoft.Fulow.Sdk.Worker.Attributes;
using System.ComponentModel;
using System.Text.Json;

namespace ScriptWorker.Jobs;

/// <summary>
/// Job data for running a Jupyter notebook with papermill.
/// </summary>
/// <remarks>
/// Values in <see cref="Parameters"/>, <see cref="Environment"/> and <see cref="InputFiles"/> may hold
/// <c>{{secret:name}}</c> references; Fulow puts the secret in only when it sends the job to this worker.
/// </remarks>
public class NotebookJobData
{
    /// <summary>
    /// The notebook (.ipynb JSON) to run. Set this or <see cref="NotebookFile"/>.
    /// </summary>
    [Description("The .ipynb content to run (set this or Notebook file). Python notebooks only.")]
    [CodeEditor(EditorKinds.Json)]
    public string Notebook { get; set; }

    /// <summary>
    /// A notebook stored in Fulow Files, as its <c>fulow://</c> ref, or from an earlier step's output. Set this or
    /// <see cref="Notebook"/>. Needs the worker's file settings.
    /// </summary>
    [Description("A .ipynb file in Fulow Files (set this or Notebook)")]
    [FileInput(Accept = ".ipynb,application/x-ipynb+json", MaxSizeMb = 20)]
    public string NotebookFile { get; set; }

    /// <summary>
    /// Values injected into the notebook as Python variables, papermill style: a cell after the one tagged
    /// <c>parameters</c> sets them, so they override its defaults.
    /// </summary>
    [Description("Values set as Python variables in a cell after the one tagged 'parameters', e.g. { \"run_date\": \"{{ input.date }}\", \"limit\": 100 }")]
    public Dictionary<string, object> Parameters { get; set; }

    /// <summary>
    /// Packages installed with uv before the run, next to papermill and ipykernel (<c>pandas==2.2.3</c>).
    /// </summary>
    [Description("Python packages installed with uv first, e.g. pandas==2.2.3")]
    public List<string> Dependencies { get; set; }

    /// <summary>
    /// A requirements.txt, one requirement per line, installed with <see cref="Dependencies"/>.
    /// </summary>
    [Description("requirements.txt content, one requirement per line")]
    [CodeEditor(EditorKinds.Text)]
    public string Requirements { get; set; }

    /// <summary>
    /// Environment variables of the run. Names starting with <c>FULOW_</c> are reserved.
    /// </summary>
    [Description("Environment variables, e.g. { \"DB_URL\": \"{{secret:warehouse-url}}\" }")]
    public Dictionary<string, string> Environment { get; set; }

    /// <summary>
    /// Files written to the notebook's working folder before the run, by relative path.
    /// </summary>
    [Description("Files written next to the notebook before the run, path -> content")]
    public Dictionary<string, string> InputFiles { get; set; }

    /// <summary>
    /// Seconds a single cell may run before the run fails. 0 = no limit per cell.
    /// </summary>
    [DefaultValue(0)]
    [Description("Seconds one cell may run (0 = no limit per cell)")]
    public int CellTimeoutSeconds { get; set; }

    /// <summary>
    /// Stores the executed notebook, with every cell's output, as a Fulow file and puts its ref in the result.
    /// </summary>
    [DefaultValue(true)]
    [Description("Keep the executed notebook, with its outputs, as a file of the run")]
    public bool SaveExecutedNotebook { get; set; } = true;

    /// <summary>
    /// Where the notebook runs: <c>Docker</c> (a new container) or <c>Process</c> (only if the worker allows it).
    /// </summary>
    [DefaultValue(ScriptRunnerKind.Docker)]
    [Description("Docker: a new container per run (default). Process: directly on the worker's machine, only if the worker allows it.")]
    public ScriptRunnerKind Runner { get; set; } = ScriptRunnerKind.Docker;

    /// <summary>
    /// Container image instead of the worker's Python image (only if the worker allows custom images).
    /// </summary>
    [Description("Container image instead of the worker's Python image (only if the worker allows custom images)")]
    public string Image { get; set; }

    /// <summary>
    /// Whether the container may use the network. Installing packages needs it, unless they are in the worker's uv cache.
    /// </summary>
    [DefaultValue(true)]
    [Description("Give the container network access (needed to install packages that are not in the worker's cache)")]
    public bool NetworkEnabled { get; set; } = true;

    /// <summary>
    /// CPUs for the container. 0 = the worker's default.
    /// </summary>
    [DefaultValue(0)]
    [Description("CPUs for the container, e.g. 0.5 or 2 (0 = worker default)")]
    public double CpuLimit { get; set; }

    /// <summary>
    /// Memory for the container, e.g. <c>1g</c>. Empty = the worker's default.
    /// </summary>
    [Description("Memory for the container, e.g. 1g (empty = worker default)")]
    public string MemoryLimit { get; set; }

    /// <summary>
    /// Seconds the whole run may take. 0 = only the job's execution timeout.
    /// </summary>
    [DefaultValue(0)]
    [Description("Seconds before the run is stopped (0 = only the job's execution timeout)")]
    public int TimeoutSeconds { get; set; }
}

/// <summary>
/// Result of a notebook run.
/// </summary>
public class NotebookResult
{
    /// <summary>
    /// Exit code of papermill.
    /// </summary>
    public int ExitCode { get; set; }

    /// <summary>
    /// Values the cells returned through <c>::fulow-output::</c> lines or the outputs file.
    /// </summary>
    public Dictionary<string, JsonElement> Outputs { get; set; } = [];

    /// <summary>
    /// Code cells of the notebook, the injected parameters cell included.
    /// </summary>
    public int CodeCells { get; set; }

    /// <summary>
    /// Code cells that ran.
    /// </summary>
    public int CellsRun { get; set; }

    /// <summary>
    /// Text output of the last cell.
    /// </summary>
    public string LastOutput { get; set; }

    /// <summary>
    /// Whether the notebook has a cell tagged <c>parameters</c>; without one the parameters were put first.
    /// </summary>
    public bool HasParametersCell { get; set; }

    /// <summary>
    /// The executed notebook as a Fulow file ref, when it was stored.
    /// </summary>
    public string NotebookFile { get; set; }

    /// <summary>
    /// The executed notebook itself, when it could not be stored as a file and is small enough.
    /// </summary>
    public JsonElement? ExecutedNotebook { get; set; }

    /// <summary>
    /// How long the run took, including installing packages.
    /// </summary>
    public long DurationMs { get; set; }

    /// <summary>
    /// Runner the notebook ran with.
    /// </summary>
    public string Runner { get; set; }

    /// <summary>
    /// Container image, for the Docker runner.
    /// </summary>
    public string Image { get; set; }
}
