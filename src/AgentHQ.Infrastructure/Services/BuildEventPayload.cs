using System.Text.Json;
using AgentHQ.Infrastructure.Stores;

namespace AgentHQ.Infrastructure.Services;

/// <summary>Reads optional v2 fields from a stored build-event payload. Legacy rows stay incomplete.</summary>
public static class BuildEventPayload
{
    public static JsonElement? Parse(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string? Str(BuildStepEventRow row, string name)
    {
        var el = Parse(row.Payload);
        if (el is not JsonElement e || e.ValueKind != JsonValueKind.Object) return null;
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) return null;
        var s = v.GetString();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    public static string? OperationId(BuildStepEventRow row) => Str(row, "operationId");
    public static string? EventId(BuildStepEventRow row) => Str(row, "eventId");
    public static string? Attempt(BuildStepEventRow row) => Str(row, "attempt");

    public static bool Incomplete(BuildStepEventRow row)
    {
        var el = Parse(row.Payload);
        if (el is not JsonElement e || e.ValueKind != JsonValueKind.Object) return true;
        if (e.TryGetProperty("incomplete", out var inc) && inc.ValueKind == JsonValueKind.True) return true;
        var schema = e.TryGetProperty("schema", out var s) && s.ValueKind == JsonValueKind.String
            ? s.GetString() : null;
        if (schema != "build-events/v2") return true;
        return string.IsNullOrWhiteSpace(OperationId(row));
    }
}
