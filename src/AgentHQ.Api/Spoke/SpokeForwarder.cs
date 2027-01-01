using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using AgentHQ.Client;
using AgentHQ.Core.Events;
using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure.Events;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;

namespace AgentHQ.Api.Spoke;

/// <summary>
/// The spoke's up-link (distributed part 4): registration, heartbeat, and the event drain
/// that replicates local outcomes to the hub.
///
/// The outbox is the local events table itself — no second table. The rows are append-only,
/// seq-ordered, and committed transactionally with the change each describes, so a drain
/// cursor over them has the crash-window guarantee the plan's outbox row wanted, without the
/// duplicate store or the enqueue hook. The drain cursor is gap-free by construction: the
/// hub's nextExpected only advances over applied deltas, so no row may ever be skipped —
/// hub-machinery event types (release.available, commands.*) are prevented at their append
/// sites in spoke mode, not filtered here.
///
/// Stage 1 carried the drain; the snapshot rebuild (hub wiped) is here; the SSE-first
/// down-link with command execution lands with this effort's next stages.
/// </summary>
public sealed class SpokeForwarder
{
    /// <summary>Local cursor key in the worker state kv (per SQLite file, which is exactly
    /// the spoke's working copy).</summary>
    private const string CursorKey = "spoke.drain.cursor";

    /// <summary>Quiet period after the last plan/session event before the projection
    /// re-snapshot fires. The hub's worker_plans refresh ONLY via snapshots, so this quiet
    /// period bounds how far the hub board can lag a status change — the registration-gap
    /// cluster's acceptance bar is ~10 s, so it must stay well under the 300 s heartbeat.</summary>
    internal static readonly TimeSpan ProjectionRefreshQuiet = TimeSpan.FromSeconds(5);

    private readonly IEventStore _events;
    private readonly IWorkerStore _workers;
    private readonly IRepositoryStore _repos;
    private readonly SpokeOptions _options;
    private readonly Serilog.ILogger _log;
    private readonly TimeSpan _heartbeatInterval;
    private readonly Channel<long> _trigger = Channel.CreateUnbounded<long>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly DateTimeOffset _bootAt = DateTimeOffset.UtcNow;

    private AgentHqClient? _client;
    private string? _workerId;
    private long _cursor;
    private readonly SpokeSnapshotBuilder? _snapshots;
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<HttpClient> _newHttpClient;
    private readonly PlanService? _plans;
    private readonly PlanProjectionService? _projection;
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private string? _token;
    private int _commandsPending;
    private bool _mustRegister;
    private bool _snapshotOnStart = true;
    private DateTimeOffset _projectionsDirtyAt;
    private DateTimeOffset _lastSnapshotAt;
    private bool wipedHolds() => _hubLastAccepted == 0 && _cursor > 0;
    private Task? _loop;
    private Task? _sseLoop;

    public SpokeForwarder(IEventStore events, IWorkerStore workers, IRepositoryStore repos,
        SpokeOptions options, Serilog.ILogger logger, TimeSpan? heartbeatInterval = null,
        SpokeSnapshotBuilder? snapshotBuilder = null, Func<HttpClient>? httpClientFactory = null,
        PlanService? plans = null, PlanProjectionService? projection = null)
    {
        _events = events;
        _workers = workers;
        _repos = repos;
        _options = options;
        _log = logger.ForContext("Subsystem", "provider").ForContext<SpokeForwarder>();
        _heartbeatInterval = heartbeatInterval ?? AgentHqContract.HeartbeatInterval;
        _snapshots = snapshotBuilder;
        _plans = plans;
        _projection = projection;
        // Injectable so tests can serve the hub URL from a fake handler; production builds
        // the real client against the configured hub URL.
        _newHttpClient = httpClientFactory ?? (() => new HttpClient { BaseAddress = new Uri(_options.HubUrl) });
    }

    /// <summary>Reactive drain signal: the local event store calls this after each commit.
    /// Cheap by design — it only wakes the loop, which batches. Projection-affecting events
    /// (plans, sessions) also mark the projections dirty: the hub's worker_plans only
    /// refresh via snapshots, so a status change here must eventually re-snapshot.</summary>
    public Task OnLocalEventAsync(AgentHqEvent evt)
    {
        if (evt.Type.StartsWith("plan.", StringComparison.Ordinal)
            || evt.Type.StartsWith("session.", StringComparison.Ordinal))
            _projectionsDirtyAt = DateTimeOffset.UtcNow;
        _trigger.Writer.TryWrite(evt.Seq);
        return Task.CompletedTask;
    }

