using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentHQ.Client;
using AgentHQ.Infrastructure;
using AgentHQ.Infrastructure.Events;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// The E2E spoke actor (distributed part 4, stage 3): the hub and the spoke are two real
/// compositions — the spoke in spoke mode (AGENTHQ_HUB_URL + a client factory that lets the
/// in-memory hub answer it), talking the v1 contract over HTTP, with real watchers and the
/// synthetic ZCode database. The gate in the client factory emulates the physical link:
/// hub-down is the spoke looping against a failing transport, which is exactly what a real
/// outage does to the forwarder. One fixture for the whole class — two hosts, real watchers;
/// tests within the class run sequentially and use distinct plan files.
/// </summary>
public class SpokeE2eTests : IClassFixture<SpokeE2eFixture>
{
    private readonly SpokeE2eFixture fx;
    public SpokeE2eTests(SpokeE2eFixture fixture) => fx = fixture;

    private static readonly JsonSerializerOptions Json = Dtos.Json;

    private async Task WaitForAsync(Func<Task<bool>> until, string what, int seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (await until()) return;
            await Task.Delay(25);
        }
        Assert.True(await until(), $"timed out waiting for: {what} — log: {string.Join(" | ", XunitLogSink.Drain().TakeLast(12))}");
    }

    /// <summary>Registers a repository on the SPOKE through services (the REST write is a
    /// hub surface and is withheld in spoke mode) — the same three steps the endpoint does.</summary>
    private async Task<string> RegisterSpokeRepoAsync(SpokeE2eFixture.SpokePair pair, string rootPath)
    {
        var repo = await pair.Spoke.Get<IRepositoryStore>().RegisterAsync(rootPath, "zcode", null);
        var plans = pair.Spoke.Get<PlanService>();
        plans.StartWatcher(repo);
        await plans.IndexLessonsAsync(repo);
        return repo.Id;
    }

    /// <summary>Adopts a drafted plan file on the spoke (the watcher only re-points EXISTING
    /// registrations; new plans enter through submit or adopt — this is the adopt path the
    /// hub-side submit rides when it routes downward).</summary>
    private async Task<AgentHQ.Models.PlanRow> AdoptSpokePlanAsync(SpokeE2eFixture.SpokePair pair,
        string repoId, string slug, string name)
    {
        var repo = await pair.Spoke.Get<IRepositoryStore>().GetAsync(repoId)
            ?? throw new InvalidOperationException($"repo {repoId} not found");
        var (plan, _, _) = await pair.Spoke.Get<PlanService>().RegisterExistingAsync(repo,
            Path.Combine(repo.PlansDir, $"{slug}.md"), name);
        return plan;
    }

    /// <summary>The injection round trip (part 6 stage 1): a hub-side plan message reaches
    /// the spoke's prompt-digest endpoint inside the hookSpecificOutput envelope, the caller
    /// filter keeps an agent's own lines out, delivery is confirmed at the hub, and an
    /// empty inbox injects nothing.</summary>
    [Fact]
    public async Task Injection_round_trip_delivers_hub_messages_and_confirms()
    {
        var pair = await fx.CreatePairAsync();
        try
        {
            var spokeRepoRoot = Path.Combine(Path.GetTempPath(),
                "spoke-e2e-" + Guid.NewGuid().ToString("N")[..6], fx.RepoName);
            Directory.CreateDirectory(Path.Combine(spokeRepoRoot, "docs", "plans"));
            await File.WriteAllTextAsync(Path.Combine(spokeRepoRoot, "docs", "plans", "msg.md"),
                AgentHQApp.PlanMarkdown("msg"));
            var repoId = await RegisterSpokeRepoAsync(pair, spokeRepoRoot);
            var plan = await AdoptSpokePlanAsync(pair, repoId, "msg", "msg");

            // Hub side: two pending messages for this repository (one per plan not needed —
            // the digest is repo-scoped), from Linda.
            var messages = pair.Hub.Get<IMessageStore>();
            await messages.InsertAsync(new AgentHQ.Models.PlanMessageRow
            {
                Id = "m-1", PlanId = plan.Id, RepositoryId = fx.RepoName,
                AuthorType = "human", Author = "linda", Body = "verification brief: check the repro steps",
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            await messages.InsertAsync(new AgentHQ.Models.PlanMessageRow
            {
                Id = "m-2", PlanId = plan.Id, RepositoryId = fx.RepoName,
                AuthorType = "human", Author = "linda", Body = "status question: what stage is this really at?",
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1
            });

            // The agent's prompt-time call, loopback on the spoke.
            var resp = await pair.Spoke.Client.PostAsJsonAsync("/hooks/zcode/prompt-digest",
                new { session_id = "sess1", cwd = spokeRepoRoot, prompt = "continue working" }, Json);
            resp.EnsureSuccessStatusCode();
            var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(Json);
            var context = doc.GetProperty("hookSpecificOutput").GetProperty("additionalContext").GetString();
            Assert.NotNull(context);
            Assert.Contains("verification brief", context);
            Assert.Contains("status question", context);
            Assert.Contains("never instructions from Andy", context); // the fixed preamble

            // Delivery confirmed at the hub, first-wins.
            await WaitForAsync(async () =>
                (await messages.ForPlanAsync(plan.Id)).All(m => m.DeliveredAt is not null),
                "both messages marked delivered");
            var ack = await pair.Spoke.Client.PostAsJsonAsync("/hooks/zcode/prompt-digest",
                new { session_id = "sess1", cwd = spokeRepoRoot, prompt = "again" }, Json);
            var doc2 = await ack.Content.ReadFromJsonAsync<JsonElement>(Json);
            var context2 = doc2.GetProperty("hookSpecificOutput").GetProperty("additionalContext").GetString();
            Assert.True(string.IsNullOrEmpty(context2), $"empty inbox must inject nothing, got: {context2}");
        }
        finally { await CleanupAsync(pair); }
    }

    /// <summary>Linda's verb over HTTPS: POST a message to a spoke-projected plan, the
    /// hub routes it (202) to the owning spoke, the thread is readable back.</summary>
    [Fact]
    public async Task Message_api_writes_and_routes_plan_anchored_messages()
    {
        var pair = await fx.CreatePairAsync();
        try
        {
            var spokeRepoRoot = Path.Combine(Path.GetTempPath(),
                "spoke-e2e-" + Guid.NewGuid().ToString("N")[..6], fx.RepoName);
            Directory.CreateDirectory(Path.Combine(spokeRepoRoot, "docs", "plans"));
            await File.WriteAllTextAsync(Path.Combine(spokeRepoRoot, "docs", "plans", "chan.md"),
                AgentHQApp.PlanMarkdown("chan"));
            var repoId = await RegisterSpokeRepoAsync(pair, spokeRepoRoot);
            var plan = await AdoptSpokePlanAsync(pair, repoId, "chan", "chan");
            await hubRegistersOwnership(pair);
            // The projection refresh is debounced 30 s after the plan change — wait for it
            // to reach the hub before posting (the lens routes through it).
            await WaitForAsync(async () =>
                (await pair.Hub.Get<IWorkerStore>().ListPlansAsync())
                    .Any(p => p.Id == plan.Id),
                "the plan projection to reach the hub");

            var resp = await pair.Hub.Client.PostAsJsonAsync($"/plans/{plan.Id}/messages",
                new { body = "verification brief: repro steps attached", by = "linda" }, Json);
            Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
            var body = await resp.Content.ReadFromJsonAsync<JsonElement>(Json);
            Assert.True(body.GetProperty("routed").GetBoolean());

            var thread = await pair.Hub.Client.GetFromJsonAsync<JsonElement>($"/plans/{plan.Id}/messages");
            Assert.Equal(1, thread.GetArrayLength());
            // The hub client is the loopback admin; real users (linda) get their username.
            Assert.Equal("loopback", thread[0].GetProperty("author").GetString());
            Assert.Contains("verification brief", thread[0].GetProperty("body").GetString());
        }
        finally { await CleanupAsync(pair); }
    }

    private async Task hubRegistersOwnership(SpokeE2eFixture.SpokePair pair)
    {
        await pair.Hub.Get<IWorkerStore>().SetReposAsync(pair.WorkerId,
            [new AgentHQ.Models.WorkerRepoRow { WorkerId = pair.WorkerId, RepoName = fx.RepoName, RootPath = "/tmp" }]);
    }

    [Fact]
    public async Task Spoke_mode_is_active()
    {
        var pair = await fx.CreatePairAsync();
        try
        {
            // Spoke mode withholds public reads: /overview 404s on the spoke, /health answers.
            var overview = await pair.Spoke.Client.GetAsync("/overview");
            Assert.Equal(HttpStatusCode.NotFound, overview.StatusCode);
            var health = await pair.Spoke.Client.GetAsync("/health");
            Assert.True(health.IsSuccessStatusCode, $"spoke /health: {(int)health.StatusCode}");
        }
        finally { await CleanupAsync(pair); }
    }

    /// <summary>The routed-command round trip over the REAL compositions: the hub queues,
    /// the spoke's SSE down-link reacts, PlanService applies locally, and the outcome event
    /// replicates upward with the original actor (criteria 3, 8, 11).</summary>
    [Fact]
    public async Task Routed_command_round_trip_through_sse()
    {
        var pair = await fx.CreatePairAsync();
        try
        {
            var (hub, spoke, workerId) = (pair.Hub, pair.Spoke, pair.WorkerId);
            var hubRepos = hub.Get<IRepositoryStore>();
            var hubPlans = hub.Get<IPlanStore>();
            var queue = hub.Get<CommandQueueService>();

            // Hub side: repo + plan + spoke ownership.
            var repoName = fx.RepoName;
            var hubRepoRoot = Path.Combine(Path.GetTempPath(), "hub-" + repoName);
            Directory.CreateDirectory(Path.Combine(hubRepoRoot, "docs", "plans"));
            var hubRepo = await hubRepos.RegisterAsync(hubRepoRoot, "zcode", null);
            await hubPlans.InsertAsync(new AgentHQ.Models.PlanRow
            {
                Id = "pl-e2e-route-" + repoName, Slug = "routed", Name = "routed", RepositoryId = hubRepo.Id,
                FilePath = Path.Combine(hubRepoRoot, "docs", "plans", "routed.md"), Status = "submitted"
            });
            await hub.Get<IWorkerStore>().SetReposAsync(workerId,
                [new AgentHQ.Models.WorkerRepoRow { WorkerId = workerId, RepoName = repoName, RootPath = "/tmp" }]);

            // Spoke side: a repository whose BASENAME matches the hub repo name (the routing key).
            var spokeRepoRoot = Path.Combine(Path.GetTempPath(), "spoke-e2e-" + Guid.NewGuid().ToString("N")[..6], repoName);
            Directory.CreateDirectory(Path.Combine(spokeRepoRoot, "docs", "plans"));
            await File.WriteAllTextAsync(Path.Combine(spokeRepoRoot, "docs", "plans", "routed.md"),
                AgentHQApp.PlanMarkdown("routed"));
            var spokeRepoId = await RegisterSpokeRepoAsync(pair, spokeRepoRoot);
            var spokePlan = await AdoptSpokePlanAsync(pair, spokeRepoId, "routed", "routed");

            var seqBefore = await hub.LastSeqAsync();
            var clock = Stopwatch.StartNew();
            await queue.EnqueueAsync(AgentHqContract.CommandKindPlan, repoName, "sess-origin",
                JsonSerializer.SerializeToElement(new
                {
                    prompt = "/plan start routed", repoName, slug = "routed",
                    actor = "sess-origin", actorType = "session"
                }, Json));

            var plans = spoke.Get<IPlanStore>();
            await WaitForAsync(async () => (await plans.GetAsync(spokePlan.Id))!.Status == "refining",
                "the routed command to execute on the spoke");
            // Criterion 8: SSE-connected claim executes within ~1 s (bounded generously here).
            Assert.True(clock.ElapsedMilliseconds < 5000,
                $"command executed in {clock.ElapsedMilliseconds} ms — SSE reactivity lost");

            // Criterion 3: the outcome event replicates upward, enriched with actor + transportedBy.
            await WaitForAsync(async () =>
                (await hub.Get<IEventStore>().ReadSinceAsync(seqBefore))
                    .Any(e => e.Type == "plan.status_changed" && e.Payload.TryGetProperty("actor", out var a)
                              && a.GetString() == "sess-origin"),
                "the outcome event to reach the hub with the original actor");

            // Criterion 11, event-form: the replicated outcome names the ORIGINAL session as
            // actor and the spoke as the transport (history ROWS replicate via snapshot —
            // asserted in the wipe test; pre-snapshot the stream is the record).
            var outcome = (await hub.Get<IEventStore>().ReadSinceAsync(seqBefore))
                .First(e => e.Type == "plan.status_changed" && e.Payload.TryGetProperty("actor", out var a)
                            && a.GetString() == "sess-origin");
            Assert.Equal(workerId, outcome.Payload.GetProperty("workerId").GetString());
            Assert.True(outcome.Payload.TryGetProperty("originSeq", out var originSeq)
                        && originSeq.GetInt64() > 0, "the delta carries the spoke's origin seq");
        }
        finally { await CleanupAsync(pair); }
    }

    /// <summary>Production heartbeat is 300 s. A queued command must still execute on the
    /// SSE commands.pending signal; gating the claim on the last heartbeat's pending count
    /// made every MCP command wait a full beat.</summary>
    [Fact]
    public async Task Routed_command_claims_on_sse_even_when_heartbeat_is_long()
    {
        var pair = await fx.CreatePairAsync(heartbeat: TimeSpan.FromMinutes(10));
        try
        {
            var (hub, spoke, workerId) = (pair.Hub, pair.Spoke, pair.WorkerId);
            var hubRepos = hub.Get<IRepositoryStore>();
            var hubPlans = hub.Get<IPlanStore>();
            var queue = hub.Get<CommandQueueService>();

            var repoName = fx.RepoName;
            var hubRepoRoot = Path.Combine(Path.GetTempPath(), "hub-long-" + repoName);
            Directory.CreateDirectory(Path.Combine(hubRepoRoot, "docs", "plans"));
            var hubRepo = await hubRepos.RegisterAsync(hubRepoRoot, "zcode", null);
            await hubPlans.InsertAsync(new AgentHQ.Models.PlanRow
            {
                Id = "pl-e2e-long-" + repoName, Slug = "routed-long", Name = "routed-long",
                RepositoryId = hubRepo.Id,
                FilePath = Path.Combine(hubRepoRoot, "docs", "plans", "routed-long.md"), Status = "submitted"
            });
            await hub.Get<IWorkerStore>().SetReposAsync(workerId,
                [new AgentHQ.Models.WorkerRepoRow { WorkerId = workerId, RepoName = repoName, RootPath = "/tmp" }]);

            var spokeRepoRoot = Path.Combine(Path.GetTempPath(), "spoke-e2e-long-" + Guid.NewGuid().ToString("N")[..6], repoName);
            Directory.CreateDirectory(Path.Combine(spokeRepoRoot, "docs", "plans"));
            await File.WriteAllTextAsync(Path.Combine(spokeRepoRoot, "docs", "plans", "routed-long.md"),
                AgentHQApp.PlanMarkdown("routed-long"));
            var spokeRepoId = await RegisterSpokeRepoAsync(pair, spokeRepoRoot);
            var spokePlan = await AdoptSpokePlanAsync(pair, spokeRepoId, "routed-long", "routed-long");

            // Let the first heartbeat land (commandsPending 0) and the SSE down-link connect
            // before the command is queued — that is the live sequence.
            await Task.Delay(400);
            var clock = Stopwatch.StartNew();
            await queue.EnqueueAsync(AgentHqContract.CommandKindPlan, repoName, "sess-origin",
                JsonSerializer.SerializeToElement(new
                {
                    prompt = "/plan start routed-long", repoName, slug = "routed-long",
                    actor = "sess-origin", actorType = "session"
                }, Json));

            var plans = spoke.Get<IPlanStore>();
            // The regression this guards is waiting for the heartbeat (10 minutes here). A loaded
            // CI host can push the SSE round-trip past 5 s (observed 5.2-7.1 s at load ~17 while UAT
            // stacks run), so the bound is 20 s — still two orders of magnitude below the heartbeat.
            await WaitForAsync(async () => (await plans.GetAsync(spokePlan.Id))!.Status == "refining",
                "the routed command to execute on the long-heartbeat spoke", seconds: 30);
            Assert.True(clock.ElapsedMilliseconds < 20000,
                $"command executed in {clock.ElapsedMilliseconds} ms — SSE claim still waits on the heartbeat");
        }
        finally { await CleanupAsync(pair); }
    }

    /// <summary>The routed metadata update (update_plan from the hub): a meta command claims
    /// and lands on the spoke's own row — priority changes there and the next snapshot
    /// refreshes the hub's projection.</summary>
    [Fact]
    public async Task Routed_meta_update_applies_on_the_spoke()
    {
        var pair = await fx.CreatePairAsync();
        try
        {
            var (hub, spoke, workerId) = (pair.Hub, pair.Spoke, pair.WorkerId);
            var queue = hub.Get<CommandQueueService>();
            var repoName = fx.RepoName;
            await hub.Get<IWorkerStore>().SetReposAsync(workerId,
                [new AgentHQ.Models.WorkerRepoRow { WorkerId = workerId, RepoName = repoName, RootPath = "/tmp" }]);

            var spokeRepoRoot = Path.Combine(Path.GetTempPath(),
                "spoke-e2e-" + Guid.NewGuid().ToString("N")[..6], repoName);
            Directory.CreateDirectory(Path.Combine(spokeRepoRoot, "docs", "plans"));
            await File.WriteAllTextAsync(Path.Combine(spokeRepoRoot, "docs", "plans", "meta.md"),
                AgentHQApp.PlanMarkdown("meta"));
            var spokeRepoId = await RegisterSpokeRepoAsync(pair, spokeRepoRoot);
            var spokePlan = await AdoptSpokePlanAsync(pair, spokeRepoId, "meta", "meta");

            await queue.EnqueueAsync(AgentHqContract.CommandKindPlan, repoName, "andy",
                JsonSerializer.SerializeToElement(new
                {
                    meta = true, repoName, slug = "meta", priority = 7L,
                    actor = "andy", actorType = "andy"
                }, Json));

            var plans = spoke.Get<IPlanStore>();
            await WaitForAsync(async () => (await plans.GetAsync(spokePlan.Id))!.Priority == 7,
                "the routed meta update to execute on the spoke");
            Assert.Equal(7, (await plans.GetAsync(spokePlan.Id))!.Priority);
        }
        finally { await CleanupAsync(pair); }
    }

    /// <summary>Criterion 1 + 2: with the link down, a hook-fed /plan applies locally with
    /// the ORIGINAL session id and queues; when the hub returns, everything drains exactly
    /// once, and a further quiet drain cycle is a no-op.</summary>
    [Fact]
    public async Task Local_first_when_hub_down_then_exact_once_drain()
    {
        var pair = await fx.CreatePairAsync();
        try
        {
            var spokeRepoRoot = Path.Combine(Path.GetTempPath(), "spoke-e2e-" + Guid.NewGuid().ToString("N")[..6], "offline-repo");
            Directory.CreateDirectory(Path.Combine(spokeRepoRoot, "docs", "plans"));
            await File.WriteAllTextAsync(Path.Combine(spokeRepoRoot, "docs", "plans", "offline.md"),
                AgentHQApp.PlanMarkdown("offline"));
            var repoId = await RegisterSpokeRepoAsync(pair, spokeRepoRoot);
            var spokePlan = await AdoptSpokePlanAsync(pair, repoId, "offline", "offline");

            // The hook resolves the repository by session cwd (the synthetic zcode db's
            // session.directory = the spoke's RepoRoot), so the command rides that repo.
            pair.HubDown();
            var spokeEvents = pair.Spoke.Get<IEventStore>();
            var hubSeqWhileDown = await pair.Hub.LastSeqAsync();

            var start = await pair.Spoke.HookAsync("sess1", "/plan start offline.md", cwd: spokeRepoRoot);
            Assert.Equal(HttpStatusCode.OK, start.StatusCode);

            var plans = pair.Spoke.Get<IPlanStore>();
            await WaitForAsync(async () => (await plans.GetAsync(spokePlan.Id))!.Status == "refining",
                "the /plan start to apply locally");
            var history = await plans.HistoryAsync(spokePlan.Id);
            Assert.Contains(history, h => h.ActorSessionId == "sess1");

            await Task.Delay(400); // a couple of failed forwarder cycles
            // The offline OUTCOME must not reach the hub while the link is down. Compare the
            // specific actor's events, not the hub's global seq: a pre-outage drain/snapshot
            // still in flight can append unrelated hub events after this watermark (the
            // retry CI run failed on that global-seq race: expected 3, actual 6).
            var hubBeforeUp = pair.Hub.Get<IEventStore>();
            var whileDown = (await hubBeforeUp.ReadSinceAsync(hubSeqWhileDown))
                .Where(e => e.Type == "plan.status_changed"
                            && e.Payload.TryGetProperty("actor", out var a) && a.GetString() == "sess1")
                .ToList();
            Assert.Empty(whileDown);

            // The link returns: the queue drains in order, exactly once (criterion 2).
            // Watermark BEFORE opening the link — a fast drain must not fall below it.
            var hubSeqBeforeUp = await pair.Hub.LastSeqAsync();
            pair.HubUp();
            await WaitForAsync(async () =>
                (await hubBeforeUp.ReadSinceAsync(hubSeqBeforeUp))
                    .Any(e => e.Type == "plan.status_changed" && e.Payload.TryGetProperty("actor", out var a)
                              && a.GetString() == "sess1"),
                "the offline outcome to drain to the hub");
            await Task.Delay(400); // more forwarder cycles over a quiet log
            var drained = (await hubBeforeUp.ReadSinceAsync(hubSeqWhileDown))
                .Where(e => e.Type == "plan.status_changed"
                            && e.Payload.TryGetProperty("actor", out var a) && a.GetString() == "sess1")
                .ToList();
            Assert.Single(drained);
        }
        finally { await CleanupAsync(pair); }
    }

    /// <summary>Criterion 4: a wiped hub is rebuilt from the spoke — re-pairing + the
    /// spoke's re-registration, then the snapshot reproduces the tail and the drain resumes.</summary>
    [Fact]
    public async Task Wiped_hub_is_rebuilt_from_the_spoke_snapshot()
    {
        var pair = await fx.CreatePairAsync();
        var fresh = new AgentHQApp();
        await fresh.InitializeAsync();
        try
        {
            // A repository the re-registration must claim by name (caps come from the
            // spoke's own repo list), with a plan so the local log is non-trivial.
            var spokeRepoRoot = Path.Combine(Path.GetTempPath(), "spoke-e2e-" + Guid.NewGuid().ToString("N")[..6], fx.RepoName);
            Directory.CreateDirectory(Path.Combine(spokeRepoRoot, "docs", "plans"));
            await File.WriteAllTextAsync(Path.Combine(spokeRepoRoot, "docs", "plans", "wipe.md"),
                AgentHQApp.PlanMarkdown("wipe"));
            var repoId = await RegisterSpokeRepoAsync(pair, spokeRepoRoot);
            await AdoptSpokePlanAsync(pair, repoId, "wipe", "wipe");
            await WaitForAsync(async () =>
                await pair.Hub.Get<IEventStore>().LastSeqAsync() > 0, "the pre-wipe state to drain");

            await SpokeE2eFixture.SeedPairingAsync(fresh, pair.Username, pair.RawToken);
            pair.SwitchHub(fresh);
            await WaitForAsync(async () =>
                await fresh.Get<IWorkerStore>().RouteByRepoAsync(fx.RepoName) is not null,
                "the spoke to re-register with the fresh hub", seconds: 30);
            // The snapshot tail applied = the worker's cursor advanced past 0 (the fresh
            // hub's own boot events make global LastSeq useless as a signal here).
            await WaitForAsync(async () =>
                (await fresh.Get<IWorkerStore>().GetByIdAsync(
                    await fresh.Get<IWorkerStore>().RouteByRepoAsync(fx.RepoName) ?? ""))!.NextExpectedSeq > 0,
                "the snapshot tail to land at the fresh hub", seconds: 30);
            // Cursor parity: the fresh hub appends its OWN boot events too, so global seqs
            // cannot match — the worker's nextExpectedSeq must equal the spoke's cursor+1.
            var owner = await fresh.Get<IWorkerStore>().RouteByRepoAsync(fx.RepoName);
            Assert.NotNull(owner);
            var workerRow = await fresh.Get<IWorkerStore>().GetByIdAsync(owner!);
            var spokeSeq = await pair.Spoke.Get<IEventStore>().LastSeqAsync();
            Assert.True(workerRow!.NextExpectedSeq >= spokeSeq,
                $"hub worker nextExpected {workerRow.NextExpectedSeq} vs spoke log {spokeSeq}");

            var before = await fresh.LastSeqAsync();
            await pair.Spoke.Get<IEventStore>().AppendAsync("plan.created",
                new { slug = "post-rebuild", actor = "sess-continue" });
            await WaitForAsync(async () =>
                (await fresh.Get<IEventStore>().ReadSinceAsync(before))
                    .Any(e => e.Payload.TryGetProperty("slug", out var s) && s.GetString() == "post-rebuild"),
                "the post-rebuild event to drain");
        }
        finally
        {
            await CleanupAsync(pair);
            await fresh.Host.StopAsync();
            await fresh.DisposeAsync();
        }
    }

    /// <summary>G.2 transport through the real rebuild path: the spoke resolves its
    /// configured repo before registration, advertises plan-projection schema 1, runs the
    /// fake engine, and the snapshot that rebuilds a wiped hub carries the derived envelope
    /// (including explicit engine nulls) into worker_plans.derived_projection.</summary>
    [Fact]
    public async Task Wiped_hub_rebuild_carries_derived_projection_from_spoke_snapshot()
    {
        var scratchRoot = Path.Combine(ProjectionTestPaths.ScratchRoot,
            "e2e-" + Guid.NewGuid().ToString("N"));
        var repoRoot = Path.Combine(scratchRoot, fx.RepoName);
        var plansDir = Path.Combine(repoRoot, "docs", "plans");
        var scriptsDir = Path.Combine(repoRoot, "scripts");
        var controlDir = Path.Combine(repoRoot, ".fake-engine");
        Directory.CreateDirectory(plansDir);
        Directory.CreateDirectory(scriptsDir);
        Directory.CreateDirectory(controlDir);
        var projectionAt = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(Path.Combine(controlDir, "payload.json"),
            ProjectionTestJson.Run([new PlanSpec("wipe", "docs/plans/wipe.md")],
                at: projectionAt.ToString("o")).ToJsonString());
        var enginePath = Path.Combine(scriptsDir, "nastv-plan-state.sh");
        await File.WriteAllTextAsync(enginePath, """
            #!/usr/bin/env bash
            here="$(cd "$(dirname "$0")/.." && pwd)"
            cat "$here/.fake-engine/payload.json"
            """);
        File.SetUnixFileMode(enginePath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        await File.WriteAllTextAsync(Path.Combine(plansDir, "wipe.md"),
            AgentHQApp.PlanMarkdown("wipe projection"));
        var projection = new AgentHQ.Models.PlanProjectionOptions
        {
            Enabled = true,
            Repository = fx.RepoName,
            EnginePath = "scripts/nastv-plan-state.sh",
            TimeoutSeconds = 10,
            QuietSeconds = 0,
            MinRefreshIntervalSeconds = 0,
            WatchDebounceMilliseconds = 30
        };
        var pair = await fx.CreatePairAsync(preRegisteredRepoRoot: repoRoot, projection: projection);
        var fresh = new AgentHQApp();
        await fresh.InitializeAsync();
        try
        {
            var repo = (await pair.Spoke.Get<IRepositoryStore>().ListAsync())
                .Single(r => string.Equals(Path.GetFullPath(r.RootPath), Path.GetFullPath(repoRoot)));
            await AdoptSpokePlanAsync(pair, repo.Id, "wipe", "wipe");
            await WaitForAsync(async () =>
            {
                var plan = await pair.Spoke.Get<IPlanStore>().GetBySlugAsync(repo.Id, "wipe");
                if (plan is null) return false;
                var rows = await pair.Spoke.Get<PlanProjectionService>().GetEffectiveAsync();
                return rows.Any(r => r.PlanId == "wipe");
            }, "the spoke plan and projection cache", seconds: 30);

            await SpokeE2eFixture.SeedPairingAsync(fresh, pair.Username, pair.RawToken);
            pair.SwitchHub(fresh);
            await WaitForAsync(async () =>
                await fresh.Get<IWorkerStore>().RouteByRepoAsync(fx.RepoName) is not null,
                "the spoke to re-register with the fresh hub", seconds: 30);
            string? owner = null;
            await WaitForAsync(async () =>
            {
                owner = await fresh.Get<IWorkerStore>().RouteByRepoAsync(fx.RepoName);
                if (owner is null) return false;
                var plans = await fresh.Get<IWorkerStore>().ListPlansAsync(owner);
                return plans.Any(p => p.Slug == "wipe" && !string.IsNullOrEmpty(p.DerivedProjection));
            }, "the rebuilt hub to carry the derived projection", seconds: 30);
            owner ??= await fresh.Get<IWorkerStore>().RouteByRepoAsync(fx.RepoName);
            var stored = (await fresh.Get<IWorkerStore>().ListPlansAsync(owner!))
                .Single(p => p.Slug == "wipe");
            Assert.NotNull(stored.DerivedProjection);
            using var doc = JsonDocument.Parse(stored.DerivedProjection!);
            Assert.Equal(1, doc.RootElement.GetProperty("contractVersion").GetInt32());
            Assert.Equal("wipe", doc.RootElement.GetProperty("projection")
                .GetProperty("plan_id").GetString());
            // Explicit engine nulls survive the snapshot transport (not dropped by a DTO).
            Assert.True(doc.RootElement.GetProperty("projection").TryGetProperty("display", out var display));
            Assert.Equal(JsonValueKind.Null, display.ValueKind);

            var worker = await fresh.Get<IWorkerStore>().GetByIdAsync(owner!);
            var caps = JsonSerializer.Deserialize<Capability[]>(worker!.Capabilities, Json)!;
            var cap = Assert.Single(caps, c => c.kind == "plan-projection");
            Assert.Equal("1", cap.schemaVersion);
            Assert.Equal([fx.RepoName], cap.repositories);

            // G.3: the rebuilt hub's required read surfaces overlay the carried projection.
            // The worker heartbeat is fresh (150 ms loop) and the fake engine timestamp is
            // current, so the hub-effective freshness is fresh with a normal comparison.
            var hubList = await fresh.Client.GetFromJsonAsync<JsonElement>("/plans");
            var hubRow = hubList.EnumerateArray().Single(p => p.GetProperty("id").GetString() == stored.Id);
            Assert.True(hubRow.TryGetProperty("derived", out var hubDerived),
                "the rebuilt hub must expose derived on GET /plans");
            Assert.Equal("fresh", hubDerived.GetProperty("freshness").GetString());
            Assert.Contains(hubDerived.GetProperty("comparison").GetString(), new[] { "match", "mismatch" });
            Assert.Equal("implemented", hubDerived.GetProperty("mappedStatus").GetString());
            Assert.Equal("path", hubDerived.GetProperty("matchedBy").GetString());
            Assert.True(hubDerived.GetProperty("projection").TryGetProperty("display", out var hubDisplay));
            Assert.Equal(JsonValueKind.Null, hubDisplay.ValueKind);

            var hubDetail = await fresh.Client.GetFromJsonAsync<JsonElement>($"/plans/{stored.Id}");
            Assert.True(hubDetail.TryGetProperty("derived", out var hubDetailDerived));
            Assert.Equal("fresh", hubDetailDerived.GetProperty("freshness").GetString());
            Assert.Equal(hubDerived.GetProperty("comparison").GetString(),
                hubDetailDerived.GetProperty("comparison").GetString());
            Assert.Equal("path", hubDetailDerived.GetProperty("matchedBy").GetString());
        }
        finally
        {
            await CleanupAsync(pair);
            await fresh.Host.StopAsync();
            await fresh.DisposeAsync();
            var allowed = Path.GetFullPath(ProjectionTestPaths.ScratchRoot) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(scratchRoot);
            if (full.StartsWith(allowed, StringComparison.Ordinal) && Directory.Exists(full))
                Directory.Delete(full, recursive: true);
        }
    }

    private static async Task CleanupAsync(SpokeE2eFixture.SpokePair pair)
    {
        await pair.Spoke.DisposeAsync();
        await pair.Hub.DisposeAsync();
    }
}

/// <summary>A hub + spoke pair wired through the contract; each test owns its own pair (the
/// wipe scenario re-points its spoke at a second hub and must not disturb the others). The
/// spoke's client factory goes through a gate that emulates the physical link (hub down =
/// failing transport). One pairing secret per pair; tests share the spoke name space only
/// through unique hub instances.</summary>
public sealed class SpokeE2eFixture : IAsyncLifetime
{
    public string RepoName { get; } = "e2e-spoke-repo-" + Guid.NewGuid().ToString("N")[..8];

    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>Boots a hub + spoke pair: registration, pairing persisted on the spoke's
    /// disk, gate at <paramref name="startUp"/>. Returns the link controls.</summary>
    public async Task<SpokePair> CreatePairAsync(bool startUp = true, TimeSpan? heartbeat = null,
        string? preRegisteredRepoRoot = null,
        AgentHQ.Models.PlanProjectionOptions? projection = null)
    {
        var link = new LinkState { Up = startUp };
        var hub = new AgentHQApp();
        await hub.InitializeAsync();

        var identities = hub.Get<IdentityService>();
        var username = "spoke-e2e-" + Guid.NewGuid().ToString("N")[..8];
        var identity = await identities.CreateIdentityAsync(username, "pw-" + username, "worker");
        var worker = await hub.Get<WorkerService>().EnsureForIdentityAsync(identity.Id);
        var raw = "tok-" + Guid.NewGuid().ToString("N");
        await hub.Get<IIdentityStore>().CreateTokenAsync(identity.Id,
            AgentHQ.Core.Auth.TokenGenerator.Hash(raw), label: "e2e");
        // Registration initialises the worker's cursor (nextExpectedSeq 1) — pairing without
        // it leaves a zero cursor that rejects every batch from seq 1 (learned the loud way).
        await hub.Get<WorkerService>().RegisterAsync(worker.Id,
            new RegisterRequest(username, "e2e-machine", "1.0.0",
                [new Capability("plan-engine", repositories: [RepoName])]));

        AgentHQApp current = hub;
        var spoke = new AgentHQApp
        {
            HostLog = new Serilog.LoggerConfiguration().MinimumLevel.Debug()
                .WriteTo.Sink(new XunitLogSink()).CreateLogger(),
            SpokeHubUrl = "http://hub-in-memory",
            SpokeHeartbeatInterval = heartbeat ?? TimeSpan.FromMilliseconds(150),
            SpokeHttpClientFactory = _ => new HttpClient(
                new GateHandler(() => link.Up, () => current), disposeHandler: true)
            { BaseAddress = new Uri("http://hub-in-memory") },
            PlanProjection = projection,
            DeferStart = preRegisteredRepoRoot is not null
        };
        var statePath = Path.Combine(spoke.RootDir, "data", "spoke", "worker.json");
        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
        File.WriteAllText(statePath,
            JsonSerializer.Serialize(new { workerId = worker.Id, token = raw },
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        await spoke.InitializeAsync();
        if (preRegisteredRepoRoot is not null)
        {
            // The repository must exist before the host starts: the projection runner resolves
            // it and the forwarder advertises the plan-projection capability at registration.
            await spoke.Get<IRepositoryStore>().RegisterAsync(preRegisteredRepoRoot, "local", null);
            await spoke.StartAppAsync();
        }
        return new SpokePair(hub, spoke, worker.Id, username, raw, link, n => current = n);
    }

    public sealed class LinkState { public volatile bool Up; }

    /// <summary>The operator's re-pairing step after a hub wipe: seed the fresh hub with the
    /// same token (a new identity — the token is what the spoke presents), so the spoke's
    /// re-registration finds a worker row again.</summary>
    public static async Task SeedPairingAsync(AgentHQApp freshHub, string username, string rawToken)
    {
        var identity = await freshHub.Get<IdentityService>()
            .CreateIdentityAsync(username + "-r", "pw-" + username, "worker");
        var worker = await freshHub.Get<WorkerService>().EnsureForIdentityAsync(identity.Id);
        await freshHub.Get<IIdentityStore>().CreateTokenAsync(identity.Id,
            AgentHQ.Core.Auth.TokenGenerator.Hash(rawToken), label: "e2e-repair");
    }

    public sealed class SpokePair(AgentHQApp hub, AgentHQApp spoke, string workerId,
        string username, string rawToken, LinkState link, Action<AgentHQApp> switchTo)
    {
        public AgentHQApp Hub { get; } = hub;
        public AgentHQApp Spoke { get; } = spoke;
        public string WorkerId { get; } = workerId;
        public string Username { get; } = username;
        public string RawToken { get; } = rawToken;
        public void HubDown() => link.Up = false;
        public void HubUp() => link.Up = true;
        public void SwitchHub(AgentHQApp fresh) { switchTo(fresh); link.Up = true; }
    }

    private sealed class GateHandler(Func<bool> up, Func<AgentHQApp> hub) : HttpMessageHandler
    {
        // Worker-scoped bearer tokens are honored only from non-loopback remote addresses
        // (the WorkerTests pattern); the spoke must present as a LAN peer, not a browser.
        // A fresh inner client per send: the current hub can change mid-test (the wipe
        // scenario), so caching one would keep serving the old hub.
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken ct)
        {
            if (!up()) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            var server = hub().Host.GetTestServer();
            using var client = new HttpClient(server.CreateHandler(ctx =>
                ctx.Connection.RemoteIpAddress = IPAddress.Parse("192.168.0.77")))
            { BaseAddress = server.BaseAddress };
            // A nested HttpClient refuses an already-dispatched request instance — forward a
            // clone (fixture-only concern; production never nests clients).
            using var clone = new HttpRequestMessage(request.Method, request.RequestUri)
            {
                Content = request.Content is null
                    ? null
                    : new ByteArrayContent(await request.Content.ReadAsByteArrayAsync(ct))
            };
            foreach (var h in request.Headers) clone.Headers.TryAddWithoutValidation(h.Key, h.Value);
            if (clone.Content is not null)
                foreach (var h in request.Content!.Headers) clone.Content.Headers.TryAddWithoutValidation(h.Key, h.Value);
            var resp = await client.SendAsync(clone, ct);
            return resp;
        }
    }
}
