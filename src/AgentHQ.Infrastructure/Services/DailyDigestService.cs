using System.Text.Json;
using AgentHQ.Core.Events;
using AgentHQ.Infrastructure.Events;

namespace AgentHQ.Infrastructure.Services;

public sealed record DailyDigestTransition(
    string Type, string? FromStatus, string? ToStatus, DateTimeOffset At, long Seq,
    string Actor, string? ActorType, string ActorHarness, string? Note, string? Command,
    bool Housekeeping);

public sealed record DailyDigestItem(PlanView? Plan, string PlanId, string Slug,
    DailyDigestTransition Transition);

public sealed record DailyDigestResult(DateTimeOffset Since, DateTimeOffset Until,
    IReadOnlyList<DailyDigestItem> Items);

/// <summary>
/// Read-only report feed (plan-report-metadata R7): the plans that changed status in the
/// half-open window [since, until), with the plan metadata inline (no full markdown), the
/// transition (from→to, at, actor, actorHarness, note), and bulk/supersede housekeeping
/// marked. Deterministic ordering: time, then slug, then event seq. No model summarisation.
/// </summary>
public sealed class DailyDigestService
{
    public const int MaxRangeDays = 31;
    public static readonly TimeSpan MaxRange = TimeSpan.FromDays(MaxRangeDays);

    private readonly IEventStore _events;
    private readonly FleetService _fleet;
    private readonly Serilog.ILogger _log;

    public DailyDigestService(IEventStore events, FleetService fleet, Serilog.ILogger? logger = null)
    {
        _events = events;
        _fleet = fleet;
        _log = (logger ?? Serilog.Log.ForContext<DailyDigestService>()).ForContext("Subsystem", "plans");
    }

    private static readonly string[] DigestTypes =
    {
        EventTypes.PlanStatusChanged,
        EventTypes.PlanBulkStatusChanged,
        EventTypes.PlanReconciled,
        EventTypes.PlanSuperseded,
        EventTypes.PlanOutcomeRecorded
    };

    public async Task<DailyDigestResult> BuildAsync(DateTimeOffset since, DateTimeOffset until,
        CancellationToken ct = default)
    {
        if (since >= until)
            throw new ArgumentException("since must be before until", nameof(since));
        if (until - since > MaxRange)
            throw new ArgumentException($"digest range must be at most {MaxRangeDays} days (got {(until - since).TotalDays:0.#})", nameof(until));

        var events = await _events.ReadRangeAsync(since.ToUnixTimeMilliseconds(),
            until.ToUnixTimeMilliseconds(), DigestTypes);
        if (events.Count == 0)
            return new DailyDigestResult(since, until, Array.Empty<DailyDigestItem>());

        var plans = (await _fleet.ListPlansAsync())
            .GroupBy(p => p.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var items = new List<DailyDigestItem>();
        foreach (var evt in events)
        {
            ct.ThrowIfCancellationRequested();
            var p = evt.Payload;
            if (p.ValueKind != JsonValueKind.Object) continue;
            var planId = Str(p, "planId");
            var slug = Str(p, "slug");
            var fromStatus = Str(p, "fromStatus") ?? Str(p, "from");
            var toStatus = Str(p, "toStatus") ?? Str(p, "to");
            if (evt.Type == EventTypes.PlanReconciled && fromStatus is null && toStatus is null)
                continue; // priority-only reconciliation is not a status change
            if (planId is null && slug is null) continue;

            plans.TryGetValue(planId ?? "", out var plan);
            if (slug is null) slug = plan?.Slug ?? planId ?? "";
            fromStatus ??= plan?.Status;
            toStatus ??= plan?.Status;
            var housekeeping = evt.Type is EventTypes.PlanBulkStatusChanged or EventTypes.PlanSuperseded
                               || bool.TryParse(Str(p, "bulk"), out var bulk) && bulk
                               || evt.Type == EventTypes.PlanReconciled;
            var transition = new DailyDigestTransition(
                evt.Type,
                fromStatus,
                toStatus ?? fromStatus ?? "",
                evt.At,
                evt.Seq,
                Str(p, "actor") ?? Str(p, "actorType") ?? "",
                Str(p, "actorType"),
                Str(p, "actorHarness") ?? "unknown",
                Str(p, "note") ?? Str(p, "reason"),
                Str(p, "command"),
                housekeeping);
            items.Add(new DailyDigestItem(plan, planId ?? plan?.Id ?? "", slug, transition));
        }

        var ordered = items
            .OrderBy(i => i.Transition.At)
            .ThenBy(i => i.Slug, StringComparer.Ordinal)
            .ThenBy(i => i.Transition.Seq)
            .ToList();
        _log.Debug("daily digest since={Since:O} until={Until:O} events={Events} items={Items}",
            since, until, events.Count, ordered.Count);
        return new DailyDigestResult(since, until, ordered);
    }

    private static string? Str(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.ToString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }
}
