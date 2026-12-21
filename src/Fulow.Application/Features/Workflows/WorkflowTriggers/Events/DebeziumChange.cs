using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fulow.Application.Features.Workflows.WorkflowTriggers.Events;

/// <summary>
/// Reads a Debezium change event (from Kafka or any other broker a Debezium server writes to) into the shape of a database
/// trigger's event, so a workflow reads <c>input.operation</c>, <c>input.table</c>, <c>input.row</c> and
/// <c>input.oldRow</c> whether the change came from Fulow's own database trigger or from Debezium.
/// </summary>
/// <remarks>
/// Both envelopes are read: with the schema (<c>{ schema, payload }</c>) and without it. <c>op</c> c and r (a snapshot
/// read) are insert, u update, d delete, t truncate. An empty body is Debezium's tombstone after a delete.
/// </remarks>
public static class DebeziumChange
{
    /// <summary>The body format that turns this on.</summary>
    public const string Format = "debezium";

    /// <summary>
    /// The change in a message body; null when the body is not a Debezium change event.
    /// </summary>
    public static JsonObject Read(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return new JsonObject { ["operation"] = "tombstone" };

        JsonNode node;

        try
        {
            node = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }

        if (node is not JsonObject envelope)
            return null;

        var payload = envelope["payload"] is JsonObject inner && envelope.ContainsKey("schema") ? inner : envelope;

        if (payload["op"] is not JsonValue opValue || opValue.GetValueKind() != JsonValueKind.String)
            return null;

        var op = opValue.GetValue<string>();

        var operation = op switch
        {
            "c" or "r" => "insert",
            "u" => "update",
            "d" => "delete",
            "t" => "truncate",
            _ => null,
        };

        if (operation == null)
            return null;

        var source = payload["source"] as JsonObject;

        return new JsonObject
        {
            ["operation"] = operation,
            ["snapshot"] = op == "r",
            ["database"] = source?["db"]?.DeepClone(),
            ["schema"] = (source?["schema"] ?? source?["db"])?.DeepClone(),
            ["table"] = (source?["table"] ?? source?["collection"])?.DeepClone(),
            ["row"] = payload["after"]?.DeepClone(),
            ["oldRow"] = payload["before"]?.DeepClone(),
            ["connector"] = source?["connector"]?.DeepClone(),
            ["commitTime"] = source?["ts_ms"] is JsonValue ts && ts.TryGetValue<long>(out var ms) ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : null,
            ["source"] = source?.DeepClone(),
        };
    }
}
