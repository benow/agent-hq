using System.Text.Json;
using AgentHQ.Infrastructure.Events;
using AgentHQ.Infrastructure.Stores;

namespace AgentHQ.Infrastructure.Services;

/// <summary>
/// Build-system picture for Agent HQ. Slow-step rule (defaults): median of the last 8
/// successful durations of that step id; skipped and failed samples do not enter the norm.
/// Fewer than 3 successful samples: record the duration, do not file a slow-step problem.
/// Slow when durationMs &gt; max(1.5 × median, median + 60000). HQ, not the collector, owns
/// the in-progress comparison. A failed step is a failure problem, not a slow-step problem.
/// </summary>
public sealed class BuildService
{
    public static readonly string[] ResourceIds =
        ["testdb-budget", "testdb-shared", "tv", "live-nas", "openclaw", "uat-it", "uat-it-2", "uat-image-build"];

    public static readonly (string Name, int Slot, int HealthPort)[] SlotIds =
        [("nastv-it", 1, 18080), ("nastv-it-2", 2, 18180)];

    public const int NormWindow = 8;
    public const int NormMinSamples = 3;
    public const int EventKeepDays = 14;
    public const int EventKeepPerStep = 500;
    public const int ResolvedProblemKeepDays = 30;

    private readonly IBuildStore _store;
    private readonly IEventStore _events;
    private readonly Serilog.ILogger _log;

    public BuildService(IBuildStore store, IEventStore events, Serilog.ILogger? logger = null)
    {
        _store = store;
        _events = events;
        _log = (logger ?? Serilog.Log.ForContext<BuildService>()).ForContext("Subsystem", "build");
    }

