using System.Collections.Concurrent;
using AgentHQ.Infrastructure.Stores;

namespace AgentHQ.Infrastructure.Services;

/// <summary>
/// FIFO pairing of build-step starts to later end/fail rows. A match is the same
/// step, session, and resource (empty pairs with empty). One close retires the
/// oldest unmatched start of that key. Stores share this walk so Postgres and
/// SQLite cannot drift onto a <c>NOT EXISTS</c> "any later close" predicate.
/// </summary>
public static class BuildStartPairing
{
    private static readonly ConcurrentDictionary<long, byte> LoggedCloses = new();

    public static string PairKey(string step, string? session, string? resource) =>
        step + "\n" + (session ?? "") + "\n" + (resource ?? "");

    public static bool CloseIsLater(BuildStepEventRow close, BuildStepEventRow start) =>
        close.Ts >= start.Ts && close.Id > start.Id;

    /// <summary>
    /// Walk starts oldest-first and consume one later close per start.
    /// Returns unmatched starts newest-first so <c>currentStep</c> stays the newest open start.
    /// </summary>
    public static IReadOnlyList<BuildStepEventRow> OpenStarts(IReadOnlyList<BuildStepEventRow> events)
    {
        var starts = events
            .Where(e => e.Phase == "start")
            .OrderBy(e => e.Ts).ThenBy(e => e.Id)
            .ToList();
        var closesByKey = events
            .Where(e => e.Phase is "end" or "fail")
            .OrderBy(e => e.Ts).ThenBy(e => e.Id)
            .GroupBy(e => PairKey(e.Step, e.Session, e.Resource))
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var nextClose = new Dictionary<string, int>(StringComparer.Ordinal);
        var open = new List<BuildStepEventRow>();

        foreach (var start in starts)
        {
            var key = PairKey(start.Step, start.Session, start.Resource);
            if (!closesByKey.TryGetValue(key, out var closes))
            {
                open.Add(start);
                continue;
            }

            var i = nextClose.GetValueOrDefault(key);
            while (i < closes.Count && !CloseIsLater(closes[i], start))
                i++;
            if (i < closes.Count)
            {
                var close = closes[i];
                nextClose[key] = i + 1;
                LogCloseOnce(start, close.Phase);
            }
            else
            {
                nextClose[key] = i;
                open.Add(start);
            }
        }

        open.Sort((a, b) =>
        {
            var ts = b.Ts.CompareTo(a.Ts);
            return ts != 0 ? ts : b.Id.CompareTo(a.Id);
        });
        return open;
    }

    public static bool LogCloseOnce(BuildStepEventRow start, string by)
    {
        if (!LoggedCloses.TryAdd(start.Id, 0)) return false;
        Serilog.Log.ForContext("Subsystem", "build").Information(
            "BUILD: close start step={Step} session={Session} resource={Resource} by={By}",
            start.Step, start.Session, start.Resource ?? "", by);
        return true;
    }
}
