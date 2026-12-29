using System.Text.Json;
using AgentHQ.Core.Events;
using AgentHQ.Infrastructure.Events;

namespace AgentHQ.Infrastructure.Services;

public sealed record DailyDigestTransition(
    string Type, string? FromStatus, string? ToStatus, DateTimeOffset At, long Seq,
    string Actor, string? ActorType, string ActorHarness, string? Note, string? Command,
    bool Housekeeping, bool Backfill = false);

public sealed record DailyDigestWriteup(
    string Id, string Title, string? HowToView, string? VideoUrl, string? SummaryUrl,
    long? PublishedAt, string? PublishedDate);

public sealed record DailyDigestItem(PlanView? Plan, string PlanId, string Slug,
    DailyDigestTransition Transition, IReadOnlyList<DailyDigestWriteup> Writeups);

/// <summary>One evidence gap in the digest's flattened query list (report-evidence): the
/// plan it belongs to plus the gap itself.</summary>
public sealed record DailyDigestEvidenceGap(string PlanId, string Slug, PlanEvidenceGapView Gap);

public sealed record DailyDigestResult(DateTimeOffset Since, DateTimeOffset Until,
    IReadOnlyList<DailyDigestItem> Items,
    IReadOnlyList<DailyDigestEvidenceGap> EvidenceGaps);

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
    private readonly FeatureWriteupService _writeups;
    private readonly Serilog.ILogger _log;

    public DailyDigestService(IEventStore events, FleetService fleet, FeatureWriteupService writeups,
        Serilog.ILogger? logger = null)
    {
        _events = events;
        _fleet = fleet;
        _writeups = writeups;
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
            return new DailyDigestResult(since, until, Array.Empty<DailyDigestItem>(),
                Array.Empty<DailyDigestEvidenceGap>());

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
                housekeeping,
                bool.TryParse(Str(p, "backfill"), out var backfill) && backfill);
            items.Add(new DailyDigestItem(plan, planId ?? plan?.Id ?? "", slug, transition,
                Array.Empty<DailyDigestWriteup>()));
        }

        // Evidence lookup is cached per unique plan id: digest items repeat a plan when it had
        // several transitions in the window, and the report should not pay an N+1 read per event.
        var writeupsByPlan = new Dictionary<string, IReadOnlyList<DailyDigestWriteup>>(StringComparer.Ordinal);
        foreach (var id in items.Select(i => i.PlanId)
                     .Where(id => !string.IsNullOrWhiteSpace(id))
                     .Distinct(StringComparer.Ordinal))
        {
            var linked = await _writeups.ListByPlanAsync(id);
            writeupsByPlan[id] = linked.Select(ToDigestWriteup).ToList();
        }

        var ordered = items
            .Select(i => i with
            {
                Writeups = writeupsByPlan.TryGetValue(i.PlanId, out var linked)
                    ? linked
                    : Array.Empty<DailyDigestWriteup>()
            })
            .OrderBy(i => i.Transition.At)
            .ThenBy(i => i.Slug, StringComparer.Ordinal)
            .ThenBy(i => i.Transition.Seq)
            .ToList();
        // Flattened evidence-gap query list: every gap on a plan that changed status in the
        // window, deduplicated by plan+kind (a plan with several transitions repeats items but
        // its gaps are one query answer). Deterministic order: slug, then kind.
        var evidenceGaps = ordered
            .Where(i => i.Plan?.EvidenceGaps is { Count: > 0 })
            .SelectMany(i => i.Plan!.EvidenceGaps!
                .Select(g => new DailyDigestEvidenceGap(i.PlanId, i.Slug, g)))
            .GroupBy(g => g.PlanId + "\u0000" + g.Gap.Kind, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderBy(g => g.Slug, StringComparer.Ordinal)
            .ThenBy(g => g.Gap.Kind, StringComparer.Ordinal)
            .ToList();
        _log.Debug("daily digest since={Since:O} until={Until:O} events={Events} items={Items} plansWithWriteups={PlansWithWriteups} evidenceGaps={Gaps}",
            since, until, events.Count, ordered.Count,
            writeupsByPlan.Count(kv => kv.Value.Count > 0), evidenceGaps.Count);
        return new DailyDigestResult(since, until, ordered, evidenceGaps);
    }

    private DailyDigestWriteup ToDigestWriteup(FeatureWriteupView view) => new(
        view.Id,
        view.Title,
        view.HowToView,
        // Only a published write-up has a viewable summary page/video; unpublished
        // step-by-step evidence carries its text and how-to-view with no dead links.
        view.PublishedAt is not null && view.VideoUrl is not null ? _writeups.AbsoluteMediaUrl(view.Id) : null,
        view.PublishedAt is not null ? _writeups.SummaryItemUrl(view.Id) : null,
        view.PublishedAt,
        view.PublishedDate);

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
