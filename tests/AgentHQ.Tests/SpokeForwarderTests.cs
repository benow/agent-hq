using System.Net;
using System.Text;
using System.Text.Json;
using AgentHQ.Api.Spoke;
using AgentHQ.Client;
using AgentHQ.Core.Events;
using AgentHQ.Infrastructure;
using AgentHQ.Infrastructure.Events;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// The spoke forwarder's up-link (distributed part 4, stage 1), against a fake hub handler
/// that mirrors the server's three-case rule, and real stores on a temporary SQLite file.
/// No watchers, no in-memory host — the forwarder talks HTTP to the fake and Dapper to the
/// real store. All spoke tests live in this one class so the AGENTHQ_WORKER_TOKEN
/// environment probe (registration test) never races a parallel class.
/// </summary>
public class SpokeForwarderTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ahq-spoke-" + Guid.NewGuid().ToString("N"));
    private AgentHqDb _db = null!;
    private EventStore _events = null!;
    private WorkerStore _workers = null!;
    private PlanStore _plans = null!;
    private RepositoryStore _repos = null!;
    private FakeHubHandler _hub = null!;
    private SpokeForwarder _forwarder = null!;

    public Task InitializeAsync()
    {
        _db = new AgentHqDb(Path.Combine(_dir, "spoke.sqlite"));
        _db.Migrate();
        _events = new EventStore(_db);
        _workers = new WorkerStore(_db);
        _plans = new PlanStore(_db);
        _repos = new RepositoryStore(_db, Path.Combine(_dir, "worktrees"));
        _hub = new FakeHubHandler();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_forwarder is not null) await _forwarder.StopAsync();
        // AgentHqDb opens per-call connections; no dispose to run. Just drop the temp tree.
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private SpokeOptions Options(bool withState = true, string? token = "tok-test")
    {
        var options = new SpokeOptions("http://fakehub", "spoke-test",
            Path.Combine(_dir, "spoke", "worker.json"), "1.0.0");
        if (withState)
            options.SaveState(new SpokeOptions.WorkerState("w-test", token ?? throw new ArgumentNullException(nameof(token))));
        return options;
    }

    /// <summary>Starts a forwarder wired to the fake hub with a fast heartbeat, and returns
    /// a poll that waits until <paramref name="until"/> holds (time-boxed, no sleeps).</summary>
    private SpokeForwarder StartForwarder(SpokeOptions options, TimeSpan? interval = null, bool withSnapshotBuilder = true,
        PlanService? plans = null, PlanProjectionService? projection = null)
    {
        var builder = withSnapshotBuilder
            ? new SpokeSnapshotBuilder(new PlanStore(_db), new SessionStore(_db), _repos, _events,
                path => File.Exists(path) ? File.ReadAllText(path) : null)
            : null;
        var sinkLogger = new Serilog.LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Sink(new XunitLogSink())
            .CreateLogger();
        var forwarder = new SpokeForwarder(_events, _workers, _repos, options,
            sinkLogger, interval ?? TimeSpan.FromMilliseconds(50), builder,
            httpClientFactory: () => new HttpClient(_hub) { BaseAddress = new Uri("http://fakehub") },
            plans: plans, projection: projection);
        forwarder.Start(CancellationToken.None);
        _forwarder = forwarder;
        return forwarder;
    }

    private async Task WaitForAsync(Func<bool> until, string what, int seconds = 5)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (until()) return;
            await Task.Delay(20);
        }
        Assert.True(until(), $"{what} — forwarder log: {string.Join(" | ", XunitLogSink.Drain())}");
    }

    private Task<AgentHqEvent> AppendAsync(string type, object payload) => _events.AppendAsync(type, payload);

    [Fact]
    public async Task First_pairing_snapshots_the_hub_then_drains_reactively()
    {
        await AppendAsync("plan.created", new { slug = "alpha" });
        await AppendAsync("plan.status_changed", new { slug = "alpha", actor = "sess-123" });
        await AppendAsync("session.created", new { provider = "zcode" });
        StartForwarder(Options());
        // Fresh hub → bulk snapshot (rule 5): the tail carries the three events, projections
        // ride along, cursor pins to the watermark.
        await WaitForAsync(() => _hub.Snapshots.Count == 1, "the first-pairing snapshot");
        Assert.Equal([1, 2, 3], _hub.Snapshots[0].events.Select(e => e.originSeq));
        Assert.Equal("3", await _workers.GetStateAsync("spoke.drain.cursor"));
        // Reactive: an append after the snapshot drains as a normal batch. Wait on the
        // cursor (the fake records the event mid-handler, before the ack is processed).
        await AppendAsync("plan.updated", new { slug = "alpha" });
        await WaitForAsync(() => _workers.GetStateAsync("spoke.drain.cursor").GetAwaiter().GetResult() == "4",
            "the late event to drain reactively");
        var batch = Assert.Single(_hub.Batches);
        Assert.Equal([4], batch.events.Select(e => e.originSeq));
        // Actor passthrough rides the snapshot tail (status_changed carried sess-123).
        Assert.Equal("sess-123", _hub.Snapshots[0].events[1].actor);
        Assert.Equal("w-test", _hub.Snapshots[0].events[1].transportedBy);
        Assert.Equal("4", await _workers.GetStateAsync("spoke.drain.cursor"));
    }

    [Fact]
    public async Task Ahead_of_cursor_reject_rewinds_and_resends_without_loss()
    {
        await AppendAsync("plan.created", new { slug = "beta" });
        await AppendAsync("plan.updated", new { slug = "beta" });
        StartForwarder(Options());
        // First pairing snapshots; once the hub holds history, the reject path is exercised
        // by forcing a rewind on the next real batch.
        await WaitForAsync(() => _hub.Snapshots.Count == 1, "the first-pairing snapshot");
        await AppendAsync("plan.status_changed", new { slug = "beta" });
        _hub.RejectOnceWith = 3;
        await WaitForAsync(() => _hub.Events.Count == 3, "the third event to land after the rewind");
        Assert.Contains(_hub.Rejects, r => r == 422);
        // No duplication at the hub: snapshot tail + batch, each origin applied exactly once.
        Assert.Equal([1, 2, 3], _hub.Events.Select(e => e.originSeq).Distinct().OrderBy(x => x));
    }

    [Fact]
    public async Task Unpaired_spoke_registers_nothing_and_drains_nothing()
    {
        StartForwarder(Options(withState: false));
        await AppendAsync("plan.created", new { slug = "gamma" });
        await Task.Delay(300); // several heartbeat cycles would have fired at the 50 ms interval
        Assert.False(_hub.Registered);
        Assert.Empty(_hub.Events);
    }

    [Fact]
    public async Task Fresh_registration_uses_the_worker_token_and_persists_the_pairing()
    {
        Environment.SetEnvironmentVariable("AGENTHQ_WORKER_TOKEN", "tok-fresh");
        try
        {
            await _repos.RegisterAsync(Path.Combine(_dir, "repo-one"), "local", null);
            StartForwarder(Options(withState: false));
            // Wait on the persisted pairing, not the hub flag: the fake hub flips its
            // Registered flag inside the request handler, before the spoke saves state.
            await WaitForAsync(() => Options(withState: false).LoadState() is not null,
                "the pairing to persist after registration");
            var persisted = Options(withState: false).LoadState();
            Assert.NotNull(persisted);
            Assert.Equal("w-test", persisted!.WorkerId);
            Assert.Equal("tok-fresh", persisted.Token);
            Assert.Equal(["repo-one"], Assert.Single(_hub.Registrations).capabilities
                .Single(c => c.kind == "plan-engine").repositories);
            // Projection is disabled in this host: no plan-projection capability.
            Assert.DoesNotContain(_hub.Registrations.Single().capabilities,
                c => c.kind == "plan-projection");
        }
        finally
        {
            Environment.SetEnvironmentVariable("AGENTHQ_WORKER_TOKEN", null);
        }
    }

    [Fact]
    public async Task Projection_capability_is_advertised_when_enabled_and_resolved()
    {
        Environment.SetEnvironmentVariable("AGENTHQ_WORKER_TOKEN", "tok-projection");
        try
        {
            await _repos.RegisterAsync(Path.Combine(_dir, "proj-repo"), "local", null);
            var projection = new PlanProjectionService(new PlanProjectionOptions
            {
                Enabled = true, Repository = "proj-repo", EnginePath = "scripts/fake.sh",
                TimeoutSeconds = 5
            }, _repos, new PlanProjectionStore(_db));
            StartForwarder(Options(withState: false), projection: projection);
            await WaitForAsync(() => _hub.Registrations.Count == 1,
                "registration with the projection capability");
            var capabilities = _hub.Registrations.Single().capabilities;
            var planEngine = capabilities.Single(c => c.kind == "plan-engine");
            Assert.Contains("proj-repo", planEngine.repositories!);
            var cap = capabilities.Single(c => c.kind == "plan-projection");
            Assert.Equal(["proj-repo"], cap.repositories);
            Assert.Equal("1", cap.schemaVersion);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AGENTHQ_WORKER_TOKEN", null);
        }
    }

    [Fact]
    public async Task Projection_capability_is_withheld_when_configured_repo_is_unresolved()
    {
        Environment.SetEnvironmentVariable("AGENTHQ_WORKER_TOKEN", "tok-projection-unresolved");
        try
        {
            await _repos.RegisterAsync(Path.Combine(_dir, "some-other-repo"), "local", null);
            var projection = new PlanProjectionService(new PlanProjectionOptions
            {
                Enabled = true, Repository = "missing-repo", EnginePath = "scripts/fake.sh",
                TimeoutSeconds = 5
            }, _repos, new PlanProjectionStore(_db));
            StartForwarder(Options(withState: false), projection: projection);
            await WaitForAsync(() => _hub.Registrations.Count == 1, "registration without the capability");
            var capabilities = _hub.Registrations.Single().capabilities;
            Assert.DoesNotContain(capabilities, c => c.kind == "plan-projection");
            Assert.Contains(capabilities, c => c.kind == "plan-engine");
        }
        finally
        {
            Environment.SetEnvironmentVariable("AGENTHQ_WORKER_TOKEN", null);
        }
    }

    [Fact]
    public async Task Hub_with_no_history_holds_a_mid_log_drain_visibly()
    {
        // A spoke built WITHOUT a snapshot builder cannot rebuild the hub: the drain must
        // hold — never resend a mid-log tail at a hub that expects a snapshot.
        await AppendAsync("plan.created", new { slug = "delta" });
        await AppendAsync("plan.updated", new { slug = "delta" });
        await _workers.SetStateAsync("spoke.drain.cursor", "2");
        _hub.EmptyHistory = true;
        StartForwarder(Options(), withSnapshotBuilder: false);
        await Task.Delay(300);
        Assert.Empty(_hub.Events);
    }

    [Fact]
    public async Task Hub_wipe_is_rebuilt_from_a_snapshot_and_the_drain_resumes()
    {
        // The spoke drained to seq 2 once; the hub lost its state. The heartbeat discovers
        // lastAcceptedSeq 0, the snapshot (rows + markdown + tail) rebuilds the hub, the
        // cursor pins to the snapshot's watermark, and the next local event drains normally.
        await AppendAsync("plan.created", new { slug = "eps" });
        await AppendAsync("plan.updated", new { slug = "eps" });
        await _workers.SetStateAsync("spoke.drain.cursor", "2");
        _hub.EmptyHistory = true;
        StartForwarder(Options());
        await WaitForAsync(() => _hub.Snapshots.Count == 1, "the snapshot to arrive at the hub");
        Assert.Equal([1, 2], _hub.Snapshots[0].events.Select(e => e.originSeq));
        Assert.Equal("2", await _workers.GetStateAsync("spoke.drain.cursor"));
        await WaitForAsync(() => _hub.Events.Count == 2, "the snapshot tail to land as events");
        // Drain resumes at the watermark, no resend, no gap.
        await AppendAsync("plan.status_changed", new { slug = "eps", actor = "sess-2" });
        await WaitForAsync(() => _hub.Events.Count == 3, "the post-rebuild event to drain");
        Assert.Equal([1, 2, 3], _hub.Events.Select(e => e.originSeq).OrderBy(x => x));
    }

    [Fact]
    public async Task Offline_events_drain_in_order_once_the_hub_returns()
    {
        // First event lands; the hub goes down; two more events queue locally while the
        // spoke's loop retries; the hub returns and the offline tail drains in order,
        // exactly once.
        await AppendAsync("plan.created", new { slug = "eps" });
        StartForwarder(Options());
        await WaitForAsync(() => _hub.Snapshots.Count == 1, "the first-pairing snapshot");
        _hub.FailAll = true;
        await AppendAsync("plan.status_changed", new { slug = "eps", actor = "sess-9" });
        await AppendAsync("plan.updated", new { slug = "eps" });
        await Task.Delay(400); // several failed cycles against the outage
        _hub.FailAll = false;
        await WaitForAsync(() => _hub.Events.Count == 3, "the offline tail to drain after recovery");
        Assert.Equal([1, 2, 3], _hub.Events.Select(e => e.originSeq).OrderBy(x => x));
    }

    [Fact]
    public async Task Routed_command_executes_locally_and_the_actor_passes_through_to_history()
    {
        // The hub queues a /plan start for a repository this spoke owns; the spoke claims
        // it, applies it through the SAME PlanService the hook feed uses, and the history
        // row names the ORIGINAL actor (criterion 11) while the resulting event drains
        // upward with actor + transportedBy set (criterion 3's outcome flow).
        var repo = await _repos.RegisterAsync(Path.Combine(_dir, "repo-one"), "local", null);
        var planPath = Path.Combine(_dir, "repo-one", "docs", "plans", "routed-plan.md");
        Directory.CreateDirectory(Path.GetDirectoryName(planPath)!);
        await File.WriteAllTextAsync(planPath, "# routed plan");
        await _plans.InsertAsync(new AgentHQ.Models.PlanRow
        {
            Id = "pl-routed", Slug = "routed-plan", Name = "routed", RepositoryId = repo.Id,
            FilePath = planPath, Status = "submitted"
        });
        var store = new PlanStore(_db);
        var planService = new PlanService(store, _repos, _events, Serilog.Log.Logger);
        _hub.PendingCommands.Add(
            "{\"commandId\":\"c-1\",\"kind\":\"plan.command\",\"repo\":\"repo-one\"," +
            "\"actor\":\"sess-origin\",\"payload\":{\"prompt\":\"/plan start routed-plan\"," +
            "\"repoName\":\"repo-one\",\"slug\":\"routed-plan\",\"actor\":\"sess-origin\"," +
            "\"actorType\":\"session\"},\"issuedAt\":\"2026-01-01T00:00:00Z\",\"leaseUntil\":null}");
        StartForwarder(Options(), plans: planService);
        // Wait on the RESULT (the claim request logs before the handler even responds —
        // asserting right after it raced the executor).
        await WaitForAsync(() => _hub.Results.Count >= 1, "the command result to reach the hub");
        Assert.True(_hub.Results.Count == 1, $"results so far {string.Join(" | ", _hub.Results)}; " +
            $"requests {string.Join(" | ", _hub.Requests.TakeLast(8))}; log {string.Join(" | ", XunitLogSink.Drain())}");
        var result = _hub.Results[0];
        Assert.Equal("c-1", result.commandId);
        Assert.True(result.ok, result.error);
        var row = await store.GetAsync("pl-routed");
        Assert.Equal("refining", row!.Status); // start on submitted → refining (the state machine map)
        var history = await store.HistoryAsync("pl-routed");
        Assert.Contains(history, h => h.PlanId == "pl-routed" && h.ActorSessionId == "sess-origin" && h.ActorType == "session");
        // The outcome event flows back through the normal stream.
        await WaitForAsync(() => _hub.Events.Any(e => e.type == "plan.status_changed"), "the status event to drain");
        Assert.Contains(_hub.Events, e => e.type == "plan.status_changed" && e.actor == "sess-origin");
    }

    [Fact]
    public async Task Routed_lifecycle_command_carries_note_to_history_and_event()
    {
        // D2: update_plan_status routes an explicit note in the payload; the spoke applies it
        // to the transition history/event on a forward command whose /plan vocabulary has no
        // reason tail (/plan start).
        var repo = await _repos.RegisterAsync(Path.Combine(_dir, "repo-note"), "local", null);
        var planPath = Path.Combine(_dir, "repo-note", "docs", "plans", "routed-note.md");
        Directory.CreateDirectory(Path.GetDirectoryName(planPath)!);
        await File.WriteAllTextAsync(planPath, "# routed note");
        await _plans.InsertAsync(new AgentHQ.Models.PlanRow
        {
            Id = "pl-routed-note", Slug = "routed-note", Name = "routed note", RepositoryId = repo.Id,
            FilePath = planPath, Status = "submitted"
        });
        var store = new PlanStore(_db);
        var planService = new PlanService(store, _repos, _events, Serilog.Log.Logger);
        _hub.PendingCommands.Add(
            "{\"commandId\":\"c-note\",\"kind\":\"plan.command\",\"repo\":\"repo-note\"," +
            "\"actor\":\"sess-origin\",\"payload\":{\"prompt\":\"/plan start routed-note live start note\"," +
            "\"note\":\"live start note\",\"repoName\":\"repo-note\",\"slug\":\"routed-note\"," +
            "\"actor\":\"sess-origin\",\"actorType\":\"session\"},\"issuedAt\":\"2026-01-01T00:00:00Z\",\"leaseUntil\":null}");
        StartForwarder(Options(), plans: planService);
        await WaitForAsync(() => _hub.Results.Count >= 1, "the command result to reach the hub");
        Assert.True(_hub.Results[0].ok, _hub.Results[0].error);
        var history = await store.HistoryAsync("pl-routed-note");
        var row = history.Last(h => h.Command == "/plan start");
        Assert.Equal("live start note", row.Note);
        var evt = (await _events.ReadSinceAsync(0)).Last(e => e.Type == "plan.status_changed");
        Assert.Equal("live start note", evt.Payload.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Routed_restore_revives_abandoned_plan_with_audit()
    {
        // restore_plan routed from the hub: the spoke — the owner of the row and file — applies
        // the allowlisted revive with the caller's actor and mandatory reason, and the audit
        // history row + event carry command restore_plan.
        var repo = await _repos.RegisterAsync(Path.Combine(_dir, "repo-restore"), "local", null);
        var planPath = Path.Combine(_dir, "repo-restore", "docs", "plans", "routed-restore.md");
        Directory.CreateDirectory(Path.GetDirectoryName(planPath)!);
        await File.WriteAllTextAsync(planPath, "# routed restore");
        await _plans.InsertAsync(new AgentHQ.Models.PlanRow
        {
            Id = "pl-routed-restore", Slug = "routed-restore", Name = "routed restore",
            RepositoryId = repo.Id, FilePath = planPath, Status = "abandoned"
        });
        var store = new PlanStore(_db);
        var planService = new PlanService(store, _repos, _events, Serilog.Log.Logger);
        _hub.PendingCommands.Add(
            "{\"commandId\":\"c-restore\",\"kind\":\"plan.command\",\"repo\":\"repo-restore\"," +
            "\"actor\":\"restore-sess\",\"payload\":{\"restore\":true,\"restoreStatus\":\"verified\"," +
            "\"repoName\":\"repo-restore\",\"slug\":\"routed-restore\"," +
            "\"note\":\"landed 8d8efe593; proof passed\",\"actor\":\"restore-sess\"," +
            "\"actorType\":\"openclaw\",\"sessionId\":\"restore-sess\",\"harness\":\"dsh\"}," +
            "\"issuedAt\":\"2026-01-01T00:00:00Z\",\"leaseUntil\":null}");
        StartForwarder(Options(), plans: planService);
        await WaitForAsync(() => _hub.Results.Count >= 1, "the restore command result to reach the hub");
        Assert.True(_hub.Results[0].ok, _hub.Results[0].error);
        var row = await store.GetAsync("pl-routed-restore");
        Assert.Equal("verified", row!.Status);
        var audit = (await store.HistoryAsync("pl-routed-restore"))
            .Single(h => h.Command == "restore_plan");
        Assert.Equal("abandoned", audit.FromStatus);
        Assert.Equal("verified", audit.ToStatus);
        Assert.Equal("openclaw", audit.ActorType);
        Assert.Equal("restore-sess", audit.ActorSessionId);
        Assert.Equal("dsh", audit.ActorHarness);
        Assert.Equal("landed 8d8efe593; proof passed", audit.Note);
        var evt = (await _events.ReadSinceAsync(0)).Last(e => e.Type == "plan.status_changed");
        Assert.Equal("restore_plan", evt.Payload.GetProperty("command").GetString());
        Assert.Equal("abandoned", evt.Payload.GetProperty("fromStatus").GetString());
        Assert.Equal("verified", evt.Payload.GetProperty("toStatus").GetString());
        Assert.Equal("dsh", evt.Payload.GetProperty("actorHarness").GetString());
    }

    [Fact]
    public async Task Routed_triage_walks_the_chain_and_applies_meta_in_one_command()
    {
        // Bulk-triage reconciliation routed from the hub: ONE triage command carries the
        // target state plus metadata/priority/blocked, and the spoke walks the legal edges
        // locally (the hub had validated the path; the spoke re-validates each hop).
        var repo = await _repos.RegisterAsync(Path.Combine(_dir, "repo-triage"), "local", null);
        var planPath = Path.Combine(_dir, "repo-triage", "docs", "plans", "routed-triage.md");
        Directory.CreateDirectory(Path.GetDirectoryName(planPath)!);
        await File.WriteAllTextAsync(planPath, "# routed triage");
        await _plans.InsertAsync(new AgentHQ.Models.PlanRow
        {
            Id = "pl-routed-triage", Slug = "routed-triage", Name = "routed triage",
            RepositoryId = repo.Id, FilePath = planPath, Status = "submitted"
        });
        var store = new PlanStore(_db);
        var planService = new PlanService(store, _repos, _events, Serilog.Log.Logger);
        _hub.PendingCommands.Add(
            "{\"commandId\":\"c-triage\",\"kind\":\"plan.command\",\"repo\":\"repo-triage\"," +
            "\"actor\":\"triage-sess\",\"payload\":{\"triage\":true,\"triageStatus\":\"implementing\"," +
            "\"triagePriority\":200,\"triageBlocked\":true,\"triageBlockedReason\":\"awaiting approval\"," +
            "\"triageWaitingOn\":\"andy\",\"triageSummary\":\"Triage summary\"," +
            "\"triageUserImpact\":\"Triage impact\",\"triageOrigin\":\"Triage origin\"," +
            "\"repoName\":\"repo-triage\",\"slug\":\"routed-triage\"," +
            "\"note\":\"bulk triage: routed chain\",\"actor\":\"triage-sess\"," +
            "\"actorType\":\"openclaw\",\"sessionId\":\"triage-sess\",\"harness\":\"dsh\"}," +
            "\"issuedAt\":\"2026-01-01T00:00:00Z\",\"leaseUntil\":null}");
        StartForwarder(Options(), plans: planService);
        await WaitForAsync(() => _hub.Results.Count >= 1, "the triage command result to reach the hub");
        Assert.True(_hub.Results[0].ok, _hub.Results[0].error);
        var row = (await store.GetAsync("pl-routed-triage"))!;
        Assert.Equal("implementing", row.Status);
        Assert.Equal(200, row.Priority);
        Assert.True(row.IsBlockedBool);
        Assert.Equal("awaiting approval", row.BlockedReason);
        Assert.Equal("andy", row.WaitingOn);
        Assert.Equal("Triage summary", row.Summary);
        Assert.Equal("Triage impact", row.UserImpact);
        Assert.Equal("Triage origin", row.Origin);
        var hops = (await store.HistoryAsync("pl-routed-triage"))
            .Where(h => h.Command == "triage").OrderBy(h => h.Seq).ToList();
        Assert.Equal(3, hops.Count);
        Assert.Equal("refining", hops[0].ToStatus);
        Assert.Equal("implementing", hops[2].ToStatus);
        Assert.Equal("triage-sess", hops[0].ActorSessionId);
        Assert.Equal("dsh", hops[0].ActorHarness);
        Assert.Equal("bulk triage: routed chain", hops[0].Note);
        await WaitForAsync(() => _hub.Events.Count(e => e.type == "plan.bulk_status_changed") >= 3,
            "the three triage hops to drain as events");
        Assert.Contains(_hub.Events, e => e.type == "plan.bulk_status_changed"
            && e.payload.GetProperty("command").GetString() == "triage"
            && e.payload.GetProperty("toStatus").GetString() == "implementing");
    }

    [Fact]
    public async Task Routed_submit_created_event_carries_warnings_and_resolves_known_dependency()
    {
        // D3: the spoke's plan.created event carries the metadata warnings it computed; a
        // known dependency still resolves to a link, an unknown token is warned and not stored.
        var repo = await _repos.RegisterAsync(Path.Combine(_dir, "repo-warn"), "local", null);
        var store = new PlanStore(_db);
        var planService = new PlanService(store, _repos, _events, Serilog.Log.Logger);
        var (known, _) = await planService.SubmitAsync(repo, "known dep",
            "# Known Dep\n\n## Goal\nx\n");
        var markdown = "Depends on: known-dep, no-such-prm-dep-xyz\n# New Plan\n\n## Goal\nx\n";
        _hub.PendingCommands.Add(JsonSerializer.Serialize(new
        {
            commandId = "c-warn", kind = "plan.command", repo = "repo-warn", actor = "submittal",
            payload = new
            {
                submit = true, repoName = "repo-warn", name = "warn routed", slug = "warn-routed",
                markdown, actor = "submittal", actorType = "submittal"
            },
            issuedAt = "2026-01-01T00:00:00Z", leaseUntil = (long?)null
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        StartForwarder(Options(), plans: planService);
        await WaitForAsync(() => _hub.Results.Count >= 1, "the submit result to reach the hub");
        Assert.True(_hub.Results[0].ok, _hub.Results[0].error);
        var created = await store.FindBySlugAsync(repo.Id, "warn-routed");
        Assert.NotNull(created);
        var deps = await store.DependenciesAsync(created!.Id);
        Assert.Contains(deps, d => d.Id == known.Id);
        Assert.DoesNotContain(deps, d => d.Slug.Contains("no-such", StringComparison.Ordinal));
        var evt = (await _events.ReadSinceAsync(0)).Last(e => e.Type == "plan.created");
        var warnings = evt.Payload.GetProperty("warnings").EnumerateArray()
            .Select(w => w.GetString()!).ToList();
        Assert.Contains(warnings, w => w.Contains("no-such-prm-dep-xyz"));
        Assert.DoesNotContain(warnings, w => w.Contains("known-dep"));
    }

    [Fact]
    public async Task Routed_submit_creates_the_plan_file_and_registers_it()
    {        // The hub cannot write files on a spoke-owned repository: a markdown submit queues
        // downward and the spoke writes + registers the plan (part 4 submit routing).
        var repo = await _repos.RegisterAsync(Path.Combine(_dir, "repo-two"), "local", null);
        var planService = new PlanService(new PlanStore(_db), _repos, _events, Serilog.Log.Logger);
        _hub.PendingCommands.Add(
            "{\"commandId\":\"c-sub\",\"kind\":\"plan.command\",\"repo\":\"repo-two\"," +
            "\"actor\":\"submittal\",\"payload\":{\"submit\":true,\"repoName\":\"repo-two\"," +
            "\"name\":\"downward plan\",\"slug\":\"downward\",\"markdown\":\"# Plan\\n\\n## Goal\\nfrom the hub\\n\"," +
            "\"actor\":\"submittal\",\"actorType\":\"submittal\"},\"issuedAt\":\"2026-01-01T00:00:00Z\",\"leaseUntil\":null}");
        StartForwarder(Options(), plans: planService);
        await WaitForAsync(() => _hub.Results.Count >= 1, "the submit result to reach the hub");
        Assert.True(_hub.Results[0].ok, _hub.Results[0].error);
        var store = new PlanStore(_db);
        var plan = await store.FindBySlugAsync(repo.Id, "downward");
        Assert.NotNull(plan);
        Assert.True(File.Exists(plan!.FilePath), "the spoke wrote the plan file");
        Assert.Equal("downward plan", plan.Name);
    }

    [Fact]
    public async Task LocalAdoptionRefreshesTheHubProjectionReactively()
    {
        // Registration-gap cluster C2/V5: the hub's worker_plans refresh ONLY via snapshots,
        // so the loop must wake for the debounced refresh itself — the old code slept on the
        // full heartbeat and a single status change sat dirty for up to 300 s. Here the
        // heartbeat is ten minutes: the second snapshot can only arrive through the reactive
        // tick, and it must carry the plan the watcher adopted (slug + row), within seconds.
        var repo = await _repos.RegisterAsync(Path.Combine(_dir, "repo-adopt"), "local", null);
        var store = new PlanStore(_db);
        var planService = new PlanService(store, _repos, _events, Serilog.Log.Logger);
        planService.StartWatcher(repo);
        // A spoke with a completely empty log never snapshots at startup ("nothing to say
        // yet") — seed one event so the first pairing produces the baseline snapshot.
        await AppendAsync("session.created", new { provider = "zcode" });
        StartForwarder(Options(), interval: TimeSpan.FromMinutes(10));
        // The host wires events.Published → forwarder.OnLocalEventAsync (the reactive drain
        // signal); this bare store harness must wire it the same way or nothing is reactive.
        _events.Published += _forwarder!.OnLocalEventAsync;
        await WaitForAsync(() => _hub.Snapshots.Count == 1, "the first-pairing snapshot", seconds: 10);

        var file = Path.Combine(_dir, "repo-adopt", "docs", "plans", "adopted-live.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "# adopted\n\n## Goal\nnone\n");

        var deadline = DateTime.UtcNow.AddSeconds(15);
        Snapshot? refreshed = null;
        while (DateTime.UtcNow < deadline)
        {
            refreshed = _hub.Snapshots.FirstOrDefault(s => s.plans.Any(p =>
                p.plan.TryGetProperty("slug", out var slug) && slug.GetString() == "adopted-live"));
            if (refreshed is not null) break;
            await Task.Delay(50);
        }
        Assert.True(refreshed is not null,
            $"no reactive projection refresh within 15 s; snapshots: {_hub.Snapshots.Count}; " +
            $"log: {string.Join(" | ", XunitLogSink.Drain().TakeLast(10))}");
        Assert.True(_hub.Snapshots.Count >= 2, "the refresh must be a second snapshot, not the first");
    }

    /// <summary>The hub side of the v1 wire contract, minimally mirrored: the three-case
    /// ordering rule, the ack shape, and 422 with the expected cursor. Batches are recorded
    /// for the assertions above.</summary>
    private sealed class FakeHubHandler : HttpMessageHandler
    {
        public bool Registered;
        public readonly List<RegisterRequest> Registrations = [];
        public readonly List<EventsBatch> Batches = [];
        public readonly List<EventDelta> Events = [];
        public readonly List<int> Rejects = [];
        public bool FailAll;
        public bool EmptyHistory;
        public int? RejectOnceWith;
        public readonly List<Snapshot> Snapshots = [];
        public readonly List<string> PendingCommands = [];
        public readonly List<(string commandId, bool ok, string? error)> Results = [];
        public readonly List<string> Requests = [];

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken ct)
        {
            if (FailAll) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            Requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            // GET requests carry no content — the command claim is the first contentless call.
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            long nextExpected = Events.Count == 0 ? 0 : Events.Max(e => e.originSeq) + 1;
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/workers/register")
            {
                Registered = true;
                Registrations.Add(JsonSerializer.Deserialize<RegisterRequest>(body, JsonOpts)!);
                return JsonOk("""{"workerId":"w-test","serverTime":"2026-01-01T00:00:00Z","contractVersion":"1"}""");
            }
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/heartbeat"))
                // Server semantics: lastAcceptedSeq is 0 until the first accepted event.
                return JsonOk($$"""
                    {"lastAcceptedSeq":{{((EmptyHistory || Events.Count == 0) ? 0 : Events.Count)}},"commandsPending":{{PendingCommands.Count}},"serverVersion":"1.0.0","contractVersion":"1"}
                    """);
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/commands"))
            {
                var pending = PendingCommands.ToList();
                PendingCommands.Clear();
                return Json("{\"commands\":[" + string.Join(",", pending) + "]}", HttpStatusCode.OK);
            }
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.Contains("/commands/"))
            {
                var doc = System.Text.Json.Nodes.JsonNode.Parse(body)!.AsObject();
                var commandId = request.RequestUri!.AbsolutePath.Split('/')[^2];
                Results.Add((commandId, (bool)doc["ok"]!, (string?)doc["error"]?.ToString()));
                return JsonOk("{\"ok\":true,\"duplicate\":false}");
            }
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/snapshot"))
            {
                var snapshot = JsonSerializer.Deserialize<Snapshot>(body, JsonOpts)!;
                Snapshots.Add(snapshot);
                foreach (var e in snapshot.events) Events.Add(e); // the tail becomes hub history
                EmptyHistory = false; // the rebuild succeeded; heartbeats report history again
                var tailNext = Events.Count == 0 ? 1 : Events.Max(e => e.originSeq) + 1;
                return JsonOk($$"""{"accepted":true,"nextExpected":{{tailNext}}}""");
            }
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/events"))
            {
                var batch = JsonSerializer.Deserialize<EventsBatch>(body, JsonOpts)!;
                if (RejectOnceWith is { } expect)
                {
                    RejectOnceWith = null;
                    Rejects.Add(422);
                    return Json($$"""{"ok":false,"error":"batch_ahead_of_cursor","expected":{{expect}}}""",
                        HttpStatusCode.UnprocessableEntity);
                }
                if (batch.fromOriginSeq > nextExpected)
                {
                    Rejects.Add(422);
                    return Json($$"""{"ok":false,"error":"batch_ahead_of_cursor","expected":{{nextExpected}}}""",
                        HttpStatusCode.UnprocessableEntity);
                }
                Batches.Add(batch);
                foreach (var e in batch.events.Where(e => e.originSeq >= nextExpected))
                    Events.Add(e);
                var last = batch.events.Length == 0 ? nextExpected - 1 : batch.events.Max(e => e.originSeq);
                return JsonOk($$"""{"accepted":true,"globalSeqFrom":1,"nextExpected":{{last + 1}}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage JsonOk(string json) => Json(json, HttpStatusCode.OK);

        private static HttpResponseMessage Json(string json, HttpStatusCode code)
        {
            var response = new HttpResponseMessage(code)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            return response;
        }
    }
}