    public async Task<object> IngestSnapshotAsync(JsonElement body)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var payload = body.GetRawText();
        await _store.UpsertSnapshotAsync(payload, now);
        _log.Information("BUILD: snapshot ingested bytes={Bytes}", payload.Length);
        await EvaluateLivePictureAsync(body, now);
        await PruneAsync(now);
        await _events.AppendAsync("build.snapshot", new { collectedAt = now });
        return await StatusAsync();
    }

    public async Task<object> IngestEventAsync(JsonElement body)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var step = Str(body, "step");
        var phase = Str(body, "phase");
        if (string.IsNullOrWhiteSpace(step) || phase is not ("start" or "end" or "fail"))
            throw new ArgumentException("step and phase (start|end|fail) are required");

        var ts = Ts(body, now);
        var skipped = body.TryGetProperty("skipped", out var sk) && sk.ValueKind == JsonValueKind.True;
        long? duration = null;
        if (body.TryGetProperty("durationMs", out var d) && d.TryGetInt64(out var dv)) duration = dv;

        var row = new BuildStepEventRow
        {
            Step = step!,
            Phase = phase!,
            Session = Str(body, "session"),
            Sha = Str(body, "sha"),
            Host = Str(body, "host"),
            Resource = Str(body, "resource"),
            Ts = ts,
            DurationMs = duration,
            Skipped = skipped ? 1 : 0,
            Payload = body.GetRawText()
        };
        await _store.InsertEventAsync(row);
        _log.Information("BUILD: {Phase} step={Step} session={Session} durationMs={Duration} skipped={Skipped}",
            phase, step, row.Session, duration, skipped);

        if (phase == "fail")
        {
            await OpenProblemAsync($"build/{step}/failed", $"{step} failed",
                $"step {step} failed durationMs={duration} session={row.Session}", now);
        }
        else if (phase == "end" && !skipped && duration is long dur)
        {
            await MaybeSlowAsync(step!, dur, now, inProgress: false);
        }

        if (phase == "start" && step == "compose-down")
        {
            var snap = await ReadSnapshotAsync();
            if (snap is JsonElement s && StackHealthy(s))
            {
                await OpenProblemAsync("build/compose-down/reuse-skipped",
                    "compose-down ran against a healthy nastv-it stack",
                    "compose-down started while the last snapshot had nastv-it healthy; reuse is the standing preference",
                    now);
            }
        }

        await EvaluateOpenStepsAsync(now);
        await PruneAsync(now);
        if (phase is "end" or "fail")
            await _events.AppendAsync("build.step", new { step, phase, durationMs = duration, skipped, session = row.Session });
        return new { ok = true, step, phase };
    }

    public async Task<object> StatusAsync()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await EvaluateOpenStepsAsync(now);
        var snap = await ReadSnapshotAsync();
        var leases = NormalizeLeases(snap);
        var stack = NormalizeStack(snap);
        var slots = NormalizeSlots(snap);
        var open = await _store.ListOpenStartsAsync();
        object current = "idle";
        if (open.Count > 0)
        {
            var cur = open[0];
            current = new
            {
                step = cur.Step,
                session = cur.Session,
                resource = cur.Resource,
                startedAt = Iso(cur.Ts),
                elapsedMs = Math.Max(0, now - cur.Ts)
            };
        }
        var waiters = open.Where(e => e.Step == "lease-wait")
            .Select(e => new { session = e.Session, resource = e.Resource, startedAt = Iso(e.Ts) })
            .ToList();
        var recent = new List<object>();
        foreach (var step in (await _store.ListEventsAsync(limit: 40))
                     .Where(e => e.Phase is "end" or "fail")
                     .Take(20))
        {
            var samples = await _store.SuccessfulDurationsAsync(step.Step, NormWindow);
            recent.Add(new
            {
                step = step.Step,
                phase = step.Phase,
                durationMs = step.DurationMs,
                skipped = step.Skipped != 0,
                medianMs = samples.Count >= NormMinSamples ? Median(samples) : (double?)null,
                session = step.Session,
                at = Iso(step.Ts)
            });
        }
        var problems = (await _store.ListProblemsAsync(openOnly: true)).Select(ProblemJson).ToList();
        var collected = await _store.GetSnapshotAsync();
        return new
        {
            leases,
            waiters,
            stack,
            slots,
            currentStep = current,
            recentSteps = recent,
            problems,
            collectedAt = collected is null ? null : Iso(collected.CollectedAt)
        };
    }

    public async Task<IReadOnlyList<object>> ListProblemsAsync()
    {
        var rows = await _store.ListProblemsAsync(openOnly: true);
        return rows.Select(ProblemJson).ToList();
    }

    public async Task<object> RetentionAsync()
    {
        var (events, problems, open) = await _store.CountsAsync();
        var last = await _store.GetMetaAsync("lastPruneAt");
        long? lastMs = long.TryParse(last, out var v) ? v : null;
        return new
        {
            lastPruneAt = lastMs is null ? null : Iso(lastMs.Value),
            eventRows = events,
            problemRows = problems,
            openProblems = open,
            eventKeepDays = EventKeepDays,
            eventKeepPerStep = EventKeepPerStep
        };
    }

    /// <summary>Slow when durationMs &gt; max(1.5 × median, median + 60000).</summary>
    public static bool IsSlow(long durationMs, double median) =>
        durationMs > Math.Max(1.5 * median, median + 60_000);

    public static double Median(IReadOnlyList<long> samples)
    {
        var ordered = samples.OrderBy(x => x).ToList();
        var n = ordered.Count;
        if (n == 0) return 0;
        if (n % 2 == 1) return ordered[n / 2];
        return (ordered[n / 2 - 1] + ordered[n / 2]) / 2.0;
    }

    private async Task MaybeSlowAsync(string step, long durationMs, long now, bool inProgress)
    {
        var samples = await _store.SuccessfulDurationsAsync(step, NormWindow);
        // The just-inserted end is already in the store; exclude it from the norm by taking
        // samples after the insert and dropping the newest matching duration once.
        if (!inProgress && samples.Count > 0 && samples[0] == durationMs)
            samples = samples.Skip(1).ToList();
        else if (inProgress)
            samples = samples.ToList();
        if (samples.Count < NormMinSamples)
        {
            _log.Information("BUILD: norm skipped step={Step} samples={Count} durationMs={Duration} reason=fewer-than-3",
                step, samples.Count, durationMs);
            return;
        }
        var median = Median(samples);
        if (!IsSlow(durationMs, median))
        {
            _log.Information("BUILD: within norm step={Step} durationMs={Duration} medianMs={Median}",
                step, durationMs, median);
            return;
        }
        await OpenProblemAsync($"build/{step}/slow", $"{step} slower than recent norm",
            $"durationMs={durationMs} medianMs={median} samples={samples.Count} inProgress={inProgress}",
            now);
    }

    private async Task EvaluateOpenStepsAsync(long now)
    {
        foreach (var start in await _store.ListOpenStartsAsync())
        {
            var elapsed = Math.Max(0, now - start.Ts);
            await MaybeSlowAsync(start.Step, elapsed, now, inProgress: true);
        }
    }

    private async Task EvaluateLivePictureAsync(JsonElement snap, long now)
    {
        var live = new HashSet<string>(StringComparer.Ordinal);
        var leases = NormalizeLeases(snap);
        foreach (var id in ResourceIds)
        {
            if (!leases.TryGetValue(id, out var leaseObj)) continue;
            var json = JsonSerializer.SerializeToElement(leaseObj);
            if (!json.TryGetProperty("holders", out var holders)) continue;
            foreach (var h in holders.EnumerateArray())
            {
                var alive = h.TryGetProperty("pidAlive", out var pa) && pa.ValueKind == JsonValueKind.True;
                var pid = h.TryGetProperty("pid", out var p) && p.TryGetInt32(out var pv) ? pv : 0;
                if (!alive && pid != 0)
                {
                    var fp = $"build/{id}/stale-holder";
                    live.Add(fp);
                    var session = h.TryGetProperty("session", out var s) ? s.GetString() : "";
                    await OpenProblemAsync(fp, $"{id} holder PID is dead",
                        $"resource={id} session={session} pid={pid} pidAlive=false", now);
                }
            }
        }
        foreach (var slot in NormalizeSlots(snap))
        {
            var json = JsonSerializer.SerializeToElement(slot);
            var name = json.TryGetProperty("name", out var n) ? n.GetString() ?? "nastv-it" : "nastv-it";
            var up = json.TryGetProperty("up", out var u) && u.ValueKind == JsonValueKind.True;
            if (!up)
            {
                var fp = $"build/{name}/stack-down";
                live.Add(fp);
                await OpenProblemAsync(fp, $"{name} is down",
                    $"collector snapshot reports {name} down", now);
            }
        }

        // Keep slow/failed/reuse-skipped rows; only live-picture fingerprints auto-resolve.
        var open = await _store.ListProblemsAsync(openOnly: true);
        var keep = open.Select(p => p.Fingerprint)
            .Where(fp => live.Contains(fp)
                         || !(fp.EndsWith("/stale-holder", StringComparison.Ordinal)
                              || fp.EndsWith("/stack-down", StringComparison.Ordinal)))
            .ToHashSet(StringComparer.Ordinal);
        await _store.ResolveMissingAsync(keep, now);
    }

    private async Task OpenProblemAsync(string fingerprint, string title, string detail, long now)
    {
        await _store.UpsertProblemAsync(fingerprint, title, detail, now);
        _log.Warning("BUILD: problem fingerprint={Fingerprint} detail={Detail}", fingerprint, detail);
        await _events.AppendAsync("build.problem", new { fingerprint, title, detail });
    }

    private async Task PruneAsync(long now)
    {
        var olderEvents = now - EventKeepDays * 24L * 3600L * 1000L;
        var olderProblems = now - ResolvedProblemKeepDays * 24L * 3600L * 1000L;
        await _store.PruneEventsAsync(olderEvents, EventKeepPerStep);
        await _store.PruneResolvedProblemsAsync(olderProblems);
        await _store.SetMetaAsync("lastPruneAt", now.ToString());
        _log.Information("BUILD: prune complete lastPruneAt={At}", now);
    }

    private async Task<JsonElement?> ReadSnapshotAsync()
    {
        var row = await _store.GetSnapshotAsync();
        if (row is null) return null;
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(row.Payload) ? "{}" : row.Payload);
        return doc.RootElement.Clone();
    }

    private static Dictionary<string, object> NormalizeLeases(JsonElement? snap)
    {
        var leases = new Dictionary<string, object>();
        JsonElement leaseRoot = default;
        var has = snap is JsonElement s && s.ValueKind == JsonValueKind.Object
                  && s.TryGetProperty("leases", out leaseRoot);
        foreach (var id in ResourceIds)
        {
            var holders = new List<object>();
            if (has && leaseRoot.ValueKind == JsonValueKind.Object && leaseRoot.TryGetProperty(id, out var node))
            {
                JsonElement arr = node;
                if (node.ValueKind == JsonValueKind.Object && node.TryGetProperty("holders", out var h))
                    arr = h;
                if (arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var holder in arr.EnumerateArray())
                        holders.Add(NormalizeHolder(holder));
                }
            }
            leases[id] = new { resource = id, empty = holders.Count == 0, holders };
        }
        return leases;
    }

    private static object NormalizeHolder(JsonElement holder)
    {
        var pidAlive = holder.TryGetProperty("pidAlive", out var pa) && pa.ValueKind == JsonValueKind.True;
        var pid = holder.TryGetProperty("pid", out var p) && p.TryGetInt32(out var pv) ? pv : (int?)null;
        return new
        {
            session = Str(holder, "session"),
            host = Str(holder, "host"),
            pid,
            pidAlive,
            stale = pid is not null && !pidAlive,
            acquiredAt = TimeField(holder, "acquiredAt"),
            updatedAt = TimeField(holder, "updatedAt"),
            expiresAt = TimeField(holder, "expiresAt"),
            units = holder.TryGetProperty("units", out var u) && u.TryGetInt32(out var uv) ? uv : 1,
            hold = holder.TryGetProperty("hold", out var hd) && hd.ValueKind == JsonValueKind.True
        };
    }

    private static object NormalizeStack(JsonElement? snap)
    {
        if (snap is not JsonElement s || s.ValueKind != JsonValueKind.Object || !s.TryGetProperty("stack", out var stack)
            || stack.ValueKind != JsonValueKind.Object)
        {
            return new { name = "nastv-it", up = false, healthy = false, buildSha = (string?)null };
        }
        var up = stack.TryGetProperty("up", out var u) && u.ValueKind == JsonValueKind.True;
        var healthy = stack.TryGetProperty("healthy", out var h) && h.ValueKind == JsonValueKind.True || up;
        return new
        {
            name = Str(stack, "name") ?? "nastv-it",
            up,
            healthy,
            buildSha = Str(stack, "buildSha"),
            images = stack.TryGetProperty("images", out var img) ? img : (JsonElement?)null
        };
    }

    private static List<object> NormalizeSlots(JsonElement? snap)
    {
        var byName = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (snap is JsonElement s && s.ValueKind == JsonValueKind.Object
            && s.TryGetProperty("slots", out var slotsEl) && slotsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in slotsEl.EnumerateArray())
            {
                var name = Str(row, "name");
                if (!string.IsNullOrWhiteSpace(name))
                    byName[name!] = row;
            }
        }
        var stack = NormalizeStack(snap);
        var stackJson = JsonSerializer.SerializeToElement(stack);
        var outSlots = new List<object>();
        foreach (var spec in SlotIds)
        {
            if (byName.TryGetValue(spec.Name, out var row))
            {
                var up = row.TryGetProperty("up", out var u) && u.ValueKind == JsonValueKind.True;
                var healthy = row.TryGetProperty("healthy", out var h) && h.ValueKind == JsonValueKind.True || up;
                outSlots.Add(new
                {
                    name = spec.Name,
                    slot = spec.Slot,
                    healthPort = spec.HealthPort,
                    up,
                    healthy,
                    buildSha = Str(row, "buildSha")
                });
                continue;
            }
            if (spec.Slot == 1)
            {
                var up = stackJson.TryGetProperty("up", out var u) && u.ValueKind == JsonValueKind.True;
                var healthy = stackJson.TryGetProperty("healthy", out var h) && h.ValueKind == JsonValueKind.True || up;
                outSlots.Add(new
                {
                    name = spec.Name,
                    slot = spec.Slot,
                    healthPort = spec.HealthPort,
                    up,
                    healthy,
                    buildSha = stackJson.TryGetProperty("buildSha", out var sha) && sha.ValueKind == JsonValueKind.String
                        ? sha.GetString() : null
                });
                continue;
            }
            outSlots.Add(new
            {
                name = spec.Name,
                slot = spec.Slot,
                healthPort = spec.HealthPort,
                up = false,
                healthy = false,
                buildSha = (string?)null
            });
        }
        return outSlots;
    }

    private static bool StackUp(JsonElement snap) =>
        snap.ValueKind == JsonValueKind.Object
        && snap.TryGetProperty("stack", out var st)
        && st.ValueKind == JsonValueKind.Object
        && st.TryGetProperty("up", out var u)
        && u.ValueKind == JsonValueKind.True;

    private static bool StackHealthy(JsonElement snap) =>
        snap.ValueKind == JsonValueKind.Object
        && snap.TryGetProperty("stack", out var st)
        && st.ValueKind == JsonValueKind.Object
        && ((st.TryGetProperty("healthy", out var h) && h.ValueKind == JsonValueKind.True)
            || (st.TryGetProperty("up", out var u) && u.ValueKind == JsonValueKind.True));

    private static object ProblemJson(BuildProblemRow p) => new
    {
        fingerprint = p.Fingerprint,
        title = p.Title,
        detail = p.Detail,
        seen = p.Seen,
        firstSeen = Iso(p.FirstSeen),
        lastSeen = Iso(p.LastSeen)
    };

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static long Ts(JsonElement body, long fallback)
    {
        if (body.TryGetProperty("ts", out var ts))
        {
            if (ts.ValueKind == JsonValueKind.Number && ts.TryGetInt64(out var n))
                return n > 10_000_000_000 ? n : n * 1000;
            if (ts.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(ts.GetString(), out var dto))
                return dto.ToUnixTimeMilliseconds();
        }
        return fallback;
    }

    private static string? TimeField(JsonElement holder, string name)
    {
        if (!holder.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.String) return v.GetString();
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n))
        {
            var ms = n > 10_000_000_000 ? (long)n : (long)(n * 1000);
            return Iso(ms);
        }
        return null;
    }

    private static string Iso(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("O");
}