    /// <summary>Explicit projection-change hook (§D.2/§E.2): Program wires
    /// <c>PlanProjectionService.ProjectionChanged</c> here so a completed/failed engine run
    /// re-snapshots through the existing debounced loop. No synthetic outbox event is written;
    /// event-driven snapshot behavior is unchanged.</summary>
    public void MarkProjectionSnapshotDirty()
    {
        if (_snapshots is null) return;
        _projectionsDirtyAt = DateTimeOffset.UtcNow;
        _trigger.Writer.TryWrite(0);
        _log.Debug("spoke: projection snapshot marked dirty (no event appended)");
    }

    public void Start(CancellationToken stopping)
    {
        // The stop must be a cancellation, not just a channel close: ReadAsync on a
        // completed channel throws ChannelClosedException, which the loop's
        // transient-failure catch would retry forever.
        var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, _stop.Token);
        _loop = Task.Run(() => RunAsync(linked.Token));
        _sseLoop = Task.Run(() => SseDownLinkAsync(linked.Token));
    }

    public async Task StopAsync()
    {
        _trigger.Writer.TryComplete();
        _stop.Cancel();
        foreach (var task in new[] { _loop, _sseLoop })
            if (task is not null)
                try { await task; } catch (OperationCanceledException) { }
    }

    // ---- the loop ----

    private async Task RunAsync(CancellationToken ct)
    {
        _log.Information("spoke: forwarder starting — hub {HubUrl}, spoke name {Name}",
            _options.HubUrl, _options.SpokeName);
        var backoff = TimeSpan.FromSeconds(2);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_client is null)
                {
                    await TryPairAsync(ct);
                    backoff = TimeSpan.FromSeconds(2);
                }
                if (_client is not null)
                {
                    await HeartbeatAsync(ct);
                    await DrainAsync(ct);
                    await RunCommandsAsync(ct);
                    // Debounced projection refresh: after the quiet period following the last
                    // plan/session change, re-snapshot so the hub's board and lens follow.
                    if (_projectionsDirtyAt != default
                        && DateTimeOffset.UtcNow - _projectionsDirtyAt > ProjectionRefreshQuiet
                        && DateTimeOffset.UtcNow - _lastSnapshotAt > ProjectionRefreshQuiet
                        && _snapshots is not null)
                    {
                        _projectionsDirtyAt = default;
                        _lastSnapshotAt = DateTimeOffset.UtcNow;
                        await RebuildHubAsync(ct);
                    }
                    backoff = TimeSpan.FromSeconds(2);
                }
                // Reactive when events arrive; otherwise the earlier of the next heartbeat or
                // the moment the debounced projection refresh falls due. Without that second
                // bound the refresh could only run inside an iteration — i.e. on the NEXT
                // event or at the heartbeat, which is the staleness the hub board showed
                // (a single status change then sat dirty for up to a full heartbeat).
                using var tick = CancellationTokenSource.CreateLinkedTokenSource(ct);
                tick.CancelAfter(NextTickDelay());
                try { await _trigger.Reader.ReadAsync(tick.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* scheduled tick */ }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // The hook path never sees this: a hub outage degrades the spoke's up-link,
                // never prompting (the loop retries with backoff and the heartbeat surfaces
                // the outage as presence, per the degradation matrix).
                _log.Warning(ex, "spoke: forwarder cycle failed against {HubUrl} — retrying in {Backoff}",
                    _options.HubUrl, backoff);
                try { await Task.Delay(backoff, ct); } catch (OperationCanceledException) { return; }
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 60));
            }
        }
    }

    /// <summary>How long the loop may sleep between iterations: the heartbeat interval,
    /// shortened to the moment the debounced projection refresh falls due when projections
    /// are dirty. Never below a millisecond — a past-due refresh wakes the loop at once,
    /// without spinning.</summary>
    private TimeSpan NextTickDelay()
    {
        if (_snapshots is null || _projectionsDirtyAt == default) return _heartbeatInterval;
        var quietAt = _projectionsDirtyAt + ProjectionRefreshQuiet;
        var lastSnapshotAt = _lastSnapshotAt + ProjectionRefreshQuiet;
        var fireAt = quietAt > lastSnapshotAt ? quietAt : lastSnapshotAt;
        var dueIn = fireAt - DateTimeOffset.UtcNow;
        if (dueIn >= _heartbeatInterval) return _heartbeatInterval;
        return dueIn > TimeSpan.FromMilliseconds(1) ? dueIn : TimeSpan.FromMilliseconds(1);
    }

    // ---- pairing / registration ----

    /// <summary>Pairing: adopt persisted credentials, or register fresh. A spoke that was
    /// re-registered under a name the hub already owns (name collision) stays unpaired and
    /// retries — the fix is pairing approval at the hub, not a second registration path.</summary>
    private async Task TryPairAsync(CancellationToken ct)
    {
        var persisted = _options.LoadState();
        var token = persisted?.Token
                    ?? Environment.GetEnvironmentVariable("AGENTHQ_WORKER_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
            return; // never paired and no token: idle; heartbeat-less presence is honest
        var http = _newHttpClient();
        var client = new AgentHqClient(http, token);
        if (persisted is null || _mustRegister)
        {
            _mustRegister = false;
            var repos = (await _repos.ListAsync()).Select(r => Path.GetFileName(r.RootPath.TrimEnd('/'))).ToArray();
            var capabilities = new List<Capability> { new("plan-engine", repositories: repos) };
            if (_projection is not null && _projection.IsUsable)
            {
                // Scope is transport-visible (§C.3/§E.1): advertise the projection capability
                // only for the resolved configured repository. If the repo is absent/ambiguous
                // or has a non-docs/plans dir, the capability is withheld (hub reports
                // not-projected) and ResolveRepositoryAsync has logged the reason.
                var projectionRepo = await _projection.GetCapabilityRepositoryNameAsync(ct);
                if (!string.IsNullOrEmpty(projectionRepo))
                {
                    capabilities.Add(new Capability("plan-projection",
                        repositories: [projectionRepo], schemaVersion: "1"));
                }
                else
                {
                    _log.Warning(
                        "spoke: plan-projection capability withheld — configured repository could not be resolved; " +
                        "the hub will report not-projected until it resolves");
                }
            }
            var response = await client.RegisterAsync(
                new RegisterRequest(_options.SpokeName, Environment.MachineName, _options.Version,
                    capabilities.ToArray()), ct);
            persisted = new SpokeOptions.WorkerState(response.workerId, token);
            _options.SaveState(persisted);
            _log.Information("spoke: registered with the hub as {WorkerId}", response.workerId);
        }
        _workerId = persisted.WorkerId;
        _token = token;
        _client = client;
        // Pairing/reconnect is a projection trigger (§E.2): refresh after downtime. This is
        // an explicit hook, never a synthetic plan.projection_changed event.
        _projection?.MarkDirtyForScope("reconnect");
    }

    // ---- heartbeat + startup reconcile ----

    private long _hubLastAccepted;

    /// <summary>Heartbeat, and the startup reconcile it feeds: never assume the hub still
    /// holds this spoke's history. A hub with no state gets the bulk snapshot (the rebuild
    /// path, overview criterion 8); only a spoke built without a snapshot builder holds.</summary>
    private async Task HeartbeatAsync(CancellationToken ct)
    {
        HeartbeatResponse response;
        try
        {
            response = await _client!.HeartbeatAsync(_workerId!, _options.Version, ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // The hub no longer knows this worker — wiped or replaced (the rebuild case,
            // overview criterion 8): re-register with the SAME persisted token (it is the
            // pairing secret, re-seeded at the hub by the operator) and let the mid-log
            // cursor trigger the snapshot rebuild on the next cycle. Deleting the state
            // file here would forget the token and strand the spoke unpaired.
            _log.Information("spoke: the hub does not know {WorkerId} — re-registering", _workerId);
            _client = null;
            _workerId = null;
            _mustRegister = true;
            await TryPairAsync(ct);
            return;
        }
        _hubLastAccepted = response.lastAcceptedSeq;
        _commandsPending = response.commandsPending;
        // The contract's rule (rule 5), stated as the contract states it: on start, register
        // then send the bulk snapshot. Projections (plans, history, sessions, lessons) travel
        // ONLY in snapshots — deltas alone can never seed them — so EVERY start snapshots
        // once, whether the hub is fresh, wiped, or mid-history. A wiped hub additionally
        // reports lastAcceptedSeq 0 with a mid-log cursor and would otherwise hold.
        var wiped = response.lastAcceptedSeq == 0;
        if (_snapshotOnStart || wiped)
        {
            _snapshotOnStart = false;
            var lastLocal = await _events.LastSeqAsync();
            if (lastLocal == 0) return; // fresh spoke: nothing to say yet
            if (_snapshots is null)
            {
                _log.Warning(
                    "spoke: no snapshot builder wired — projections cannot replicate; pairing state at {StatePath}",
                    _options.StatePath);
                return;
            }
            await RebuildHubAsync(ct);
            return; // the snapshot pinned the cursor; the drain resumes from the next event
        }
        if (wipedHolds())
        {
            _log.Warning("spoke: drain held — the hub has no history for {WorkerId}; waiting for snapshot rebuild", _workerId);
            return;
        }
    }

    /// <summary>The rebuild: bulk snapshot (rows + markdown + event tail), then pin the
    /// drain cursor to the watermark the snapshot was cut at. Parity holds by construction —
    /// the tail rides in the snapshot, so the hub's nextExpected lands at watermark+1, which
    /// is the first batch the drain will send. A 409 means a repository name this spoke
    /// claims is owned by another worker — a pairing problem only the hub can fix; hold
    /// visibly. (Client 1.0.0 returns void; the cursor parity needs no response.)</summary>
    private async Task RebuildHubAsync(CancellationToken ct)
    {
        var (snapshot, watermark) = await _snapshots!.BuildAsync(_workerId!, ct);
        try
        {
            await _client!.SendSnapshotAsync(_workerId!, snapshot, ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            _log.Warning(
                "spoke: snapshot rejected — a repository name this spoke owns is registered to another worker; " +
                "fix the collision at the hub before this spoke can replicate");
            return;
        }
        _cursor = watermark;
        await _workers.SetStateAsync(CursorKey, _cursor.ToString());
        _lastSnapshotAt = DateTimeOffset.UtcNow;
        _log.Information(
            "spoke: snapshot rebuilt the hub's view of {WorkerId} — cursor pinned to {Watermark}",
            _workerId, watermark);
    }

    // ---- the drain ----

    /// <summary>Drain everything above the cursor, in order, up to the watermark taken at
    /// loop entry. Batches of 200 keep a long offline tail bounded. An ack advances the
    /// cursor; an ahead-of-cursor reject rewinds to the hub's expected value and resends —
    /// ack-lost resends and replays are no-ops on the hub by the origin key.</summary>
    internal async Task DrainAsync(CancellationToken ct)
    {
        if (_client is null) return;
        await LoadCursorAsync();
        // The watermark is purely a batch bound (drain what existed at loop entry); the
        // hub-has-no-state gate lives in the heartbeat check below.
        var watermark = await _events.LastSeqAsync();
        while (_cursor < watermark && !ct.IsCancellationRequested)
        {
            if (wipedHolds())
            {
                _log.Warning("spoke: drain held — the hub has no history for {WorkerId}; waiting for snapshot rebuild",
                    _workerId);
                return;
            }
            var rows = (await _events.ReadSinceAsync(_cursor, limit: 200))
                .Where(r => r.Seq <= watermark).ToList();
            if (rows.Count == 0) return;
            var deltas = rows.Select(ToDelta).ToArray();
            // fromOriginSeq is the CURSOR (the origin of the row before the batch), not the
            // next expected: a fresh spoke sends from=0 — the three-case rule's own first
            // batch. A fresh hub worker starts at nextExpected 0.
            var (ack, expected, status) = await _client.SendEventsAsync(
                _workerId!, new EventsBatch(_cursor, deltas), ct);
            if (ack is not null)
            {
                _cursor = ack.nextExpected - 1;
                await _workers.SetStateAsync(CursorKey, _cursor.ToString());
            }
            else if (expected is not null)
            {
                _log.Information("spoke: drain rewound to the hub cursor {Expected} and resending",
                    expected);
                _cursor = expected.Value - 1;
                await _workers.SetStateAsync(CursorKey, _cursor.ToString());
            }
            else
            {
                throw new AgentHqClientException(
                    $"spoke: events batch rejected by the hub with {status} and no expected cursor; " +
                    "check the contract version on both sides");
            }
        }
    }

    /// <summary>Loads the persisted drain cursor once (0 = fresh). _cursor is also the
    /// written-through cache after every ack.</summary>
    private async Task<long> LoadCursorAsync()
    {
        if (_cursor == 0)
        {
            var persisted = await _workers.GetStateAsync(CursorKey);
            _cursor = persisted is string s && long.TryParse(s, out var v) ? v : 0;
        }
        return _cursor;
    }


    // ---- the down-link: command execution ----

    /// <summary>Payload the hub enqueues for a routed /plan command: the exact prompt (one
    /// vocabulary everywhere), the repository name to resolve it against, and the actor
    /// passthrough — the original session id or identity, never the worker.</summary>
    private sealed record PlanCommandPayload(string Prompt, string RepoName, string Actor, string ActorType,
        bool Submit = false, string? Name = null, string? Slug = null, string? Markdown = null,
        string? Description = null, string[]? WriteScope = null,
        bool Meta = false, long? Priority = null, string? SessionId = null,
        bool CloseArchived = false, string? ArchivedPath = null, string? Note = null,
        bool RetireDuplicate = false, string? CanonicalSlug = null,
        bool Restore = false, string? RestoreStatus = null,
        bool Claim = false, string? Holder = null, string? Worktree = null, string? Branch = null,
        bool Release = false, bool SetWriteScope = false,
        string? Harness = null, bool Metadata = false, PlanMetadataPatch? Patch = null,
        bool Outcome = false, string? TargetStatus = null, PlanOutcomeFacts? Facts = null,
        bool SetBlocked = false, bool Blocked = false, string? Reason = null, string? WaitingOn = null,
        bool Triage = false, string? TriageStatus = null, long? TriagePriority = null,
        bool? TriageBlocked = null, string? TriageBlockedReason = null, string? TriageWaitingOn = null,
        string? TriageSummary = null, string? TriageUserImpact = null, string? TriageOrigin = null);

    /// <summary>Claim and execute queued commands. The SSE down-signal claims immediately
    /// even when the last heartbeat reported <c>commandsPending = 0</c> — that count is
    /// stale until the next 300 s beat, and gating on it made every hub-queued MCP command
    /// wait a full heartbeat. The heartbeat path still uses the pending count as the
    /// long-poll trigger. Execution goes through PlanService — the same one path the hook
    /// feed uses — with the envelope's actor as attribution, so history names the ORIGINAL
    /// actor and the resulting local events replicate upward like any others. Redelivery is
    /// safe: the hub dedupes results by id/hash, and a double-applied transition fails the
    /// state machine visibly rather than corrupting anything.</summary>
    private async Task RunCommandsAsync(CancellationToken ct, bool signaled = false)
    {
        if (_client is null || _plans is null) return;
        // Both the SSE down-link and the heartbeat loop trigger claims; the lease makes a
        // double claim harmless, the gate keeps the two loops from interleaving results.
        if (!await _commandGate.WaitAsync(0, ct)) return;
        try
        {
            if (!signaled && _commandsPending == 0) return;
            _log.Debug("spoke: claiming commands (pending={Pending}, signaled={Signaled})",
                _commandsPending, signaled);
            var envelopes = await _client.ClaimCommandsAsync(_workerId!, waitSeconds: 0, ct);
            _log.Debug("spoke: claimed {Count} envelope(s)", envelopes.Length);
            foreach (var envelope in envelopes)
            {
                _log.Debug("spoke: executing {CommandId} ({Kind})", envelope.commandId, envelope.kind);
                string? error = null;
                var ok = true;
            try
            {
                if (envelope.kind == AgentHqContract.CommandKindHealthCheck)
                {
                    // liveness: nothing to do, arriving here proves the loop works
                }
                else if (envelope.kind == AgentHqContract.CommandKindPlan)
                {
                    var payload = JsonSerializer.Deserialize<PlanCommandPayload>(
                        envelope.payload.GetRawText(), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!;
                    var repo = (await _repos.ListAsync())
                        .FirstOrDefault(r => string.Equals(
                            Path.GetFileName(r.RootPath.TrimEnd('/')), payload.RepoName, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException($"repository '{payload.RepoName}' not found on this spoke");
                    if (payload.Triage)
                    {
                        // Bulk-triage reconciliation: the hub validated that a legal path
                        // exists and queued ONE command; the spoke walks the same edges on
                        // its own row (each hop re-validated there), and the resulting
                        // plan.* events replicate upward like any other transition.
                        var target = PlanStatusCodes.FromCode(
                            payload.TriageStatus ?? throw new InvalidOperationException("triage payload without a target status"));
                        var patch = new PlanMetadataPatch();
                        if (payload.TriageSummary is not null) { patch.HasSummary = true; patch.Summary = payload.TriageSummary; }
                        if (payload.TriageUserImpact is not null) { patch.HasUserImpact = true; patch.UserImpact = payload.TriageUserImpact; }
                        if (payload.TriageOrigin is not null) { patch.HasOrigin = true; patch.Origin = payload.TriageOrigin; }
                        var outcome = await _plans.TriageBySlugAsync(repo.Id,
                            payload.Slug ?? throw new InvalidOperationException("triage payload without a slug"),
                            target, payload.TriagePriority, payload.TriageBlocked, payload.TriageBlockedReason,
                            payload.TriageWaitingOn, patch.HasAny ? patch : null, payload.ActorType,
                            string.IsNullOrWhiteSpace(payload.SessionId) ? payload.Actor : payload.SessionId,
                            string.IsNullOrWhiteSpace(payload.Note) ? null : payload.Note, payload.Harness);
                        if (!outcome.Ok)
                            throw new InvalidOperationException(outcome.Error ?? "triage refused");
                        _log.Information("spoke: routed triage moved {Slug} to {Status}",
                            payload.Slug, outcome.Plan?.Status);
                    }
                    else if (payload.RetireDuplicate)
                    {
                        var outcome = await _plans.RetireDuplicateHolderBySlugAsync(repo.Id,
                            payload.Slug ?? throw new InvalidOperationException("retire-duplicate payload without a slug"),
                            string.IsNullOrWhiteSpace(payload.CanonicalSlug) ? null : payload.CanonicalSlug,
                            payload.ActorType);
                        if (!outcome.Ok)
                            throw new InvalidOperationException(outcome.Error ?? "retire_duplicate_holder refused");
                        _log.Information("spoke: routed retire_duplicate_holder removed {Slug}; file kept at {File}",
                            payload.Slug, outcome.Plan?.FilePath);
                    }
                    else if (payload.Restore)
                    {
                        var target = PlanStatusCodes.FromCode(
                            payload.RestoreStatus ?? throw new InvalidOperationException("restore payload without a target status"));
                        var outcome = await _plans.RestoreAbandonedBySlugAsync(repo.Id,
                            payload.Slug ?? throw new InvalidOperationException("restore payload without a slug"),
                            target, payload.ActorType,
                            string.IsNullOrWhiteSpace(payload.SessionId) ? payload.Actor : payload.SessionId,
                            string.IsNullOrWhiteSpace(payload.Note) ? null : payload.Note,
                            payload.Harness);
                        if (!outcome.Ok)
                            throw new InvalidOperationException(outcome.Error ?? "restore_plan refused");
                        _log.Information("spoke: routed restore_plan revived {Slug} to {Status}",
                            payload.Slug, outcome.Plan?.Status);
                    }
                    else if (payload.Metadata)
                    {
                        var outcome = await _plans.SetMetadataBySlugAsync(repo.Id,
                            payload.Slug ?? throw new InvalidOperationException("metadata payload without a slug"),
                            payload.Patch ?? throw new InvalidOperationException("metadata payload without a patch"),
                            payload.ActorType, payload.SessionId, payload.Harness, payload.Note);
                        if (!outcome.Ok)
                            throw new InvalidOperationException(outcome.Error ?? "metadata refused");
                        _log.Information("spoke: routed metadata update applied to {Slug}", payload.Slug);
                    }
                    else if (payload.Outcome)
                    {
                        TransitionOutcome outcome;
                        if (!string.IsNullOrWhiteSpace(payload.TargetStatus))
                        {
                            var status = PlanStatusCodes.FromCode(payload.TargetStatus.Trim());
                            outcome = await _plans.ApplyManualTransitionBySlugAsync(repo.Id,
                                payload.Slug ?? throw new InvalidOperationException("outcome payload without a slug"),
                                status, payload.ActorType, payload.SessionId, null, payload.Note,
                                harness: payload.Harness, outcome: payload.Facts);
                        }
                        else
                        {
                            outcome = await _plans.RecordOutcomeBySlugAsync(repo.Id,
                                payload.Slug ?? throw new InvalidOperationException("outcome payload without a slug"),
                                payload.Facts ?? new PlanOutcomeFacts(), payload.ActorType,
                                payload.SessionId, payload.Harness, payload.Note);
                        }
                        if (!outcome.Ok)
                            throw new InvalidOperationException(outcome.Error ?? "outcome refused");
                        _log.Information("spoke: routed outcome applied to {Slug} status={Status}",
                            payload.Slug, outcome.Plan?.Status);
                    }
                    else if (payload.SetBlocked)
                    {
                        var outcome = await _plans.SetBlockedBySlugAsync(repo.Id,
                            payload.Slug ?? throw new InvalidOperationException("blocked payload without a slug"),
                            payload.Blocked, payload.Reason, payload.WaitingOn, payload.ActorType,
                            payload.SessionId, payload.Harness, payload.Note);
                        if (!outcome.Ok)
                            throw new InvalidOperationException(outcome.Error ?? "blocked change refused");
                        _log.Information("spoke: routed blocked={Blocked} applied to {Slug}",
                            payload.Blocked, payload.Slug);
                    }
                    else if (payload.Claim)
                    {
                        // Routed implement claim (collision-guards R1): the spoke's row is the
                        // truth; the refusal (a foreign live claim) travels back as the
                        // command result error, so the hub caller sees the same message the
                        // spoke would have produced.
                        var outcome = await _plans.ClaimBySlugAsync(repo.Id,
                            payload.Slug ?? throw new InvalidOperationException("claim payload without a slug"),
                            payload.Holder ?? throw new InvalidOperationException("claim payload without a holder"),
                            string.IsNullOrWhiteSpace(payload.Worktree) ? null : payload.Worktree,
                            string.IsNullOrWhiteSpace(payload.Branch) ? null : payload.Branch,
                            string.IsNullOrWhiteSpace(payload.Note) ? null : payload.Note,
                            payload.ActorType, payload.Harness);
                        if (!outcome.Ok)
                            throw new InvalidOperationException(outcome.Error ?? "claim refused");
                        _log.Information("spoke: routed claim applied to {Slug} for {Holder} worktree={Worktree} branch={Branch}",
                            payload.Slug, payload.Holder, payload.Worktree, payload.Branch);
                    }
                    else if (payload.Release)
                    {
                        var outcome = await _plans.ReleaseBySlugAsync(repo.Id,
                            payload.Slug ?? throw new InvalidOperationException("release payload without a slug"),
                            string.IsNullOrWhiteSpace(payload.SessionId) ? null : payload.SessionId,
                            string.IsNullOrWhiteSpace(payload.Note) ? null : payload.Note,
                            payload.ActorType, payload.Harness);
                        if (!outcome.Ok)
                            throw new InvalidOperationException(outcome.Error ?? "release refused");
                        _log.Information("spoke: routed claim release applied to {Slug}", payload.Slug);
                    }
                    else if (payload.SetWriteScope)
                    {
                        // Routed write-scope replacement (collision-guards R2): an empty list
                        // clears the scope.
                        var outcome = await _plans.SetWriteScopeBySlugAsync(repo.Id,
                            payload.Slug ?? throw new InvalidOperationException("write-scope payload without a slug"),
                            payload.WriteScope,
                            string.IsNullOrWhiteSpace(payload.SessionId) ? null : payload.SessionId,
                            payload.ActorType, payload.Harness);
                        if (!outcome.Ok)
                            throw new InvalidOperationException(outcome.Error ?? "write scope refused");
                        _log.Information("spoke: routed write scope applied to {Slug} ({Count} entries)",
                            payload.Slug, payload.WriteScope?.Length ?? 0);
                    }
                    else if (payload.CloseArchived)
                    {
                        var outcome = await _plans.CloseArchivedBySlugAsync(repo.Id,
                            payload.Slug ?? throw new InvalidOperationException("close-archived payload without a slug"),
                            string.IsNullOrWhiteSpace(payload.ArchivedPath) ? null : payload.ArchivedPath,
                            payload.ActorType, payload.Actor,
                            string.IsNullOrWhiteSpace(payload.Note) ? null : payload.Note,
                            payload.Facts, payload.Harness);
                        if (!outcome.Ok)
                            throw new InvalidOperationException(outcome.Error ?? "close_archived_plan refused");
                        _log.Information("spoke: routed close_archived_plan applied to {Slug} at {File}",
                            payload.Slug, outcome.Plan?.FilePath);
                    }
                    else if (payload.Meta)
                    {
                        // Routed metadata update (update_plan from the hub): the spoke row is
                        // the truth; the next snapshot refreshes the hub's projection.
                        await _plans.UpdateMetaBySlugAsync(repo.Id,
                            payload.Slug ?? throw new InvalidOperationException("meta payload without a slug"),
                            payload.Priority, string.IsNullOrWhiteSpace(payload.SessionId) ? null : payload.SessionId);
                        _log.Information("spoke: routed meta update applied to {Slug}", payload.Slug);
                    }
                    else if (payload.Submit)
                    {
                        // Downward submit: the spoke writes the plan file (the tree is here)
                        // and registers it — the same SubmitAsync the hub endpoint would run
                        // if the files lived on the hub. A declared write scope travels with
                        // it (collision-guards R2); the spoke validates again at its door.
                        var (created, _) = await _plans.SubmitAsync(repo,
                            payload.Name ?? throw new InvalidOperationException("submit payload without a name"),
                            payload.Markdown ?? throw new InvalidOperationException("submit payload without markdown"),
                            string.IsNullOrWhiteSpace(payload.Slug) ? null : payload.Slug,
                            string.IsNullOrWhiteSpace(payload.Description) ? null : payload.Description,
                            payload.WriteScope);
                        _log.Information("spoke: routed submit created plan {Slug} at {File}",
                            created.Slug, created.FilePath);
                    }
                    else
                    {
                        var command = PlanCommand.TryParse(payload.Prompt)
                            ?? throw new InvalidOperationException($"unparseable command '{payload.Prompt}'");
                        var actor = new TransitionActor(payload.ActorType,
                            string.IsNullOrWhiteSpace(payload.SessionId) ? payload.Actor : payload.SessionId,
                            payload.Harness);
                        var outcome = await _plans.ApplyCommandByFileAsync(repo, command, actor,
                            string.IsNullOrWhiteSpace(payload.Note) ? null : payload.Note);
                        if (outcome.Outcome is null)
                            throw new InvalidOperationException(outcome.ResolveError ?? "command did not resolve");
                    }
                }
                else
                {
                    throw new InvalidOperationException($"unsupported command kind '{envelope.kind}'");
                }
            }
            catch (Exception ex)
            {
                ok = false;
                error = ex.Message;
                _log.Warning("spoke: command {CommandId} ({Kind}) failed — {Error}", envelope.commandId, envelope.kind, ex.Message);
            }
                _log.Debug("spoke: posting result for {CommandId} ok={Ok}", envelope.commandId, ok);
                await _client.PostResultAsync(_workerId!, new CommandResult(
                    envelope.commandId, ok, error, AgentHqClient.ResultHash(ok, error), DateTimeOffset.UtcNow), ct);
            }
        }
        finally
        {
            _commandGate.Release();
        }
    }

    /// <summary>The SSE-first down-link (contract rule 0): one GET /events stream with the
    /// worker token; a commands.pending event triggers an immediate claim, so a
    /// hub-originated command executes within a second of enqueue while the stream is
    /// healthy. Last-Event-ID replays from the last seen cursor on reconnect. When the
    /// stream drops, this loop retries with backoff and the heartbeat/long-poll path keeps
    /// commands flowing — the fallback never depends on the stream.</summary>
    private async Task SseDownLinkAsync(CancellationToken ct)
    {
        long lastEventId = 0;
        var backoff = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            if (_client is null || _token is null)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(1), ct); } catch (OperationCanceledException) { return; }
                continue;
            }
            try
            {
                using var http = _newHttpClient();
                using var request = new HttpRequestMessage(HttpMethod.Get, "/events");
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _token);
                request.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
                if (lastEventId > 0)
                    request.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId.ToString());
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();
                backoff = TimeSpan.FromSeconds(1);
                _log.Debug("spoke: SSE down-link connected");
                var stream = await response.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(stream);
                string? eventType = null;
                while (!reader.EndOfStream)
                {
                    var line = await reader.ReadLineAsync(ct);
                    if (line is null) break;
                    if (line.StartsWith("id: ") && long.TryParse(line[4..], out var id)) lastEventId = id;
                    else if (line.StartsWith("event: ")) eventType = line[7..];
                    else if (line.Length == 0)
                    {
                        if (eventType == AgentHqContract.EventTypeCommandsPending)
                        {
                            _log.Debug("spoke: SSE commands.pending at {Id} — claiming now", lastEventId);
                            await RunCommandsAsync(ct, signaled: true);
                        }
                        eventType = null;
                    }
                }
                _log.Information("spoke: SSE down-link ended cleanly — falling back to heartbeat polling");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.Warning("spoke: SSE down-link dropped ({Message}) — reconnecting in {Backoff}; " +
                             "the heartbeat long-poll keeps commands flowing meanwhile", ex.Message, backoff);
            }
            try { await Task.Delay(backoff, ct); } catch (OperationCanceledException) { return; }
            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 30));
        }
    }

    /// <summary>Local event → wire delta. actor comes from the payload when the appending
    /// path recorded one (sessions, commands); otherwise empty — never the worker. The hub
    /// enriches with workerId/originSeq on merge, which is the transportedBy record.</summary>
    private EventDelta ToDelta(AgentHqEvent evt)
    {
        string actor = "";
        if (evt.Payload.ValueKind == JsonValueKind.Object
            && evt.Payload.TryGetProperty("actor", out var a) && a.ValueKind == JsonValueKind.String)
            actor = a.GetString() ?? "";
        return new EventDelta(evt.Seq, evt.Type, evt.At, actor, _workerId ?? "", evt.Payload);
    }
}
