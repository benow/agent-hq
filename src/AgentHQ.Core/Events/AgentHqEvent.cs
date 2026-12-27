using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AgentHQ.Core.Events;

/// <summary>An Agent HQ event: one row in the events table, one SSE message.</summary>
public sealed record AgentHqEvent(
    long Seq,
    string Type,
    JsonElement Payload,
    DateTimeOffset At)
{
    public static AgentHqEvent Create(long seq, string type, object payload, DateTimeOffset at) =>
        new(seq, type,
            JsonSerializer.SerializeToElement(payload, JsonOpts),
            at);

    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Adds the event envelope fields (seq, at, type) to an object payload so every
    /// stored event is self-describing even outside the SSE frame (plan-report-metadata R6).
    /// Non-object payloads are left unchanged; a malformed payload is returned verbatim.</summary>
    public static string EnrichPayloadJson(string json, long seq, string type, DateTimeOffset at)
    {
        try
        {
            var node = JsonNode.Parse(json);
            if (node is not JsonObject obj) return json;
            obj["seq"] = seq;
            obj["at"] = at.ToString("O");
            obj["type"] = type;
            return obj.ToJsonString(JsonOpts);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            // The payload is not an object, not JSON, or carries duplicate keys: the envelope
            // lives on the event row itself, so leave the raw column untouched rather than
            // corrupting it (logged by the caller's append path on the event row envelope).
            return json;
        }
    }
}

public static class EventTypes
{
    public const string SessionCreated = "session.created";
    public const string SessionUpdated = "session.updated";
    public const string PlanCreated = "plan.created";
    public const string PlanUpdated = "plan.updated";
    public const string PlanStatusChanged = "plan.status_changed";
    public const string PlanSessionLinked = "plan.session_linked";
    public const string PlanBlocked = "plan.blocked";
    public const string PlanUnblocked = "plan.unblocked";
    public const string HookRejected = "hook.rejected";

    // Plan identity (D11): the registration moved to another file, or was deleted. Agent HQ
    // never deletes the file on disk, and neither event carries file content.
    public const string PlanFileChanged = "plan.file_changed";
    public const string PlanDeleted = "plan.deleted";

    // Ledger reconciliation (plan-ledger-reconcile): a priority changed by the reconcile CLI.
    public const string PlanReconciled = "plan.reconciled";

    // Plan report metadata (plan-report-metadata R6): bulk/archive/reconcile transitions and
    // supersession are housekeeping event types, never fake plan.status_changed stamps.
    public const string PlanBulkStatusChanged = "plan.bulk_status_changed";
    public const string PlanMetadataChanged = "plan.metadata_changed";
    public const string PlanSuperseded = "plan.superseded";
    public const string PlanOutcomeRecorded = "plan.outcome_recorded";

    // Plan claim + write scope (agent-hq-collision-guards): who is implementing, and which
    // paths it declared. Claim/release carry the holder and the worktree/branch; the scope
    // event carries the replaced list.
    public const string PlanClaimed = "plan.claimed";
    public const string PlanReleased = "plan.released";
    public const string PlanWriteScopeChanged = "plan.write_scope_changed";

    // Exchange (D20). Payloads carry metadata only — id, kind, state, sender, recipient,
    // thread, hop — never bodies or bytes. Unknown types already render in the activity panel;
    // only the UI's describe() formatting reads these.
    public const string ExchangeCreated = "exchange.created";
    public const string ExchangeClaimed = "exchange.claimed";
    public const string ExchangeAnswered = "exchange.answered";
    public const string ExchangeAcknowledged = "exchange.acknowledged";
    public const string ExchangeExpired = "exchange.expired";
    public const string ExchangeKilled = "exchange.killed";
    public const string ExchangeResync = "exchange.resync";
    public const string ExchangePresence = "exchange.presence";

    public static readonly IReadOnlyList<string> ExchangeTypes = new[]
    {
        ExchangeCreated, ExchangeClaimed, ExchangeAnswered, ExchangeAcknowledged,
        ExchangeExpired, ExchangeKilled, ExchangeResync, ExchangePresence
    };
}
