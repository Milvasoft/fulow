using System.Text.Json.Serialization;

namespace Milvasoft.Fulow.Sdk.Domain.JsonModels;

/// <summary>
/// The data assets (tables, files, models) a step reads and writes, by key: lowercase dotted names such as
/// <c>dwh.staging.orders</c>. When the step completes, Fulow records a materialization of every asset it writes.
/// </summary>
public class WorkflowStepAssets
{
    /// <summary>
    /// Keys of the assets the step reads.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string> Reads { get; set; }

    /// <summary>
    /// Keys of the assets the step writes.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string> Writes { get; set; }
}
