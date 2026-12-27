using System.Text;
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
    /// <summary>build.problem event rows (the main event log) are pruned to 48 h.</summary>
    public const int ProblemEventKeepHours = 48;
    /// <summary>...and to at most 50 rows per fingerprint, so a read-triggered storm self-cleans.</summary>
    public const int ProblemEventKeepPerFingerprint = 50;
    /// <summary>Unmatched starts older than the lease wait deadline (default 90 min) are orphans.</summary>
    public const int OpenStartMaxAgeSeconds = 5400;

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

        var eventId = Str(body, "eventId");
        if (!string.IsNullOrWhiteSpace(eventId))
        {
            foreach (var existing in await _store.ListEventsAsync(limit: 400))
            {
                if (string.Equals(BuildEventPayload.EventId(existing), eventId, StringComparison.Ordinal))
                {
                    _log.Information("BUILD: duplicate eventId={EventId} step={Step} phase={Phase} — ingest skipped",
                        eventId, step, phase);
                    return new { ok = true, step, phase, duplicate = true, eventId };
                }
            }
        }

        var payloadText = StampIncomplete(body);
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
            Payload = payloadText
        };
        await _store.InsertEventAsync(row);
        _log.Information("BUILD: {Phase} step={Step} session={Session} durationMs={Duration} skipped={Skipped} eventId={EventId} operationId={OperationId}",
            phase, step, row.Session, duration, skipped, eventId ?? "", Str(body, "operationId") ?? "");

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
        await EvaluateRepeatedStallsAsync(now);
        await PruneAsync(now);
        var incomplete = BuildEventPayload.Incomplete(row);
        await _events.AppendAsync("build.step", new
        {
            step,
            phase,
            durationMs = duration,
            skipped,
            session = row.Session,
            resource = row.Resource ?? "",
            sha = row.Sha,
            host = row.Host,
            eventId,
            operationId = Str(body, "operationId"),
            attempt = Str(body, "attempt"),
            owner = Str(body, "owner"),
            plan = Str(body, "plan"),
            stage = Str(body, "stage"),
            incomplete,
            startedAt = phase == "start" ? Iso(ts) : (string?)null,
            endedAt = phase is "end" or "fail" ? Iso(ts) : (string?)null
        });
        _log.Information("BUILD: appended build.step phase={Phase} step={Step} incomplete={Incomplete}",
            phase, step, incomplete);
        return new { ok = true, step, phase, eventId, incomplete };
    }

    public async Task<object> StatusAsync()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // Read-only by contract: slow-step evaluation runs on ingest paths only. Polling the
        // status must not append events, bump problem `seen` counters, or open new problems.
        var snap = await ReadSnapshotAsync();
        var leases = NormalizeLeases(snap);
        var stack = NormalizeStack(snap);
        var slots = NormalizeSlots(snap);
        var open = await ListLiveOpenStartsAsync(now, snap);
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
                elapsedMs = Math.Max(0, now - cur.Ts),
                operationId = BuildEventPayload.OperationId(cur),
                attempt = BuildEventPayload.Attempt(cur),
                owner = BuildEventPayload.Str(cur, "owner"),
                plan = BuildEventPayload.Str(cur, "plan"),
                stage = BuildEventPayload.Str(cur, "stage"),
                sha = cur.Sha,
                incomplete = BuildEventPayload.Incomplete(cur)
            };
        }
        var waiters = open.Where(e => e.Step == "lease-wait")
            .Select(e => new { session = e.Session, resource = e.Resource, startedAt = Iso(e.Ts) })
            .ToList();
        var recent = new List<object>();
        var listed = await _store.ListEventsAsync(limit: 80);
        foreach (var step in listed.Take(20))
        {
            var samples = await _store.SuccessfulDurationsAsync(step.Step, NormWindow);
            var op = BuildEventPayload.OperationId(step);
            string? startedAt = step.Phase == "start" ? Iso(step.Ts) : null;
            string? endedAt = step.Phase is "end" or "fail" ? Iso(step.Ts) : null;
            if (!string.IsNullOrWhiteSpace(op))
            {
                var pair = listed.FirstOrDefault(e =>
                    BuildEventPayload.OperationId(e) == op && e.Id != step.Id);
                if (pair is not null)
                {
                    if (pair.Phase == "start") startedAt = Iso(pair.Ts);
                    if (pair.Phase is "end" or "fail") endedAt = Iso(pair.Ts);
                }
            }
            recent.Add(new
            {
                step = step.Step,
                phase = step.Phase,
                durationMs = step.DurationMs,
                skipped = step.Skipped != 0,
                medianMs = samples.Count >= NormMinSamples ? Median(samples) : (double?)null,
                session = step.Session,
                resource = step.Resource ?? "",
                at = Iso(step.Ts),
                startedAt,
                endedAt,
                operationId = op,
                eventId = BuildEventPayload.EventId(step),
                incomplete = BuildEventPayload.Incomplete(step)
            });
            _log.Debug("BUILD: recentSteps step={Step} phase={Phase} session={Session} resource={Resource} incomplete={Incomplete}",
                step.Step, step.Phase, step.Session, step.Resource ?? "", BuildEventPayload.Incomplete(step));
        }
        var problems = (await _store.ListProblemsAsync(openOnly: true)).Select(ProblemJson).ToList();
        var collected = await _store.GetSnapshotAsync();
        var diagnosis = BuildDiagnosis(snap, collected?.CollectedAt, now);
        return new
        {
            leases,
            waiters,
            stack,
            slots,
            currentStep = current,
            recentSteps = recent,
            problems,
            collectedAt = collected is null ? null : Iso(collected.CollectedAt),
            diagnosis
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
            eventKeepPerStep = EventKeepPerStep,
            problemEventKeepHours = ProblemEventKeepHours,
            problemEventKeepPerFingerprint = ProblemEventKeepPerFingerprint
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

    /// <summary>
    /// Live open starts: FIFO-paired, then age-orphaned, then leftover
    /// <c>lease-acquire</c> closed when that session already holds the resource, and
    /// leftover <c>lease-release</c> closed when the snapshot shows that session no
    /// longer holds the resource (empty or held by another) — a killed script leaves
    /// neither kind of ghost for the 90-minute age-out.
    /// A <c>lease-wait</c> younger than <see cref="OpenStartMaxAgeSeconds"/> stays
    /// open even when the snapshot shows no holder — a live waiter never holds
    /// the resource it is waiting for.
    /// </summary>
    internal async Task<IReadOnlyList<BuildStepEventRow>> ListLiveOpenStartsAsync(long now, JsonElement? snap)
    {
        var paired = await _store.ListOpenStartsAsync();
        var holders = HolderPairs(snap);
        var live = new List<BuildStepEventRow>();
        var maxAgeMs = OpenStartMaxAgeSeconds * 1000L;
        foreach (var start in paired)
        {
            var age = Math.Max(0, now - start.Ts);
            if (age > maxAgeMs)
            {
                if (BuildStartPairing.LogCloseOnce(start, "orphan"))
                    _log.Information(
                        "BUILD: orphan start step={Step} session={Session} resource={Resource} ageMs={Age} boundMs={Bound}",
                        start.Step, start.Session, start.Resource ?? "", age, maxAgeMs);
                continue;
            }

            if (start.Step == "lease-acquire"
                && holders.Contains(HolderKey(start.Session, start.Resource)))
            {
                if (BuildStartPairing.LogCloseOnce(start, "holder"))
                    _log.Information(
                        "BUILD: holder-close leftover acquire session={Session} resource={Resource} pidAlive-not-required",
                        start.Session, start.Resource ?? "");
                continue;
            }

            // A release that started while the snapshot still names this session as holder
            // is still in flight; once the snapshot shows the resource empty or held by
            // someone else, the release is done (the close event was lost or never came).
            if (start.Step == "lease-release"
                && !holders.Contains(HolderKey(start.Session, start.Resource)))
            {
                if (BuildStartPairing.LogCloseOnce(start, "released"))
                    _log.Information(
                        "BUILD: snapshot-close leftover release session={Session} resource={Resource} reason=not-holder",
                        start.Session, start.Resource ?? "");
                continue;
            }

            // Live wait stays listed even when this session does not hold the resource.
            live.Add(start);
        }
        return live;
    }

    private async Task EvaluateOpenStepsAsync(long now)
    {
        var snap = await ReadSnapshotAsync();
        var open = await ListLiveOpenStartsAsync(now, snap);
        foreach (var start in open)
        {
            var elapsed = Math.Max(0, now - start.Ts);
            await MaybeSlowAsync(start.Step, elapsed, now, inProgress: true);
        }
        await ResolveStaleInProgressSlowAsync(open, now);
    }

    private async Task ResolveStaleInProgressSlowAsync(IReadOnlyList<BuildStepEventRow> open, long now)
    {
        var openByStep = open.GroupBy(s => s.Step, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var problem in await _store.ListProblemsAsync(openOnly: true))
        {
            if (!problem.Fingerprint.StartsWith("build/", StringComparison.Ordinal)
                || !problem.Fingerprint.EndsWith("/slow", StringComparison.Ordinal))
                continue;
            var detail = problem.Detail ?? "";
            if (!detail.Contains("inProgress=True", StringComparison.Ordinal))
            {
                // Finished slow stays until triage. Do not log keep on every status poll.
                continue;
            }

            var step = problem.Fingerprint["build/".Length..^"/slow".Length];
            var stillSlow = false;
            if (openByStep.TryGetValue(step, out var starts))
            {
                foreach (var start in starts)
                {
                    var elapsed = Math.Max(0, now - start.Ts);
                    var samples = await _store.SuccessfulDurationsAsync(step, NormWindow);
                    if (samples.Count < NormMinSamples) continue;
                    if (IsSlow(elapsed, Median(samples)))
                    {
                        stillSlow = true;
                        break;
                    }
                }
            }

            if (stillSlow)
            {
                _log.Information(
                    "BUILD: slow keep fingerprint={Fingerprint} reason=open-start-still-past-slow-rule",
                    problem.Fingerprint);
                continue;
            }

            await _store.ResolveFingerprintAsync(problem.Fingerprint, now);
            _log.Information(
                "BUILD: slow resolve fingerprint={Fingerprint} reason=no-open-start-past-slow-rule",
                problem.Fingerprint);
        }
    }

    private static HashSet<string> HolderPairs(JsonElement? snap)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (snap is not JsonElement s || s.ValueKind != JsonValueKind.Object
            || !s.TryGetProperty("leases", out var leases) || leases.ValueKind != JsonValueKind.Object)
            return set;
        foreach (var lease in leases.EnumerateObject())
        {
            JsonElement arr = lease.Value;
            if (lease.Value.ValueKind == JsonValueKind.Object && lease.Value.TryGetProperty("holders", out var h))
                arr = h;
            if (arr.ValueKind != JsonValueKind.Array) continue;
            foreach (var holder in arr.EnumerateArray())
            {
                var session = Str(holder, "session");
                set.Add(HolderKey(session, lease.Name));
            }
        }
        return set;
    }

    private static string HolderKey(string? session, string? resource) =>
        (session ?? "") + "\n" + (resource ?? "");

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
        // UpsertProblemAsync reports whether this evaluation opened/re-opened the problem or
        // changed its title; only then is a build.problem event appended. The row's
        // seen/detail/last_seen still update on every evaluation.
        var emitEvent = await _store.UpsertProblemAsync(fingerprint, title, detail, now);
        _log.Warning("BUILD: problem fingerprint={Fingerprint} detail={Detail} emitEvent={Emit}",
            fingerprint, detail, emitEvent);
        if (emitEvent)
            await _events.AppendAsync("build.problem", new { fingerprint, title, detail });
    }

    private async Task PruneAsync(long now)
    {
        var olderEvents = now - EventKeepDays * 24L * 3600L * 1000L;
        var olderProblems = now - ResolvedProblemKeepDays * 24L * 3600L * 1000L;
        await _store.PruneEventsAsync(olderEvents, EventKeepPerStep);
        await _store.PruneResolvedProblemsAsync(olderProblems);
        // build.problem rows live in the main event log (appended by OpenProblemAsync), so
        // EventKeepPerStep cannot bound them — prune them explicitly to 48 h and ≤50 per
        // fingerprint. A read-triggered storm therefore self-cleans at the next ingest prune
        // and cannot rebuild once the read path stops appending.
        var olderProblemEvents = now - ProblemEventKeepHours * 3600L * 1000L;
        var prunedProblemEvents = await _events.PruneBuildProblemsAsync(
            olderProblemEvents, ProblemEventKeepPerFingerprint);
        await _store.SetMetaAsync("lastPruneAt", now.ToString());
        _log.Information(
            "BUILD: prune complete lastPruneAt={At} problemEventsRemoved={Removed} problemEventKeepHours={Hours} problemEventKeepPerFingerprint={Keep}",
            now, prunedProblemEvents, ProblemEventKeepHours, ProblemEventKeepPerFingerprint);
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
            hold = holder.TryGetProperty("hold", out var hd) && hd.ValueKind == JsonValueKind.True,
            leftover = holder.TryGetProperty("leftover", out var lf) && lf.ValueKind == JsonValueKind.True,
            releaseOverdue = holder.TryGetProperty("releaseOverdue", out var od) && od.ValueKind == JsonValueKind.True
        };
    }

    private static string StampIncomplete(JsonElement body)
    {
        var incomplete = true;
        if (body.ValueKind == JsonValueKind.Object
            && body.TryGetProperty("schema", out var schema)
            && schema.ValueKind == JsonValueKind.String
            && schema.GetString() == "build-events/v2"
            && body.TryGetProperty("operationId", out var op)
            && op.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(op.GetString()))
            incomplete = false;
        if (body.ValueKind == JsonValueKind.Object
            && body.TryGetProperty("incomplete", out var flag)
            && flag.ValueKind == JsonValueKind.True)
            incomplete = true;

        using var doc = JsonDocument.Parse(body.GetRawText());
        var map = new Dictionary<string, JsonElement>();
        foreach (var p in doc.RootElement.EnumerateObject())
            map[p.Name] = p.Value.Clone();
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var kv in map)
            {
                if (kv.Key == "incomplete") continue;
                writer.WritePropertyName(kv.Key);
                kv.Value.WriteTo(writer);
            }
            writer.WriteBoolean("incomplete", incomplete);
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private async Task EvaluateRepeatedStallsAsync(long now)
    {
        var open = await ListLiveOpenStartsAsync(now, await ReadSnapshotAsync());
        foreach (var group in open.GroupBy(s => s.Step, StringComparer.Ordinal))
        {
            var stalled = 0;
            foreach (var start in group)
            {
                var elapsed = Math.Max(0, now - start.Ts);
                var samples = await _store.SuccessfulDurationsAsync(start.Step, NormWindow);
                if (samples.Count >= NormMinSamples && IsSlow(elapsed, Median(samples)))
                    stalled++;
            }
            if (stalled < 2) continue;
            await OpenProblemAsync($"build/{group.Key}/repeated-stall",
                $"{group.Key} stalled more than once",
                $"step {group.Key} has {stalled} open starts past the slow rule",
                now);
        }
    }

    private static object BuildDiagnosis(JsonElement? snap, long? collectedAt, long now)
    {
        var stale = collectedAt is null || now - collectedAt.Value > 90_000;
        object paused = new { state = "unknown", reason = "no-snapshot-field" };
        object quarantined = new { state = "unknown", reason = "no-snapshot-field" };
        object delivery = new { state = "unknown", reason = "no-snapshot-field" };
        object pending = new { state = "unknown", reason = "no-snapshot-field" };
        object demo = new { state = "unknown", ageSeconds = (int?)null, reason = "no-snapshot-field" };
        object heartbeat = new { progress = "unknown", eta = "unknown", x = (int?)null, y = (int?)null };
        var leftovers = new List<object>();

        if (snap is JsonElement s && s.ValueKind == JsonValueKind.Object)
        {
            if (s.TryGetProperty("heartbeat", out var hb) && hb.ValueKind == JsonValueKind.Object)
                heartbeat = JsonSerializer.Deserialize<object>(hb.GetRawText()) ?? heartbeat;
            if (s.TryGetProperty("diagnosis", out var d) && d.ValueKind == JsonValueKind.Object)
            {
                if (d.TryGetProperty("paused", out var p)) paused = JsonSerializer.Deserialize<object>(p.GetRawText()) ?? paused;
                if (d.TryGetProperty("quarantined", out var q)) quarantined = JsonSerializer.Deserialize<object>(q.GetRawText()) ?? quarantined;
                if (d.TryGetProperty("alreadyPushedDeploymentOutstanding", out var a))
                    delivery = JsonSerializer.Deserialize<object>(a.GetRawText()) ?? delivery;
                if (d.TryGetProperty("pendingDelivery", out var pd))
                    pending = JsonSerializer.Deserialize<object>(pd.GetRawText()) ?? pending;
                if (d.TryGetProperty("retainedDemo", out var rd))
                    demo = JsonSerializer.Deserialize<object>(rd.GetRawText()) ?? demo;
                if (d.TryGetProperty("leftoverTestdb", out var lt) && lt.ValueKind == JsonValueKind.Array)
                {
                    foreach (var row in lt.EnumerateArray())
                        leftovers.Add(JsonSerializer.Deserialize<object>(row.GetRawText())!);
                }
            }
        }

        if (leftovers.Count == 0 && snap is JsonElement snapEl)
        {
            var leases = NormalizeLeases(snapEl);
            foreach (var id in new[] { "testdb-budget", "testdb-shared" })
            {
                if (!leases.TryGetValue(id, out var leaseObj)) continue;
                var json = JsonSerializer.SerializeToElement(leaseObj);
                if (!json.TryGetProperty("holders", out var holders)) continue;
                foreach (var h in holders.EnumerateArray())
                {
                    var leftover = h.TryGetProperty("leftover", out var lf) && lf.ValueKind == JsonValueKind.True;
                    var stalePid = h.TryGetProperty("stale", out var st) && st.ValueKind == JsonValueKind.True;
                    if (!leftover && !stalePid) continue;
                    leftovers.Add(new
                    {
                        resource = id,
                        session = Str(h, "session"),
                        pidAlive = h.TryGetProperty("pidAlive", out var pa) && pa.ValueKind == JsonValueKind.True,
                        releaseOverdue = h.TryGetProperty("releaseOverdue", out var od) && od.ValueKind == JsonValueKind.True,
                        reason = leftover ? "collector-leftover" : "pid-dead"
                    });
                }
            }
        }

        return new
        {
            stale,
            unknown = stale || collectedAt is null,
            paused,
            quarantined,
            alreadyPushedDeploymentOutstanding = delivery,
            pendingDelivery = pending,
            leftoverTestdb = leftovers,
            retainedDemo = demo,
            heartbeat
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
