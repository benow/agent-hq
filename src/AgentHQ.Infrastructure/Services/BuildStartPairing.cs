using System.Collections.Concurrent;
using AgentHQ.Infrastructure.Stores;

namespace AgentHQ.Infrastructure.Services;

/// <summary>
/// Pairing of build-step starts to later end/fail rows. When both sides carry
/// <c>operationId</c>, that id is the match key and a terminal close stays
/// terminal even if an older start is ingested later. Legacy rows without an
/// operation id keep FIFO on step+session+resource. Stores share this walk so
/// Postgres and SQLite cannot drift onto a <c>NOT EXISTS</c> "any later close"
/// predicate.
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
        var closes = events
            .Where(e => e.Phase is "end" or "fail")
            .OrderBy(e => e.Ts).ThenBy(e => e.Id)
            .ToList();

        var terminalOps = new HashSet<string>(StringComparer.Ordinal);
        foreach (var close in closes)
        {
            var op = BuildEventPayload.OperationId(close);
            if (!string.IsNullOrWhiteSpace(op))
                terminalOps.Add(op!);
        }

        var closesByOp = closes
            .Select(c => (Close: c, Op: BuildEventPayload.OperationId(c)))
            .Where(x => !string.IsNullOrWhiteSpace(x.Op))
            .GroupBy(x => x.Op!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Close).ToList(), StringComparer.Ordinal);
        var nextOpClose = new Dictionary<string, int>(StringComparer.Ordinal);

        var legacyCloses = closes
            .Where(c => string.IsNullOrWhiteSpace(BuildEventPayload.OperationId(c)))
            .GroupBy(e => PairKey(e.Step, e.Session, e.Resource))
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var nextLegacy = new Dictionary<string, int>(StringComparer.Ordinal);
        var open = new List<BuildStepEventRow>();

        foreach (var start in starts)
        {
            var op = BuildEventPayload.OperationId(start);
            if (!string.IsNullOrWhiteSpace(op))
            {
                if (terminalOps.Contains(op!))
                {
                    LogCloseOnce(start, "operation-terminal");
                    continue;
                }

                if (!closesByOp.TryGetValue(op!, out var opCloses))
                {
                    open.Add(start);
                    continue;
                }

                var i = nextOpClose.GetValueOrDefault(op!);
                if (i < opCloses.Count)
                {
                    nextOpClose[op!] = i + 1;
                    LogCloseOnce(start, opCloses[i].Phase);
                }
                else
                {
                    nextOpClose[op!] = i;
                    open.Add(start);
                }
                continue;
            }

            var key = PairKey(start.Step, start.Session, start.Resource);
            if (!legacyCloses.TryGetValue(key, out var fifo))
            {
                open.Add(start);
                continue;
            }

            var j = nextLegacy.GetValueOrDefault(key);
            while (j < fifo.Count && !CloseIsLater(fifo[j], start))
                j++;
            if (j < fifo.Count)
            {
                var close = fifo[j];
                nextLegacy[key] = j + 1;
                LogCloseOnce(start, close.Phase);
            }
            else
            {
                nextLegacy[key] = j;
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
