using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// Contract between the web UI (wwwroot) and the API: the assets are served, and every field
/// the UI reads is present with the expected casing. UI breakage is caught here, server-side.
/// </summary>
public class WebUiContractTests(AgentHQApp app) : IClassFixture<AgentHQApp>
{
    [Fact]
    public async Task ServesAppShellAndAssets()
    {
        var root = await app.Client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, root.StatusCode);
        Assert.Equal("text/html", root.Content.Headers.ContentType?.MediaType);
        Assert.Contains("app.js", await root.Content.ReadAsStringAsync());

        foreach (var (path, type) in new[]
                 {
                     ("/app.js", "text/javascript"),
                     ("/ui.css", "text/css"),
                     ("/index.html", "text/html")
                 })
        {
            var res = await app.Client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.StartsWith(type, res.Content.Headers.ContentType?.MediaType);
        }
    }

    [Fact]
    public async Task AppJsWiresEverySubmitHandler()
    {
        // Regression 2026-11-21: submitPlan and registerRepo were defined but never wired, so the
        // dashboard's Submit plan and Repositories dialogs silently did nothing (demo seed masked it).
        var appJs = await app.Client.GetStringAsync("/app.js");
        Assert.Contains("$(\"#submit-form\").addEventListener(\"submit\", submitPlan)", appJs);
        Assert.Contains("$(\"#repo-form\").addEventListener(\"submit\", registerRepo)", appJs);
    }

    [Fact]
    public async Task ActivityFeedDescribeMarksPlanReconciledAsHousekeeping()
    {
        var js = await app.Client.GetStringAsync("/app.js");
        Assert.Contains("else if (type === \"plan.reconciled\")", js);
        Assert.Contains("[housekeeping] ${p.slug || p.name || p.planId}: ${p.reason || \"reconciled\"}", js);
    }

    [Fact]
    public async Task AssetsMakeNoExternalRequests()
    {
        foreach (var path in new[] { "/", "/app.js", "/ui.css" })
        {
            var text = await app.Client.GetStringAsync(path);
            Assert.DoesNotContain("http://", text.Replace("http://127.0.0.1", ""));
            Assert.DoesNotContain("https://", text);
        }
    }

    [Fact]
    public async Task UiEndpointsReturnTheFieldsTheUiReads()
    {
        var repoId = await app.RegisterRepositoryAsync();
        var created = await app.SubmitPlanAsync("Ui contract", AgentHQApp.PlanMarkdown());
        var id = created.GetProperty("id").GetString()!;

        // POST /plans → { id, slug, status, warnings }
        Assert.True(created.TryGetProperty("slug", out _));
        Assert.True(created.TryGetProperty("warnings", out _));

        // GET /plans (table rows)
        var plans = await app.Client.GetFromJsonAsync<JsonElement>("/plans");
        var row = plans.EnumerateArray().Single(p => p.GetProperty("id").GetString() == id);
        foreach (var field in new[] { "name", "slug", "title", "summary", "description", "status", "priority", "blocked", "progress", "updated", "dependsOn", "unblocks", "supersedes", "supersededBy" })
            Assert.True(row.TryGetProperty(field, out _), $"plans[].{field}");
        Assert.True(row.GetProperty("progress").TryGetProperty("checkedCount", out _));
        Assert.True(row.GetProperty("progress").TryGetProperty("total", out _));

        // GET /plans/{id} (drawer)
        var detail = await app.GetPlanAsync(id);
        foreach (var field in new[] { "description", "title", "summary", "history", "dependencies", "dependsOn", "unblocks", "supersedes", "supersededBy", "writeups", "version", "repositoryId" })
            Assert.True(detail.TryGetProperty(field, out _), $"plan.{field}");

        // GET /repositories, /sessions, /health, /events?sinceSeq
        var repos = await app.Client.GetFromJsonAsync<JsonElement>("/repositories");
        Assert.True(repos.EnumerateArray().Any(r => r.GetProperty("id").GetString() == repoId));
        var sessions = await app.Client.GetFromJsonAsync<JsonElement>("/sessions");
        var session = sessions.EnumerateArray().First();
        foreach (var field in new[] { "id", "title", "status", "timeUpdated" })
            Assert.True(session.TryGetProperty(field, out _), $"sessions[].{field}");
        var health = await app.Client.GetFromJsonAsync<JsonElement>("/health");
        Assert.True(health.TryGetProperty("providerSchema", out _));
        var events = await app.Client.GetFromJsonAsync<JsonElement>("/events?sinceSeq=0");
        Assert.True(events.TryGetProperty("lastSeq", out _));
        var evt = events.GetProperty("events").EnumerateArray().Last();
        foreach (var field in new[] { "seq", "type", "payload", "at" })
            Assert.True(evt.TryGetProperty(field, out _), $"events[].{field}");
    }

    [Fact]
    public async Task UiCommandRouteRecordsPlanCommandsWithAttribution()
    {
        // The UI's transport for every action: POST /plans/{id}/commands {command, note, by}.
        await app.RegisterRepositoryAsync();
        var created = await app.SubmitPlanAsync("Ui command", AgentHQApp.PlanMarkdown());
        var id = created.GetProperty("id").GetString()!;

        var start = await app.Client.PostAsJsonAsync($"/plans/{id}/commands",
            new { command = "start", note = "", by = "andy" });
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var block = await app.Client.PostAsJsonAsync($"/plans/{id}/commands",
            new { command = "block", note = "waiting on credentials", by = "andy" });
        Assert.Equal(HttpStatusCode.OK, block.StatusCode);
        Assert.True((await block.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("blocked").GetBoolean());

        var detail = await app.GetPlanAsync(id);
        Assert.Equal("refining", detail.GetProperty("status").GetString());   // block never moves status
        var rows = detail.GetProperty("history").EnumerateArray().ToList();
        // The block/unblock path records its own history row (command block/unblock, same
        // from/to status, harness actorHarness); the lifecycle row remains "/plan start".
        var blockRow = rows.Last();
        Assert.Equal("block", blockRow.GetProperty("command").GetString());
        Assert.Equal("andy", blockRow.GetProperty("actorType").GetString());
        Assert.Equal("waiting on credentials", blockRow.GetProperty("note").GetString());
        var startRow = rows.Last(r => r.GetProperty("command").GetString() == "/plan start");
        Assert.Equal("andy", startRow.GetProperty("actorType").GetString());

        // Commands follow the same rules as the hook feed: an illegal move is refused.
        var illegal = await app.Client.PostAsJsonAsync($"/plans/{id}/commands",
            new { command = "pass", note = "", by = "andy" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, illegal.StatusCode);

        var unblock = await app.Client.PatchAsJsonAsync($"/plans/{id}/status",
            new { blocked = false, note = "credentials provided", by = "andy" });
        Assert.Equal(HttpStatusCode.OK, unblock.StatusCode);
        Assert.False((await app.GetPlanAsync(id)).GetProperty("blocked").GetBoolean());
    }

    [Fact]
    public async Task ActionPathUsedByTheUiRecordsHistoryAndEvent()
    {
        // The UI drives transitions with PATCH /plans/{id}/status (actor "andy").
        await app.RegisterRepositoryAsync();
        var created = await app.SubmitPlanAsync("Ui action", AgentHQApp.PlanMarkdown());
        var id = created.GetProperty("id").GetString()!;
        var seq = await app.LastSeqAsync();

        var resp = await app.Client.PatchAsJsonAsync($"/plans/{id}/status",
            new { status = "deferred", by = "andy", note = "from the ui" });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var detail = await app.GetPlanAsync(id);
        Assert.Equal("deferred", detail.GetProperty("status").GetString());
        var last = detail.GetProperty("history").EnumerateArray().Last();
        Assert.Equal("andy", last.GetProperty("actorType").GetString());
        Assert.Equal("from the ui", last.GetProperty("note").GetString());
        await app.WaitForEventAsync("plan.status_changed", seq);
    }

    [Fact]
    public async Task UnknownEventTypeIsSerializedGenericallyForTheActivityPanel()
    {
        // V2 will add event types; the UI renders unknown ones from type + payload.
        var evt = await app.Get<Infrastructure.Events.IEventStore>()
            .AppendAsync("conversation.message", new { from = "openclaw", text = "hello" });
        var poll = await app.Client.GetFromJsonAsync<JsonElement>($"/events?sinceSeq={evt.Seq - 1}");
        var row = poll.GetProperty("events").EnumerateArray().Last();
        Assert.Equal("conversation.message", row.GetProperty("type").GetString());
        Assert.Equal("hello", row.GetProperty("payload").GetProperty("text").GetString());
    }

    [Fact]
    public async Task SpokesPageFieldsAndApproveRouteAreTheOnesTheUiReads()
    {
        // The Spokes dialog (part 3): presence rendering + the pairing approve action.
        var appJs = await app.Client.GetStringAsync("/app.js");
        // The approve call is the browser-side half of the device flow (rule 10), and it must
        // carry the contract header like every /workers/ call.
        Assert.Contains("/workers/pairing/${encodeURIComponent(nonce)}/approve", appJs);
        Assert.Contains("\"X-AgentHQ-Contract\": \"1\"", appJs);
        Assert.Contains("$(\"#spokes-form\").addEventListener(\"submit\", approvePairing)", appJs);
        Assert.Contains("$(\"#btn-create-pairing\").addEventListener(\"click\", createPairing)", appJs);

        // GET /workers returns every field the dialog reads.
        var res = await app.Client.GetFromJsonAsync<JsonElement>("/workers");
        Assert.True(res.TryGetProperty("workers", out var workers));
        Assert.True(workers.ValueKind == JsonValueKind.Array);
        var indexHtml = await app.Client.GetStringAsync("/index.html");
        foreach (var id in new[] { "btn-spokes", "spokes-list", "spoke-name", "pairing-hint",
                     "btn-create-pairing", "btn-approve-pairing" })
            Assert.Contains(id, indexHtml);
    }

    /// <summary>Regression (Linda, 2026-12-12): the drawer tab click handler predated the
    /// Messages tab and silently rendered blank. Every drawer tab must have a pane the
    /// app knows how to show — and the pane list must include all three.</summary>
    [Fact]
    public async Task DrawerTabsHavePanesAndAppKnowsMessages()
    {
        var html = await app.Client.GetStringAsync("/index.html");
        var js = await app.Client.GetStringAsync("/app.js");
        foreach (var tab in new[] { "content", "history", "messages", "evidence" })
        {
            Assert.Contains($"data-tab=\"{tab}\"", html);
            Assert.Contains($"d-{tab}", html);
        }
        Assert.Contains("showTab", js);
        Assert.Contains("renderMessages", js);
        Assert.Contains("renderEvidence", js);
        Assert.Contains("d-messages", js);
        Assert.Contains("d-evidence", js);
    }

    /// <summary>Activity-dashboard V5: the Board view's toggle, lanes, attention strip and
    /// live-update wiring are present in the no-build shell. The SSE behaviour is pinned by
    /// the app.js wiring strings below (patch progress on plan.updated, refetch on structural
    /// events and after a reconnect gap, cards opening the existing fly-out).</summary>
    [Fact]
    public async Task BoardViewHasToggleLanesAndLiveUpdateWiring()
    {
        var html = await app.Client.GetStringAsync("/index.html");
        var js = await app.Client.GetStringAsync("/app.js");
        foreach (var id in new[]
                 {
                     "btn-view-table", "btn-view-board", "board-view", "board-summary", "attention-strip",
                     "lane-in-progress", "lane-queued", "lane-verification", "lane-recently-finished",
                     "cards-in-progress", "cards-queued", "cards-verification", "cards-recently-finished",
                     "count-in-progress", "count-queued", "count-verification", "count-recently-finished"
                 })
            Assert.Contains($"id=\"{id}\"", html);

        // Toggle wiring and the one snapshot call (no hand-derived buckets or external URLs).
        Assert.Contains("$(\"#btn-view-table\").addEventListener(\"click\", () => setView(\"table\"))", js);
        Assert.Contains("$(\"#btn-view-board\").addEventListener(\"click\", () => setView(\"board\"))", js);
        Assert.Contains("api(\"/dashboard\")", js);
        Assert.Contains("function renderBoard", js);
        Assert.Contains("function scheduleBoardRefresh", js);
        Assert.Contains("function patchBoardProgress", js);
        // plan.updated patches progress in place; structural events refetch the snapshot.
        Assert.Contains("patchBoardProgress(p.planId, p.progress, p.version)", js);
        Assert.Contains("scheduleBoardRefresh();", js);
        // A reconnect gap refetches rather than leaving stale lanes.
        Assert.Contains("if (wasDown) scheduleBoardRefresh();", js);
        // Cards open the existing fly-out.
        Assert.Contains("openPlan(item.id)", js);
    }

    /// <summary>dashboard-reliability steps 6–7: the board comes first, the Build panel is a
    /// collapsed persistent summary, lists are capped, build events are hidden from the
    /// Activity feed behind a toggle, and all three build types are known to the stream.</summary>
    [Fact]
    public async Task BuildPanelIsCollapsedBelowTheBoardAndBuildActivityIsHiddenByDefault()
    {
        var html = await app.Client.GetStringAsync("/index.html");
        var js = await app.Client.GetStringAsync("/app.js");

        // The plan board is the first thing on load; the Build panel follows it, collapsed.
        var boardAt = html.IndexOf("<section id=\"board\"", StringComparison.Ordinal);
        var buildAt = html.IndexOf("<section id=\"build-panel\"", StringComparison.Ordinal);
        Assert.True(boardAt >= 0 && buildAt > boardAt,
            "the plan board must precede the Build panel (board visible on load without a click)");
        Assert.Contains("id=\"build-panel\" class=\"build-panel collapsed\"", html);
        Assert.Contains("id=\"build-summary\"", html);
        Assert.Contains("id=\"btn-build-problems-all\"", html);
        Assert.Contains("id=\"show-build-activity\"", html);
        Assert.Contains("Show build activity", html);
        Assert.Contains("id=\"activity-breakdown\"", html);

        // Collapse choice persists; lists are capped client-side while counts stay server-side.
        Assert.Contains("localStorage.getItem(BUILD_PANEL_KEY)", js);
        Assert.Contains("localStorage.setItem(BUILD_PANEL_KEY", js);
        Assert.Contains("restoreBuildPanel();", js);
        Assert.Contains("problems.slice(0, 5)", js);
        Assert.Contains("recent.slice(0, 10)", js);
        Assert.Contains("problemShowAll", js);

        // Build events are hidden by default behind the toggle, excluded from the breakdown,
        // and known to the event stream (so the unknown-type scanner no longer re-applies them).
        Assert.Contains("if (!state.showBuildActivity && isBuildEvent(evt)) return;", js);
        Assert.Contains("renderActivityBreakdown", js);
        Assert.Contains("showBuildActivity", js);
        foreach (var t in new[] { "build.snapshot", "build.step", "build.problem" })
            Assert.Contains($"\"{t}\"", js);
        // Known types must be in KNOWN_EVENTS (named listeners), not left to the unknown scan.
        var knownStart = js.IndexOf("const KNOWN_EVENTS = [", StringComparison.Ordinal);
        Assert.True(knownStart >= 0);
        var knownBlock = js.Substring(knownStart, js.IndexOf("];", knownStart, StringComparison.Ordinal) - knownStart);
        foreach (var t in new[] { "build.snapshot", "build.step", "build.problem" })
            Assert.Contains($"\"{t}\"", knownBlock);
    }

    /// <summary>Activity-dashboard V5: every field the board renderer reads is present in
    /// the GET /dashboard response (camelCase), served by the real host.</summary>
    [Fact]
    public async Task DashboardFieldsTheBoardReadsAreServed()
    {
        await app.RegisterRepositoryAsync();
        var created = await app.SubmitPlanAsync("Ui board plan", AgentHQApp.PlanMarkdown());
        var id = created.GetProperty("id").GetString()!;
        foreach (var command in new[] { "start", "review", "implement" })
        {
            var resp = await app.Client.PostAsJsonAsync($"/plans/{id}/commands",
                new { command, note = "", by = "andy" });
            resp.EnsureSuccessStatusCode();
        }

        var dash = await app.Client.GetFromJsonAsync<JsonElement>("/dashboard");
        foreach (var field in new[]
                 {
                     "finishedMinutes", "windowDays", "finishedInWindow", "counts", "inProgress",
                     "queued", "verificationQueue", "recentlyFinished", "attention", "activeSessions"
                 })
            Assert.True(dash.TryGetProperty(field, out _), $"dashboard.{field}");
        Assert.Equal(30, dash.GetProperty("finishedMinutes").GetInt32());
        Assert.Equal(7, dash.GetProperty("windowDays").GetInt32());
        foreach (var field in new[]
                 {
                     "inProgress", "queued", "verificationQueue", "recentlyFinished",
                     "blocked", "stalled", "attention"
                 })
            Assert.True(dash.GetProperty("counts").TryGetProperty(field, out _), $"dashboard.counts.{field}");
        foreach (var field in new[] { "blocked", "stalledInProgress", "verificationQueue" })
            Assert.True(dash.GetProperty("attention").TryGetProperty(field, out _), $"dashboard.attention.{field}");

        var card = dash.GetProperty("inProgress").EnumerateArray()
            .Single(i => i.GetProperty("id").GetString() == id);
        foreach (var field in new[]
                 {
                     "id", "slug", "name", "description", "status", "priority", "blocked", "progress",
                     "sessionLive", "stalled", "version", "createdAt", "updatedAt",
                     "dependencies", "unmetDependencies"
                 })
            Assert.True(card.TryGetProperty(field, out _), $"dashboard.inProgress[].{field}");
        Assert.True(card.GetProperty("progress").TryGetProperty("checkedCount", out _));
        Assert.True(card.GetProperty("progress").TryGetProperty("total", out _));
        Assert.Equal("implementing", card.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Array, card.GetProperty("dependencies").ValueKind);
        Assert.Equal(JsonValueKind.Array, card.GetProperty("unmetDependencies").ValueKind);
        // The UI command path links the actor session ("ui"): the board card reads its state.
        var session = card.GetProperty("session");
        foreach (var field in new[] { "id", "live", "status" })
            Assert.True(session.TryGetProperty(field, out _), $"dashboard.inProgress[].session.{field}");

        // finishedMinutes is clamped 1..10080; windowDays (legacy) is honoured and invalid values refused.
        var minutes = await app.Client.GetFromJsonAsync<JsonElement>("/dashboard?finishedMinutes=90");
        Assert.Equal(90, minutes.GetProperty("finishedMinutes").GetInt32());
        var three = await app.Client.GetFromJsonAsync<JsonElement>("/dashboard?windowDays=3");
        Assert.Equal(3, three.GetProperty("windowDays").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Client.GetAsync("/dashboard?windowDays=0")).StatusCode);
    }

    /// <summary>dashboard-evidence-and-filters R1/R2 shell contracts: terse description in the
    /// table row, board card and drawer header; Evidence tab; What's new topbar link; and the
    /// recently-finished header naming the 30-minute window and evidence hint.</summary>
    [Fact]
    public async Task DescriptionEvidenceAndWhatsNewAreWiredIntoTheShell()
    {
        var html = await app.Client.GetStringAsync("/index.html");
        var js = await app.Client.GetStringAsync("/app.js");
        Assert.Contains("id=\"d-description\"", html);
        Assert.Contains("id=\"whats-new\"", html);
        Assert.Contains("href=\"/summary\"", html);
        Assert.Contains("data-tab=\"evidence\"", html);
        Assert.Contains("id=\"d-evidence\"", html);
        Assert.Contains("id=\"recently-finished-window\"", html);
        Assert.Contains("Finished work has evidence under its plan", html);
        Assert.Contains("renderDrawerDescription", js);
        Assert.Contains("id=\"d-report\"", html);
        Assert.Contains("id=\"d-relations\"", html);
        Assert.Contains("renderReportMetadata", js);
        Assert.Contains("renderRelations", js);
        Assert.Contains("fact-label", js);
        Assert.Contains("actorHarness", js);
        Assert.Contains("User impact", js);
        Assert.Contains("Landed", js);
        Assert.Contains("Deployed", js);
        Assert.Contains("Verified by", js);
        Assert.Contains("Done at", js);
        Assert.Contains("Superseded by", js);
        Assert.Contains("plan-desc", js);
        Assert.Contains("card-desc", js);
        Assert.Contains("EVIDENCE_STATUSES", js);
        Assert.Contains("Not finished yet", js);
        Assert.Contains("How to view:", js);
        Assert.Contains("/feature-videos/", js);
        Assert.Contains("finishedMinutes", js);
        Assert.Contains("recently-finished-window", js);
        Assert.Contains("id=\"s-description\"", html);
        Assert.Contains("s-description", js);
        var css = await app.Client.GetStringAsync("/ui.css");
        Assert.Contains(".plan-desc", css);
        Assert.Contains("text-overflow: ellipsis", css);
        Assert.Contains(".card-desc", css);
        Assert.Contains("-webkit-line-clamp: 2", css);
        Assert.Contains(".drawer-desc", css);
        Assert.Contains(".fact-label", css);
        Assert.Contains(".relation-label", css);
    }

    /// <summary>dashboard-evidence-and-filters R3: #filter-status is a multi-select checkbox
    /// popover with All/Active presets, persisted in localStorage; pure helpers are exercised
    /// in Node when available (source contract always runs).</summary>
    [Fact]
    public async Task StatusFilterIsMultiSelectPersistedAndPureMatchingWorks()
    {
        var html = await app.Client.GetStringAsync("/index.html");
        var js = await app.Client.GetStringAsync("/app.js");
        Assert.DoesNotContain("<select id=\"filter-status\"", html);
        Assert.Contains("id=\"filter-status\"", html);
        Assert.Contains("id=\"status-filter-btn\"", html);
        Assert.Contains("aria-controls=\"status-filter-menu\"", html);
        Assert.Contains("id=\"status-filter-menu\"", html);
        Assert.Contains("status-filter-menu", js);
        Assert.Contains("data-status-preset", js);
        Assert.Contains("STATUS_FILTER_KEY", js);
        Assert.Contains("localStorage.getItem(STATUS_FILTER_KEY)", js);
        Assert.Contains("localStorage.setItem(STATUS_FILTER_KEY", js);
        Assert.Contains("restoreStatusFilter();", js);
        Assert.Contains("activeStatusSelection", js);
        Assert.Contains("statusFilterMatches", js);
        Assert.Contains("parseStatusFilter", js);
        Assert.Contains("serializeStatusFilter", js);
        Assert.Contains("statusFilterMatches(p.status, state.statusFilter)", js);
        Assert.Contains("boardFilteredLists", js);
        Assert.Contains("Escape", js);

        var start = js.IndexOf("// STATUS_FILTER_HELPERS_BEGIN", StringComparison.Ordinal);
        var end = js.IndexOf("// STATUS_FILTER_HELPERS_END", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "pure status-filter helpers block must be marked in app.js");
        var helpers = js[(start + "// STATUS_FILTER_HELPERS_BEGIN".Length)..end];
        var script = helpers + """

            const assert = require("assert");
            const lifecycle = ["submitted","refining","in_review","implementing","implemented","verifying","verified","done","deferred","abandoned","fixing"];
            // empty selection behaves as All
            assert.strictEqual(statusFilterMatches("submitted", []), true);
            assert.strictEqual(statusFilterMatches("done", []), true);
            // active preset = all except done/abandoned/deferred/cancelled (case-insensitive)
            assert.deepStrictEqual(activeStatusSelection(lifecycle),
              ["submitted","refining","in_review","implementing","implemented","verifying","verified","fixing"]);
            assert.deepStrictEqual(activeStatusSelection(["DONE","Cancelled","in_review","unknown"]), ["in_review","unknown"]);
            // multi-select matching (AND with other filters is the caller's visiblePlans chain)
            assert.strictEqual(statusFilterMatches("done", ["done","verified"]), true);
            assert.strictEqual(statusFilterMatches("implemented", ["done","verified"]), false);
            assert.strictEqual(statusFilterMatches("in_review", ["in_review"]), true);
            // unknown status stays selectable
            assert.strictEqual(statusFilterMatches("weird_future_status", ["weird_future_status"]), true);
            // persistence parsing: default All, round-trip, corrupt value falls back to All
            assert.deepStrictEqual(parseStatusFilter(null), []);
            assert.deepStrictEqual(parseStatusFilter(""), []);
            assert.deepStrictEqual(parseStatusFilter("not-json"), []);
            assert.deepStrictEqual(parseStatusFilter(JSON.stringify(["done","done","verified"])), ["done","verified"]);
            assert.deepStrictEqual(parseStatusFilter(serializeStatusFilter(["done","in_review"])), ["done","in_review"]);
            assert.strictEqual(serializeStatusFilter([]), "[]");
            console.log("ok");
            """;
        var result = await RunNodeAsync(script);
        if (result is null)
        {
            // Node absent: the source contract above still pins the helpers' presence.
            Assert.Contains("ACTIVE_EXCLUDED_STATUSES", helpers);
            return;
        }
        Assert.True(result.Value.Code == 0,
            $"node status-filter helper assertions failed: {result.Value.Out}\n{result.Value.Err}");
        Assert.Contains("ok", result.Value.Out);
    }

    private static async Task<(int Code, string Out, string Err)?> RunNodeAsync(string script)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("node")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) return null;
            await proc.StandardInput.WriteAsync(script);
            proc.StandardInput.Close();
            var stdout = await proc.StandardOutput.ReadToEndAsync();
            var stderr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();
            return (proc.ExitCode, stdout, stderr);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>Collision-guards R1/R2: the owner chip, clash badge, Claim section and release
    /// control read claim/scope/clash fields from the API, and release POSTs the claim route.
    /// Claim fields are omitted when absent (host null policy), so the contract is asserted on
    /// a claimed plan — exactly the state the UI renders them in.</summary>
    [Fact]
    public async Task ClaimAndClashFieldsTheUiReadsAreServed()
    {
        await app.RegisterRepositoryAsync();
        var headerMarkdown = """
            Worktree: ui-claim-wt · Branch: zcode/ui-claim-wt · Started: 2026-12-27

            # Plan

            ## Goal
            ui contract

            ## Steps
            - [ ] one

            ## Verification Criteria
            - works

            ## Documentation
            x

            ## Status Log
            """;
        var first = await app.Client.PostAsJsonAsync("/plans", new
        {
            repo = app.RepoRoot, name = "Ui claim A", markdown = headerMarkdown,
            writeScope = new[] { "src/ui-shared" }
        });
        first.EnsureSuccessStatusCode();
        var firstId = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var second = await app.SubmitPlanAsync("Ui claim B", AgentHQApp.PlanMarkdown());
        var secondId = second.GetProperty("id").GetString()!;

        // Two live holders on overlapping scopes: A implements from the UI actor (the command
        // path claims "ui"), B implements via the manual path as ses-b.
        await app.Client.PostAsJsonAsync($"/plans/{firstId}/commands", new { command = "start", note = "", by = "andy" });
        await app.Client.PostAsJsonAsync($"/plans/{firstId}/commands", new { command = "review", note = "", by = "andy" });
        await app.Client.PostAsJsonAsync($"/plans/{firstId}/commands", new { command = "implement", note = "", by = "andy" });

        await app.Client.PostAsJsonAsync($"/plans/{secondId}/commands", new { command = "start", note = "", by = "andy" });
        await app.Client.PostAsJsonAsync($"/plans/{secondId}/commands", new { command = "review", note = "", by = "andy" });
        var scopeB = await app.Client.PutAsJsonAsync($"/plans/{secondId}/write-scope",
            new { writeScope = new[] { "src/ui-shared" } });
        scopeB.EnsureSuccessStatusCode();
        var patchB = await app.Client.PatchAsJsonAsync($"/plans/{secondId}/status",
            new { status = "implementing", sessionId = "ses-b", by = "andy" });
        Assert.True(patchB.IsSuccessStatusCode, await patchB.Content.ReadAsStringAsync());

        // GET /plans rows carry the claim + scope + clash fields the table reads.
        var rows = await app.Client.GetFromJsonAsync<JsonElement>("/plans");
        var row = rows.EnumerateArray().Single(p => p.GetProperty("id").GetString() == firstId);
        foreach (var field in new[] { "claimedBy", "claimedAt", "claimWorktree", "claimBranch", "writeScope", "clashes" })
            Assert.True(row.TryGetProperty(field, out _), $"plans[].{field}");
        Assert.Equal("ui", row.GetProperty("claimedBy").GetString());

        // The drawer detail carries them too.
        var detail = await app.GetPlanAsync(firstId);
        foreach (var field in new[] { "claimedBy", "claimWorktree", "claimBranch", "writeScope", "clashes" })
            Assert.True(detail.TryGetProperty(field, out _), $"plan.{field} in {detail.ToString()}");

        // The board card + attention strip carry claim/clash fields (clashes when present).
        var dash = await app.Client.GetFromJsonAsync<JsonElement>("/dashboard");
        Assert.True(dash.GetProperty("attention").TryGetProperty("clashes", out _), "attention.clashes");
        var card = dash.GetProperty("inProgress").EnumerateArray()
            .Single(i => i.GetProperty("id").GetString() == firstId);
        Assert.True(card.TryGetProperty("claimedBy", out _), "dashboard.inProgress[].claimedBy");

        // The release control calls the claim-release route; the claim events are known types.
        var js = await app.Client.GetStringAsync("/app.js");
        Assert.Contains("/plans/${plan.id}/release", js);
        Assert.Contains("renderClaim", js);
        var html = await app.Client.GetStringAsync("/index.html");
        Assert.Contains("id=\"d-claim\"", html);
        foreach (var type in new[] { "plan.claimed", "plan.released", "plan.write_scope_changed" })
            Assert.Contains($"\"{type}\"", js);
    }
}
