using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentHQ.Client;
using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace AgentHQ.Tests;

public sealed class FleetFixture : AgentHQApp
{
    public FleetFixture() => StartWatchers = false;
}

/// <summary>
/// The lens read switch: hub-local rows and spoke projections are one picture on REST and
/// MCP, spoke-owned repositories resolve for submit/status/metadata routing, and the lesson
/// projection carries its repository id. The real composition, seeded through the same
/// WorkerService/IWorkerStore snapshot path a paired spoke uses.
/// </summary>
public class FleetReadTests(FleetFixture app) : IClassFixture<FleetFixture>
{
    private async Task<McpClient> ConnectAsync()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(app.Client.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, app.Client);
        return await McpClient.CreateAsync(transport);
    }

    private static string Text(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));

    private static JsonDocument Json(CallToolResult result) => JsonDocument.Parse(Text(result));

    private async Task<(string WorkerId, string RepoId, string PlanId, string RootPath)> SeedSpokeAsync(
        string workerName, string repoName, string planId, string slug, string status, string markdown,
        bool online = true, bool blocked = false, string? claimedBy = null, long? claimedAt = null)
    {
        var identities = app.Get<IdentityService>();
        var workers = app.Get<WorkerService>();
        var username = "spoke-" + Guid.NewGuid().ToString("N")[..8];
        var identity = await identities.CreateIdentityAsync(username, "pw-" + username, "worker");
        var worker = await workers.EnsureForIdentityAsync(identity.Id);
        await workers.RegisterAsync(worker.Id, new RegisterRequest(workerName, "test-machine", "1.0.0",
            [new Capability("plan-engine", repositories: [repoName])]));

        var rootPath = Path.Combine(app.RootDir, "spoke-" + Guid.NewGuid().ToString("N")[..6], repoName);
        Directory.CreateDirectory(Path.Combine(rootPath, "docs", "plans"));
        var repoId = PlanSlug.ForRootPath(rootPath);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await app.Get<IWorkerStore>().ApplySnapshotAsync(worker.Id,
            repos: [new WorkerRepoRow { WorkerId = worker.Id, RepoName = repoName, RootPath = rootPath }],
            plans:
            [
                new WorkerPlanRow
                {
                    WorkerId = worker.Id, Id = planId, Slug = slug, Name = "Spoke plan",
                    RepositoryId = repoId, FilePath = $"docs/plans/{slug}.md", Status = status,
                    Priority = 3, IsBlocked = blocked ? 1 : 0,
                    BlockedReason = blocked ? "waiting on credentials" : null,
                    SessionExternalId = "sess_spoke",
                    ContentHash = "h", Checked = 1, Total = 3, Version = 2,
                    CreatedAt = now - 1000, UpdatedAt = now, Markdown = markdown,
                    ClaimedBy = claimedBy, ClaimedAt = claimedAt
                }
            ],
            history:
            [
                new WorkerHistoryRow
                {
                    WorkerId = worker.Id, Seq = 1, PlanId = planId, FromStatus = "submitted",
                    ToStatus = status, ActorType = "session", ActorSessionId = "sess_spoke",
                    Command = "/plan start", GitHead = "abc123", Note = "started",
                    SeparationOfDutiesWarning = 0, ViaShortcut = 0, At = now - 500
                }
            ],
            sessions: [],
            lessons:
            [
                new WorkerLessonRow
                {
                    WorkerId = worker.Id, RepositoryId = repoId, EntryId = "L-1",
                    Title = "Check both sides", Category = "tests", SourcePlanId = planId,
                    ContentHash = "ch", FirstSeenAt = now
                }
            ],
            eventTail: []);
        _ = online;
        return (worker.Id, repoId, planId, rootPath);
    }

    private static async Task AssertCommandAsync(AgentHQApp app, string commandId, string kind,
        Action<JsonElement> assertPayload)
    {
        var row = await app.Get<IWorkerStore>().GetCommandAsync(commandId);
        Assert.NotNull(row);
        Assert.Equal(kind, row!.Kind);
        using var doc = JsonDocument.Parse(row.Payload);
        assertPayload(doc.RootElement);
    }

    [Fact]
    public async Task ExistingSpokeProjection_CarriesNotProjectedDerived_OnReadSurfaces()
    {
        var planId = "spoke-noproj-" + Guid.NewGuid().ToString("N")[..8];
        var slug = "nastv-noproj";
        var repoName = "nastv-noproj-" + Guid.NewGuid().ToString("N")[..6];
        var (workerId, _, _, _) = await SeedSpokeAsync("legion-noproj", repoName, planId, slug,
            "in_review", "# Spoke plan\n\n## Goal\nNo projection capability here.\n");
        var list = await app.Client.GetFromJsonAsync<JsonElement>("/plans");
        var row = list.EnumerateArray().Single(p => p.GetProperty("id").GetString() == planId);
        Assert.True(row.TryGetProperty("derived", out var derived),
            "every required read row must carry derived");
        Assert.Equal("not-projected", derived.GetProperty("comparison").GetString());
        Assert.Equal("capability-missing", derived.GetProperty("reason").GetString());
        Assert.Equal("unknown", derived.GetProperty("freshness").GetString());
        Assert.Equal("in_review", derived.GetProperty("storedStatus").GetString());
        Assert.Equal("", derived.GetProperty("matchedBy").GetString());
        var detail = await app.GetPlanAsync(planId);
        Assert.True(detail.TryGetProperty("derived", out var detailDerived));
        Assert.Equal("not-projected", detailDerived.GetProperty("comparison").GetString());
        Assert.Equal("capability-missing", detailDerived.GetProperty("reason").GetString());

        await using var client = await ConnectAsync();
        using var mcpList = Json(await client.CallToolAsync("list_plans",
            new Dictionary<string, object?> { ["repo"] = "", ["status"] = "" }));
        var mcpRow = mcpList.RootElement.EnumerateArray()
            .Single(p => p.GetProperty("id").GetString() == planId);
        Assert.Equal("not-projected", mcpRow.GetProperty("derived").GetProperty("comparison").GetString());
        using var mcpRead = Json(await client.CallToolAsync("read_plan",
            new Dictionary<string, object?> { ["planId"] = planId }));
        Assert.Equal("not-projected", mcpRead.RootElement.GetProperty("derived").GetProperty("comparison").GetString());

        var stored = (await app.Get<IWorkerStore>().ListPlansAsync(workerId)).Single(p => p.Id == planId);
        Assert.Equal("in_review", stored.Status);
        Assert.Null(stored.DerivedProjection);
    }

    [Fact]
    public async Task McpListRepositoriesAndPlansSurfaceSpokeProjections()
    {
        var planId = "spoke-plan-" + Guid.NewGuid().ToString("N")[..8];
        var slug = "nastv-spoke-plan";
        var (_, repoId, _, rootPath) = await SeedSpokeAsync("legion-test", "nastv", planId, slug,
            "in_review", "# Spoke plan\n\n## Goal\nSurface it.\n");

        await using var client = await ConnectAsync();

        // list_repositories: hub-local rows AND the spoke claim in one list.
        using var repos = Json(await client.CallToolAsync("list_repositories", new Dictionary<string, object?>()));
        var repoList = repos.RootElement.EnumerateArray().ToList();
        var spokeRepo = repoList.Single(r => r.GetProperty("id").GetString() == repoId);
        Assert.Equal(rootPath, spokeRepo.GetProperty("rootPath").GetString());
        Assert.Equal("legion-test", spokeRepo.GetProperty("worker").GetString());

        // list_plans: all required arguments, empty-string sentinels for "no filter".
        using var plans = Json(await client.CallToolAsync("list_plans", new Dictionary<string, object?>
        {
            ["repo"] = "", ["status"] = "", ["ready"] = "", ["blocked"] = ""
        }));
        var plan = plans.RootElement.EnumerateArray().Single(p => p.GetProperty("id").GetString() == planId);
        Assert.Equal(slug, plan.GetProperty("slug").GetString());
        Assert.Equal("in_review", plan.GetProperty("status").GetString());
        Assert.Equal("legion-test", plan.GetProperty("worker").GetString());
        Assert.Equal(repoId, plan.GetProperty("repositoryId").GetString());

        // Filters work on the projection too (spoke repo name and id both resolve).
        foreach (var repoRef in new[] { "nastv", repoId, rootPath })
        {
            using var filtered = Json(await client.CallToolAsync("list_plans", new Dictionary<string, object?>
            {
                ["repo"] = repoRef, ["status"] = "in_review", ["ready"] = "true", ["blocked"] = "false"
            }));
            Assert.Contains(filtered.RootElement.EnumerateArray(),
                p => p.GetProperty("id").GetString() == planId);
        }

        // get_overview carries the same fleet picture (the orientation call).
        using var overview = Json(await client.CallToolAsync("get_overview", new Dictionary<string, object?>()));
        Assert.Contains(overview.RootElement.GetProperty("repositories").EnumerateArray(),
            r => r.GetProperty("id").GetString() == repoId);
        Assert.Contains(overview.RootElement.GetProperty("plans").EnumerateArray(),
            p => p.GetProperty("id").GetString() == planId);

        // read_plan: markdown and history come from the projection.
        using var read = Json(await client.CallToolAsync("read_plan", new Dictionary<string, object?>
        {
            ["planId"] = planId
        }));
        Assert.Contains("Surface it", read.RootElement.GetProperty("content").GetString());
        Assert.Equal("legion-test", read.RootElement.GetProperty("worker").GetString());
        var history = read.RootElement.GetProperty("history").EnumerateArray().ToList();
        Assert.Contains(history, h => h.GetProperty("command").GetString() == "/plan start");

        // list_lessons: spoke lessons are attributed to the repository.
        using var lessons = Json(await client.CallToolAsync("list_lessons", new Dictionary<string, object?>
        {
            ["repositoryId"] = repoId
        }));
        var lesson = lessons.RootElement.EnumerateArray().Single(l => l.GetProperty("entryId").GetString() == "L-1");
        Assert.Equal(repoId, lesson.GetProperty("repositoryId").GetString());
    }

    [Fact]
    public async Task McpListPlansAcceptsBooleanAndStringFlagValues()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var readyId = "ready-" + suffix;
        var submittedId = "submitted-" + suffix;
        var blockedId = "blocked-" + suffix;
        await SeedSpokeAsync("w-ready-" + suffix, "ready-repo-" + suffix, readyId,
            "ready-plan-" + suffix, "in_review", "# Ready\n\n## Goal\nGo.\n");
        await SeedSpokeAsync("w-sub-" + suffix, "sub-repo-" + suffix, submittedId,
            "submitted-plan-" + suffix, "submitted", "# Submitted\n\n## Goal\nWait.\n");
        await SeedSpokeAsync("w-blocked-" + suffix, "blocked-repo-" + suffix, blockedId,
            "blocked-plan-" + suffix, "in_review", "# Blocked\n\n## Goal\nHold.\n", blocked: true);
        await using var client = await ConnectAsync();

        async Task<List<string>> Ids(Dictionary<string, object?> args)
        {
            using var doc = Json(await client.CallToolAsync("list_plans", args));
            return doc.RootElement.EnumerateArray()
                .Select(p => p.GetProperty("id").GetString()!).ToList();
        }

        // JSON booleans: ready=true keeps the unblocked in_review plan only; ready=false is off.
        var readyTrue = await Ids(new Dictionary<string, object?>
        {
            ["repo"] = "", ["status"] = "", ["ready"] = true, ["blocked"] = ""
        });
        Assert.Contains(readyId, readyTrue);
        Assert.DoesNotContain(submittedId, readyTrue);
        Assert.DoesNotContain(blockedId, readyTrue);

        var readyFalse = await Ids(new Dictionary<string, object?>
        {
            ["repo"] = "", ["status"] = "", ["ready"] = false, ["blocked"] = ""
        });
        Assert.Contains(readyId, readyFalse);
        Assert.Contains(submittedId, readyFalse);
        Assert.Contains(blockedId, readyFalse);

        // JSON booleans: blocked=true is the needs-attention queue; blocked=false excludes it.
        var blockedTrue = await Ids(new Dictionary<string, object?>
        {
            ["repo"] = "", ["status"] = "", ["ready"] = "", ["blocked"] = true
        });
        Assert.Contains(blockedId, blockedTrue);
        Assert.DoesNotContain(readyId, blockedTrue);
        Assert.DoesNotContain(submittedId, blockedTrue);

        var blockedFalse = await Ids(new Dictionary<string, object?>
        {
            ["repo"] = "", ["status"] = "", ["ready"] = "", ["blocked"] = false
        });
        Assert.Contains(readyId, blockedFalse);
        Assert.Contains(submittedId, blockedFalse);
        Assert.DoesNotContain(blockedId, blockedFalse);

        // String spellings remain accepted (sentinel "" = off).
        Assert.Equal(readyTrue.OrderBy(x => x), (await Ids(new Dictionary<string, object?>
        {
            ["repo"] = "", ["status"] = "", ["ready"] = "true", ["blocked"] = ""
        })).OrderBy(x => x));
        Assert.Equal(readyFalse.OrderBy(x => x), (await Ids(new Dictionary<string, object?>
        {
            ["repo"] = "", ["status"] = "", ["ready"] = "false", ["blocked"] = ""
        })).OrderBy(x => x));
        Assert.Equal(blockedTrue.OrderBy(x => x), (await Ids(new Dictionary<string, object?>
        {
            ["repo"] = "", ["status"] = "", ["ready"] = "", ["blocked"] = "true"
        })).OrderBy(x => x));
        Assert.Equal(blockedFalse.OrderBy(x => x), (await Ids(new Dictionary<string, object?>
        {
            ["repo"] = "", ["status"] = "", ["ready"] = "", ["blocked"] = "false"
        })).OrderBy(x => x));

        // Omitted arguments and JSON null mean off (preserves the old "not supplied" behaviour).
        var omitted = await Ids(new Dictionary<string, object?>
        {
            ["repo"] = "", ["status"] = ""
        });
        Assert.Contains(readyId, omitted);
        Assert.Contains(submittedId, omitted);
        Assert.Contains(blockedId, omitted);
        var nulls = await Ids(new Dictionary<string, object?>
        {
            ["repo"] = "", ["status"] = "", ["ready"] = null, ["blocked"] = null
        });
        Assert.Contains(readyId, nulls);
        Assert.Contains(submittedId, nulls);
        Assert.Contains(blockedId, nulls);

        // Invalid values return the error object without throwing.
        using var badReady = Json(await client.CallToolAsync("list_plans", new Dictionary<string, object?>
        {
            ["repo"] = "", ["status"] = "", ["ready"] = 42, ["blocked"] = ""
        }));
        Assert.Contains("ready must be a boolean",
            badReady.RootElement.GetProperty("error").GetString());
        using var badBlocked = Json(await client.CallToolAsync("list_plans", new Dictionary<string, object?>
        {
            ["repo"] = "", ["status"] = "", ["ready"] = "", ["blocked"] = "maybe"
        }));
        Assert.Contains("blocked must be a boolean",
            badBlocked.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task McpWritesRouteSpokeOwnedReposAndPlansDownward()
    {
        var planId = "spoke-plan-" + Guid.NewGuid().ToString("N")[..8];
        var slug = "routed-plan";
        var (workerId, repoId, _, _) = await SeedSpokeAsync("legion-route", "routed-repo", planId, slug,
            "in_review", "# Routed\n\n## Goal\nRoute.\n");
        await using var client = await ConnectAsync();

        // submit_plan for a spoke-owned repo: queued as a downward submit, not "unknown repository".
        using var submitted = Json(await client.CallToolAsync("submit_plan", new Dictionary<string, object?>
        {
            ["repo"] = repoId, ["name"] = "New spoke plan",
            ["markdown"] = AgentHQApp.PlanMarkdown("new-spoke-plan")
        }));
        Assert.True(submitted.RootElement.GetProperty("routed").GetBoolean());
        Assert.Equal(workerId, submitted.RootElement.GetProperty("workerId").GetString());
        var submitCommandId = submitted.RootElement.GetProperty("commandId").GetString()!;
        await AssertCommandAsync(app, submitCommandId, AgentHqContract.CommandKindPlan, p =>
        {
            Assert.True(p.GetProperty("submit").GetBoolean());
            Assert.Equal("routed-repo", p.GetProperty("repoName").GetString());
        });

        // update_plan_status on a spoke-projected plan: the equivalent /plan command is routed.
        using var status = Json(await client.CallToolAsync("update_plan_status", new Dictionary<string, object?>
        {
            ["planId"] = planId, ["status"] = "implementing", ["sessionId"] = "",
            ["by"] = "", ["note"] = "go"
        }));
        Assert.True(status.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(status.RootElement.GetProperty("routed").GetBoolean());
        var statusCommandId = status.RootElement.GetProperty("commandId").GetString()!;
        await AssertCommandAsync(app, statusCommandId, AgentHqContract.CommandKindPlan, p =>
        {
            Assert.Contains("/plan implement routed-plan", p.GetProperty("prompt").GetString());
            // D2: the supplied note rides the explicit payload field so the spoke records it
            // on the forward transition even though '/plan implement' has no reason tail.
            Assert.Equal("go", p.GetProperty("note").GetString());
        });

        // An illegal transition is refused before queueing anything.
        using var illegal = Json(await client.CallToolAsync("update_plan_status", new Dictionary<string, object?>
        {
            ["planId"] = planId, ["status"] = "done", ["sessionId"] = "", ["by"] = "", ["note"] = ""
        }));
        Assert.False(illegal.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("not allowed", illegal.RootElement.GetProperty("error").GetString());

        // update_plan metadata on a spoke-projected plan: routed as a meta command.
        using var meta = Json(await client.CallToolAsync("update_plan", new Dictionary<string, object?>
        {
            ["planId"] = planId, ["priority"] = 7, ["sessionId"] = ""
        }));
        Assert.True(meta.RootElement.GetProperty("routed").GetBoolean());
        var metaCommandId = meta.RootElement.GetProperty("commandId").GetString()!;
        await AssertCommandAsync(app, metaCommandId, AgentHqContract.CommandKindPlan, p =>
        {
            Assert.True(p.GetProperty("meta").GetBoolean());
            Assert.Equal("routed-plan", p.GetProperty("slug").GetString());
            Assert.Equal(7, p.GetProperty("priority").GetInt64());
        });

        // close_archived_plan on a spoke-projected plan: routed as a closeArchived command.
        // The seeded plan is in_review (inactive); the spoke applies the archive gate.
        using var close = Json(await client.CallToolAsync("close_archived_plan", new Dictionary<string, object?>
        {
            ["planId"] = planId, ["archivedPath"] = "", ["sessionId"] = "",
            ["by"] = "", ["note"] = ""
        }));
        Assert.True(close.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(close.RootElement.GetProperty("routed").GetBoolean());
        var closeCommandId = close.RootElement.GetProperty("commandId").GetString()!;
        await AssertCommandAsync(app, closeCommandId, AgentHqContract.CommandKindPlan, p =>
        {
            Assert.True(p.GetProperty("closeArchived").GetBoolean());
            Assert.Equal("routed-plan", p.GetProperty("slug").GetString());
        });

        // retire_duplicate_holder on a spoke-projected plan: routed as a retireDuplicate command.
        using var retire = Json(await client.CallToolAsync("retire_duplicate_holder", new Dictionary<string, object?>
        {
            ["planId"] = planId, ["canonicalPlanId"] = "", ["sessionId"] = "",
            ["by"] = "", ["note"] = ""
        }));
        Assert.True(retire.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(retire.RootElement.GetProperty("routed").GetBoolean());
        var retireCommandId = retire.RootElement.GetProperty("commandId").GetString()!;
        await AssertCommandAsync(app, retireCommandId, AgentHqContract.CommandKindPlan, p =>
        {
            Assert.True(p.GetProperty("retireDuplicate").GetBoolean());
            Assert.Equal("routed-plan", p.GetProperty("slug").GetString());
        });
    }

    [Fact]
    public async Task SpokeProjectedClaim_RefusesLiveForeign_SameHolderStaleAndFreeRoute()
    {
        // Verifier defect 2: a spoke-projected plan's claim mutation must refuse a live
        // foreign claim synchronously at the hub (not return routed=true and fail later on
        // the spoke). Same-holder, stale and unclaimed rows still route; the spoke remains
        // the first-writer-wins authority for a stale-projection race.
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var liveId = "claim-live-" + suffix;
        var staleId = "claim-stale-" + suffix;
        var freeId = "claim-free-" + suffix;
        var liveSlug = "claim-live-" + suffix;
        var staleSlug = "claim-stale-" + suffix;
        var freeSlug = "claim-free-" + suffix;
        var (liveWorker, _, _, _) = await SeedSpokeAsync("legion-claim-live-" + suffix,
            "claim-repo-live-" + suffix, liveId, liveSlug, "in_review",
            "# Live\n\n## Goal\nClaim.\n", claimedBy: "holder-ses", claimedAt: now);
        await SeedSpokeAsync("legion-claim-stale-" + suffix, "claim-repo-stale-" + suffix,
            staleId, staleSlug, "in_review", "# Stale\n\n## Goal\nClaim.\n",
            claimedBy: "stale-holder", claimedAt: DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds());
        await SeedSpokeAsync("legion-claim-free-" + suffix, "claim-repo-free-" + suffix,
            freeId, freeSlug, "in_review", "# Free\n\n## Goal\nClaim.\n");
        await using var client = await ConnectAsync();
        var store = app.Get<IWorkerStore>();

        // Foreign session on a live claim: refused immediately, naming holder + claim time +
        // release path, and nothing is queued to the spoke.
        var pendingBefore = await store.PendingCountAsync(liveWorker, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        using var foreign = Json(await client.CallToolAsync("claim_plan", new Dictionary<string, object?>
        {
            ["planId"] = liveId, ["sessionId"] = "other-ses", ["worktree"] = "", ["branch"] = "", ["note"] = ""
        }));
        Assert.False(foreign.RootElement.GetProperty("ok").GetBoolean(), foreign.RootElement.ToString());
        var refusal = foreign.RootElement.GetProperty("error").GetString() ?? "";
        Assert.Contains("holder-ses", refusal);
        Assert.Contains(DateTimeOffset.FromUnixTimeMilliseconds(now).ToString("u"), refusal);
        Assert.Contains("release_plan (MCP) or POST /plans/{id}/release", refusal);
        Assert.Contains("30 minutes", refusal);
        Assert.False(foreign.RootElement.TryGetProperty("routed", out _));
        Assert.Equal(pendingBefore,
            await store.PendingCountAsync(liveWorker, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

        // Same holder re-claim: routes to the owning spoke (the spoke refreshes its row).
        using var holderClaim = Json(await client.CallToolAsync("claim_plan", new Dictionary<string, object?>
        {
            ["planId"] = liveId, ["sessionId"] = "holder-ses", ["worktree"] = "wt", ["branch"] = "zcode/wt",
            ["note"] = "refresh"
        }));
        Assert.True(holderClaim.RootElement.GetProperty("ok").GetBoolean(), holderClaim.RootElement.ToString());
        Assert.True(holderClaim.RootElement.GetProperty("routed").GetBoolean());
        await AssertCommandAsync(app, holderClaim.RootElement.GetProperty("commandId").GetString()!,
            AgentHqContract.CommandKindPlan, p =>
            {
                Assert.True(p.GetProperty("claim").GetBoolean());
                Assert.Equal(liveSlug, p.GetProperty("slug").GetString());
                Assert.Equal("holder-ses", p.GetProperty("holder").GetString());
            });

        // Stale claim: a different session may take it over, so it routes.
        using var staleClaim = Json(await client.CallToolAsync("claim_plan", new Dictionary<string, object?>
        {
            ["planId"] = staleId, ["sessionId"] = "taker-ses", ["worktree"] = "", ["branch"] = "", ["note"] = ""
        }));
        Assert.True(staleClaim.RootElement.GetProperty("ok").GetBoolean(), staleClaim.RootElement.ToString());
        Assert.True(staleClaim.RootElement.GetProperty("routed").GetBoolean());
        await AssertCommandAsync(app, staleClaim.RootElement.GetProperty("commandId").GetString()!,
            AgentHqContract.CommandKindPlan, p =>
            {
                Assert.True(p.GetProperty("claim").GetBoolean());
                Assert.Equal(staleSlug, p.GetProperty("slug").GetString());
                Assert.Equal("taker-ses", p.GetProperty("holder").GetString());
            });

        // Unclaimed plan: existing behavior — routes to the owning spoke.
        using var freeClaim = Json(await client.CallToolAsync("claim_plan", new Dictionary<string, object?>
        {
            ["planId"] = freeId, ["sessionId"] = "any-ses", ["worktree"] = "", ["branch"] = "", ["note"] = ""
        }));
        Assert.True(freeClaim.RootElement.GetProperty("ok").GetBoolean(), freeClaim.RootElement.ToString());
        Assert.True(freeClaim.RootElement.GetProperty("routed").GetBoolean());
        await AssertCommandAsync(app, freeClaim.RootElement.GetProperty("commandId").GetString()!,
            AgentHqContract.CommandKindPlan, p =>
            {
                Assert.True(p.GetProperty("claim").GetBoolean());
                Assert.Equal(freeSlug, p.GetProperty("slug").GetString());
            });
    }

    [Fact]
    public async Task SpokeProjectedRelease_RefusesLiveForeign_HolderStaleAndFreeRoute()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var liveId = "rel-live-" + suffix;
        var staleId = "rel-stale-" + suffix;
        var freeId = "rel-free-" + suffix;
        var liveSlug = "rel-live-" + suffix;
        var staleSlug = "rel-stale-" + suffix;
        var freeSlug = "rel-free-" + suffix;
        var (liveWorker, _, _, _) = await SeedSpokeAsync("legion-rel-live-" + suffix,
            "rel-repo-live-" + suffix, liveId, liveSlug, "implementing",
            "# Live\n\n## Goal\nRelease.\n", claimedBy: "holder-ses", claimedAt: now);
        await SeedSpokeAsync("legion-rel-stale-" + suffix, "rel-repo-stale-" + suffix,
            staleId, staleSlug, "implementing", "# Stale\n\n## Goal\nRelease.\n",
            claimedBy: "stale-holder", claimedAt: DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds());
        await SeedSpokeAsync("legion-rel-free-" + suffix, "rel-repo-free-" + suffix,
            freeId, freeSlug, "in_review", "# Free\n\n## Goal\nRelease.\n");
        await using var client = await ConnectAsync();
        var store = app.Get<IWorkerStore>();

        // Live foreign release: refused synchronously naming holder + time + release path.
        var pendingBefore = await store.PendingCountAsync(liveWorker, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        foreach (var caller in new[] { "other-ses", "" })
        {
            using var foreign = Json(await client.CallToolAsync("release_plan", new Dictionary<string, object?>
            {
                ["planId"] = liveId, ["sessionId"] = caller, ["note"] = "not mine", ["by"] = ""
            }));
            Assert.False(foreign.RootElement.GetProperty("ok").GetBoolean(), foreign.RootElement.ToString());
            var refusal = foreign.RootElement.GetProperty("error").GetString() ?? "";
            Assert.Contains("holder-ses", refusal);
            Assert.Contains(DateTimeOffset.FromUnixTimeMilliseconds(now).ToString("u"), refusal);
            Assert.Contains("release_plan (MCP) or POST /plans/{id}/release", refusal);
            Assert.False(foreign.RootElement.TryGetProperty("routed", out _));
        }
        Assert.Equal(pendingBefore,
            await store.PendingCountAsync(liveWorker, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

        // Holder release: routes to the owning spoke.
        using var holderRelease = Json(await client.CallToolAsync("release_plan", new Dictionary<string, object?>
        {
            ["planId"] = liveId, ["sessionId"] = "holder-ses", ["note"] = "done", ["by"] = ""
        }));
        Assert.True(holderRelease.RootElement.GetProperty("ok").GetBoolean(), holderRelease.RootElement.ToString());
        Assert.True(holderRelease.RootElement.GetProperty("routed").GetBoolean());
        await AssertCommandAsync(app, holderRelease.RootElement.GetProperty("commandId").GetString()!,
            AgentHqContract.CommandKindPlan, p =>
            {
                Assert.True(p.GetProperty("release").GetBoolean());
                Assert.Equal(liveSlug, p.GetProperty("slug").GetString());
            });

        // Stale release by an outsider (sessionId="") routes; the spoke arbitrates takeover.
        using var staleRelease = Json(await client.CallToolAsync("release_plan", new Dictionary<string, object?>
        {
            ["planId"] = staleId, ["sessionId"] = "", ["note"] = "holder is gone", ["by"] = ""
        }));
        Assert.True(staleRelease.RootElement.GetProperty("ok").GetBoolean(), staleRelease.RootElement.ToString());
        Assert.True(staleRelease.RootElement.GetProperty("routed").GetBoolean());
        await AssertCommandAsync(app, staleRelease.RootElement.GetProperty("commandId").GetString()!,
            AgentHqContract.CommandKindPlan, p =>
            {
                Assert.True(p.GetProperty("release").GetBoolean());
                Assert.Equal(staleSlug, p.GetProperty("slug").GetString());
            });

        // Unclaimed plan: existing behavior — routes to the owning spoke.
        using var freeRelease = Json(await client.CallToolAsync("release_plan", new Dictionary<string, object?>
        {
            ["planId"] = freeId, ["sessionId"] = "", ["note"] = "", ["by"] = ""
        }));
        Assert.True(freeRelease.RootElement.GetProperty("ok").GetBoolean(), freeRelease.RootElement.ToString());
        Assert.True(freeRelease.RootElement.GetProperty("routed").GetBoolean());
        await AssertCommandAsync(app, freeRelease.RootElement.GetProperty("commandId").GetString()!,
            AgentHqContract.CommandKindPlan, p =>
            {
                Assert.True(p.GetProperty("release").GetBoolean());
                Assert.Equal(freeSlug, p.GetProperty("slug").GetString());
            });
    }

    [Fact]
    public async Task SpokeProjectedClaimReleaseScope_RefusalsSurfaceConsistentlyOnRest()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var planId = "rest-claim-" + suffix;
        var slug = "rest-claim-" + suffix;
        var (workerId, _, _, _) = await SeedSpokeAsync("legion-rest-claim-" + suffix,
            "rest-claim-repo-" + suffix, planId, slug, "in_review",
            "# Rest claim\n\n## Goal\nRefuse.\n", claimedBy: "holder-ses", claimedAt: now);
        var store = app.Get<IWorkerStore>();

        async Task<JsonElement> Body(HttpResponseMessage resp) =>
            await resp.Content.ReadFromJsonAsync<JsonElement>();

        // claim: live foreign claim -> 422 {ok:false, error naming holder/time/release path}.
        var pending = await store.PendingCountAsync(workerId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var claimResp = await app.Client.PostAsJsonAsync($"/plans/{planId}/claim",
            new { sessionId = "other-ses" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, claimResp.StatusCode);
        var claimBody = await Body(claimResp);
        Assert.False(claimBody.GetProperty("ok").GetBoolean());
        var claimError = claimBody.GetProperty("error").GetString() ?? "";
        Assert.Contains("holder-ses", claimError);
        Assert.Contains(DateTimeOffset.FromUnixTimeMilliseconds(now).ToString("u"), claimError);
        Assert.Contains("release_plan (MCP) or POST /plans/{id}/release", claimError);

        // release: live foreign claim -> 422, same shape.
        var releaseResp = await app.Client.PostAsJsonAsync($"/plans/{planId}/release",
            new { sessionId = "other-ses", note = "not mine" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, releaseResp.StatusCode);
        var releaseBody = await Body(releaseResp);
        Assert.False(releaseBody.GetProperty("ok").GetBoolean());
        var releaseError = releaseBody.GetProperty("error").GetString() ?? "";
        Assert.Contains("holder-ses", releaseError);
        Assert.Contains(DateTimeOffset.FromUnixTimeMilliseconds(now).ToString("u"), releaseError);
        Assert.Contains("release_plan (MCP) or POST /plans/{id}/release", releaseError);

        // write-scope: live foreign claim -> 422, same shape.
        var scopeResp = await app.Client.PutAsJsonAsync($"/plans/{planId}/write-scope",
            new { writeScope = new[] { "src/x" }, sessionId = "other-ses" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, scopeResp.StatusCode);
        var scopeBody = await Body(scopeResp);
        Assert.False(scopeBody.GetProperty("ok").GetBoolean());
        var scopeError = scopeBody.GetProperty("error").GetString() ?? "";
        Assert.Contains("holder-ses", scopeError);
        Assert.Contains(DateTimeOffset.FromUnixTimeMilliseconds(now).ToString("u"), scopeError);
        Assert.Contains("release_plan (MCP) or POST /plans/{id}/release", scopeError);

        // None of the refusals enqueued a command to the spoke.
        Assert.Equal(pending,
            await store.PendingCountAsync(workerId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

        // The same caller as the holder routes (202 routed=true) for all three.
        var holderClaim = await app.Client.PostAsJsonAsync($"/plans/{planId}/claim",
            new { sessionId = "holder-ses" });
        Assert.Equal(HttpStatusCode.Accepted, holderClaim.StatusCode);
        Assert.True((await Body(holderClaim)).GetProperty("routed").GetBoolean());

        var holderScope = await app.Client.PutAsJsonAsync($"/plans/{planId}/write-scope",
            new { writeScope = new[] { "src/x" }, sessionId = "holder-ses" });
        Assert.Equal(HttpStatusCode.Accepted, holderScope.StatusCode);
        var holderScopeBody = await Body(holderScope);
        Assert.True(holderScopeBody.GetProperty("ok").GetBoolean());
        Assert.True(holderScopeBody.GetProperty("routed").GetBoolean());

        var holderRelease = await app.Client.PostAsJsonAsync($"/plans/{planId}/release",
            new { sessionId = "holder-ses", note = "done" });
        Assert.Equal(HttpStatusCode.Accepted, holderRelease.StatusCode);
        Assert.True((await Body(holderRelease)).GetProperty("routed").GetBoolean());

        Assert.Equal(pending + 3,
            await store.PendingCountAsync(workerId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
    }

    [Fact]
    public async Task SpokePlanRepoFilterDoesNotLeakSiblingRepoPlans()
    {
        var identities = app.Get<IdentityService>();
        var workers = app.Get<WorkerService>();
        var username = "spoke-" + Guid.NewGuid().ToString("N")[..8];
        var identity = await identities.CreateIdentityAsync(username, "pw-" + username, "worker");
        var worker = await workers.EnsureForIdentityAsync(identity.Id);
        var repoA = "sib-" + Guid.NewGuid().ToString("N")[..8];
        var repoB = repoA + "-player";
        await workers.RegisterAsync(worker.Id, new RegisterRequest("legion-sibling", "m", "1.0.0",
            [new Capability("plan-engine", repositories: [repoA, repoB])]));

        var rootBase = Path.Combine(app.RootDir, "sibling-" + Guid.NewGuid().ToString("N")[..6]);
        var rootA = Path.Combine(rootBase, repoA);
        var rootB = Path.Combine(rootBase, repoB);
        var idA = PlanSlug.ForRootPath(rootA);
        var idB = PlanSlug.ForRootPath(rootB);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        WorkerPlanRow Plan(string id, string slug, string repoId) => new()
        {
            WorkerId = worker.Id, Id = id, Slug = slug, Name = slug, RepositoryId = repoId,
            FilePath = $"docs/plans/{slug}.md", Status = "submitted", CreatedAt = now, UpdatedAt = now
        };
        await app.Get<IWorkerStore>().ApplySnapshotAsync(worker.Id,
            repos:
            [
                new WorkerRepoRow { WorkerId = worker.Id, RepoName = repoA, RootPath = rootA },
                new WorkerRepoRow { WorkerId = worker.Id, RepoName = repoB, RootPath = rootB }
            ],
            plans: [Plan("sibling-a", "sibling-a", idA), Plan("sibling-b", "sibling-b", idB)],
            history: [], sessions: [], lessons: [], eventTail: []);

        var fleet = app.Get<FleetService>();
        var onlyA = await fleet.ListPlansAsync(repo: repoA);
        Assert.Equal(["sibling-a"], onlyA.Select(p => p.Id).ToList());
        var onlyB = await fleet.ListPlansAsync(repo: idB);
        Assert.Equal(["sibling-b"], onlyB.Select(p => p.Id).ToList());
        var all = await fleet.ListPlansAsync();
        Assert.Contains(all, p => p.Id == "sibling-a");
        Assert.Contains(all, p => p.Id == "sibling-b");
    }

    [Fact]
    public async Task RestReadsAndWritesUseTheSameLens()
    {
        var planId = "spoke-plan-" + Guid.NewGuid().ToString("N")[..8];
        var slug = "rest-lens";
        var (workerId, repoId, _, rootPath) = await SeedSpokeAsync("legion-rest", "rest-repo", planId, slug,
            "refining", "# Lens plan\n\n## Goal\nRead me.\n");

        // GET /repositories includes the spoke repo (with its worker marker).
        var repos = await app.Client.GetFromJsonAsync<JsonElement>("/repositories");
        var repo = repos.EnumerateArray().Single(r => r.GetProperty("id").GetString() == repoId);
        Assert.Equal(rootPath, repo.GetProperty("rootPath").GetString());
        Assert.Equal("legion-rest", repo.GetProperty("worker").GetString());

        // GET /plans and ?repo= filter surface the projection.
        var plans = await app.Client.GetFromJsonAsync<JsonElement>("/plans");
        Assert.Contains(plans.EnumerateArray(), p => p.GetProperty("id").GetString() == planId);
        var filtered = await app.Client.GetFromJsonAsync<JsonElement>($"/plans?repo={Uri.EscapeDataString("rest-repo")}");
        Assert.Contains(filtered.EnumerateArray(), p => p.GetProperty("id").GetString() == planId);

        // GET /plans/{id} and /content read the projection.
        var detail = await app.Client.GetFromJsonAsync<JsonElement>($"/plans/{planId}");
        Assert.Equal("legion-rest", detail.GetProperty("worker").GetString());
        Assert.Equal(1, detail.GetProperty("history").GetArrayLength());
        var content = await app.Client.GetStringAsync($"/plans/{planId}/content");
        Assert.Contains("Read me", content);

        // GET /repositories/{id}/lessons reads the attributed projection.
        var lessons = await app.Client.GetFromJsonAsync<JsonElement>($"/repositories/{repoId}/lessons");
        Assert.Contains(lessons.EnumerateArray(), l =>
            l.GetProperty("entryId").GetString() == "L-1"
            && l.GetProperty("repositoryId").GetString() == repoId);

        // POST /plans routes a markdown submit to the spoke (202, not "unknown repository").
        var submitted = await app.Client.PostAsJsonAsync("/plans", new
        {
            repo = repoId, name = "Rest routed", markdown = AgentHQApp.PlanMarkdown("rest-routed")
        });
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
        var submitBody = await submitted.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(submitBody.GetProperty("routed").GetBoolean());
        Assert.Equal(workerId, submitBody.GetProperty("workerId").GetString());

        // PATCH /plans/{id} priority routes to the spoke too.
        var patched = await app.Client.PatchAsJsonAsync($"/plans/{planId}", new { priority = 9 });
        Assert.Equal(HttpStatusCode.Accepted, patched.StatusCode);
        Assert.True((await patched.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("routed").GetBoolean());

        // POST /plans/{id}/close-archived on a spoke-projected plan routes downward.
        var closed = await app.Client.PostAsJsonAsync($"/plans/{planId}/close-archived", new { });
        Assert.Equal(HttpStatusCode.Accepted, closed.StatusCode);
        var closeBody = await closed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(closeBody.GetProperty("routed").GetBoolean());
        Assert.Equal(workerId, closeBody.GetProperty("workerId").GetString());
    }
    [Fact]
    public async Task McpRoutedSubmitReturnsWarningsAndResolvesKnownFleetDependencies()
    {
        var (_, repoId, _, _) = await SeedSpokeAsync("legion-warn", "warn-repo",
            "warn-plan-" + Guid.NewGuid().ToString("N")[..8], "spoke-known-dep", "submitted",
            "# Known\n\n## Goal\nDep.\n");
        await app.RegisterRepositoryAsync();
        var hubCreated = await app.SubmitPlanAsync("hub known dep", AgentHQApp.PlanMarkdown("hub dep"));
        var hubSlug = hubCreated.GetProperty("slug").GetString()!;
        await using var client = await ConnectAsync();

        // Known dependencies — one spoke projection, one hub-local plan — resolve with no
        // false warnings; the routed submit still returns routed=true and queues downward.
        var knownMd = $"Depends on: spoke-known-dep, {hubSlug}\n" + AgentHQApp.PlanMarkdown("known deps");
        using var known = Json(await client.CallToolAsync("submit_plan", new Dictionary<string, object?>
        {
            ["repo"] = repoId, ["name"] = "routed known deps", ["markdown"] = knownMd
        }));
        Assert.True(known.RootElement.GetProperty("routed").GetBoolean(), known.RootElement.ToString());
        var knownWarnings = known.RootElement.GetProperty("warnings").EnumerateArray()
            .Select(w => w.GetString()!).ToList();
        Assert.DoesNotContain(knownWarnings, w => w.Contains("spoke-known-dep"));
        Assert.DoesNotContain(knownWarnings, w => w.Contains(hubSlug));

        // An unknown slug surfaces as a warning on the routed response (never a silent drop).
        var unknownMd = "Depends on: no-such-prm-dep-xyz\n" + AgentHQApp.PlanMarkdown("unknown dep");
        using var unknown = Json(await client.CallToolAsync("submit_plan", new Dictionary<string, object?>
        {
            ["repo"] = repoId, ["name"] = "routed unknown dep", ["markdown"] = unknownMd
        }));
        Assert.True(unknown.RootElement.GetProperty("routed").GetBoolean(), unknown.RootElement.ToString());
        Assert.Contains(unknown.RootElement.GetProperty("warnings").EnumerateArray(),
            w => w.GetString()!.Contains("no-such-prm-dep-xyz"));
    }

    [Fact]
    public async Task McpRoutedSubmitPreflightTreatsQueuedSubmitTargetsAsKnown()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var repoName = "preflight-repo-" + suffix;
        var seedSlug = "preflight-seed-" + suffix;
        var (_, repoId, _, _) = await SeedSpokeAsync("legion-preflight-" + suffix, repoName,
            "preflight-plan-" + suffix, seedSlug, "submitted", "# Seed\n\n## Goal\nx\n");
        var otherRepoName = "preflight-other-" + suffix;
        await SeedSpokeAsync("legion-preflight-other-" + suffix, otherRepoName,
            "preflight-other-plan-" + suffix, "preflight-other-plan-" + suffix, "submitted",
            "# Other\n\n## Goal\nx\n");
        await using var client = await ConnectAsync();

        // A queued submit for a different repository/worker is not a known target here.
        var foreignName = "foreign queued base " + suffix;
        var foreignSlug = PlanSlug.Normalize(foreignName);
        using var foreign = Json(await client.CallToolAsync("submit_plan", new Dictionary<string, object?>
        {
            ["repo"] = otherRepoName, ["name"] = foreignName,
            ["markdown"] = AgentHQApp.PlanMarkdown("foreign queued base")
        }));
        Assert.True(foreign.RootElement.GetProperty("routed").GetBoolean(), foreign.RootElement.ToString());

        // Back-to-back routed submits: the second depends on the first, whose create is still
        // queued (not projected). Derivation matches the spoke: PlanSlug.Derive(name) = slug.
        var baseName = "queued base " + suffix;
        var derivedSlug = PlanSlug.Normalize(baseName);
        using var baseResp = Json(await client.CallToolAsync("submit_plan", new Dictionary<string, object?>
        {
            ["repo"] = repoId, ["name"] = baseName,
            ["markdown"] = AgentHQApp.PlanMarkdown("queued base")
        }));
        Assert.True(baseResp.RootElement.GetProperty("routed").GetBoolean(), baseResp.RootElement.ToString());

        var mainMd = $"Depends on: {derivedSlug}\n" + AgentHQApp.PlanMarkdown("queued main");
        using var mainResp = Json(await client.CallToolAsync("submit_plan", new Dictionary<string, object?>
        {
            ["repo"] = repoId, ["name"] = "queued main " + suffix, ["markdown"] = mainMd
        }));
        Assert.True(mainResp.RootElement.GetProperty("routed").GetBoolean(), mainResp.RootElement.ToString());
        var mainWarnings = mainResp.RootElement.GetProperty("warnings").EnumerateArray()
            .Select(w => w.GetString()!).ToList();
        Assert.DoesNotContain(mainWarnings, w => w.Contains(derivedSlug));
        Assert.DoesNotContain(mainWarnings, w => w.Contains("unresolved plan"));

        // Explicit slug payload: the queued target is usable immediately too, and a projected
        // slug still resolves alongside it.
        var fleet = app.Get<FleetService>();
        var explicitSlug = "explicit-base-" + suffix;
        var explicitQueued = await fleet.SubmitAsync(repoId, "explicit base " + suffix,
            AgentHQApp.PlanMarkdown("explicit base"), slug: explicitSlug);
        Assert.True(explicitQueued.Ok, explicitQueued.Error);
        Assert.True(explicitQueued.Routed);
        var explicitDepMd = $"Depends on: {explicitSlug}, {seedSlug}\n" + AgentHQApp.PlanMarkdown("explicit dep");
        using var explicitDep = Json(await client.CallToolAsync("submit_plan", new Dictionary<string, object?>
        {
            ["repo"] = repoId, ["name"] = "explicit dep " + suffix, ["markdown"] = explicitDepMd
        }));
        var explicitWarnings = explicitDep.RootElement.GetProperty("warnings").EnumerateArray()
            .Select(w => w.GetString()!).ToList();
        Assert.DoesNotContain(explicitWarnings, w => w.Contains(explicitSlug));
        Assert.DoesNotContain(explicitWarnings, w => w.Contains(seedSlug));
        Assert.DoesNotContain(explicitWarnings, w => w.Contains("unresolved plan"));

        // Unknown tokens still warn (the spoke remains authoritative; queued targets do not
        // blanket-suppress the unknown-slug warning), including one only queued in another repo.
        var unknownMd = $"Depends on: no-such-routed-dep-{suffix}, {foreignSlug}\n" +
            AgentHQApp.PlanMarkdown("unknown dep");
        using var unknown = Json(await client.CallToolAsync("submit_plan", new Dictionary<string, object?>
        {
            ["repo"] = repoId, ["name"] = "unknown dep " + suffix, ["markdown"] = unknownMd
        }));
        var unknownWarnings = unknown.RootElement.GetProperty("warnings").EnumerateArray()
            .Select(w => w.GetString()!).ToList();
        Assert.Contains(unknownWarnings, w => w.Contains($"no-such-routed-dep-{suffix}"));
        Assert.Contains(unknownWarnings, w => w.Contains(foreignSlug));
    }

    [Fact]
    public async Task McpRoutedSubmitPreflightTreatsSuccessfullyFinishedSubmitTargetsAsKnown()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var repoName = "preflight-finished-repo-" + suffix;
        await SeedSpokeAsync("legion-preflight-finished-" + suffix, repoName,
            "preflight-finished-plan-" + suffix, "preflight-finished-seed-" + suffix, "submitted",
            "# Seed\n\n## Goal\nx\n");
        await using var client = await ConnectAsync();
        var fleet = app.Get<FleetService>();
        var workerStore = app.Get<IWorkerStore>();

        // A routed submit whose command finished successfully, but whose plan is NOT projected
        // yet (projection lag): the immediate dependent must not get a false unresolved warning.
        var baseName = "finished base " + suffix;
        var derivedSlug = PlanSlug.Normalize(baseName);
        var finishedBase = await fleet.SubmitAsync(repoName, baseName,
            AgentHQApp.PlanMarkdown("finished base"));
        Assert.True(finishedBase.Ok, finishedBase.Error);
        Assert.True(finishedBase.Routed);
        Assert.NotNull(finishedBase.CommandId);
        Assert.True(await workerStore.TrySaveResultAsync(finishedBase.CommandId!, true, null, "h",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        var dependentMd = $"Depends on: {derivedSlug}\n" +
            AgentHQApp.PlanMarkdown("finished dependent");
        using var dependent = Json(await client.CallToolAsync("submit_plan", new Dictionary<string, object?>
        {
            ["repo"] = repoName, ["name"] = "finished dependent " + suffix, ["markdown"] = dependentMd
        }));
        Assert.True(dependent.RootElement.GetProperty("routed").GetBoolean(),
            dependent.RootElement.ToString());
        var dependentWarnings = dependent.RootElement.GetProperty("warnings").EnumerateArray()
            .Select(w => w.GetString()!).ToList();
        Assert.DoesNotContain(dependentWarnings, w => w.Contains(derivedSlug));
        Assert.DoesNotContain(dependentWarnings, w => w.Contains("unresolved plan"));

        // The explicit slug is used directly when present on the finished command.
        var explicitSlug = "finished-explicit-" + suffix;
        var explicitBase = await fleet.SubmitAsync(repoName, "finished explicit " + suffix,
            AgentHQApp.PlanMarkdown("finished explicit"), slug: explicitSlug);
        Assert.True(explicitBase.Ok, explicitBase.Error);
        Assert.True(explicitBase.Routed);
        Assert.NotNull(explicitBase.CommandId);
        Assert.True(await workerStore.TrySaveResultAsync(explicitBase.CommandId!, true, null, "h",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1));
        var explicitDepMd = $"Depends on: {explicitSlug}\n" +
            AgentHQApp.PlanMarkdown("finished explicit dep");
        using var explicitDep = Json(await client.CallToolAsync("submit_plan", new Dictionary<string, object?>
        {
            ["repo"] = repoName, ["name"] = "finished explicit dep " + suffix,
            ["markdown"] = explicitDepMd
        }));
        var explicitWarnings = explicitDep.RootElement.GetProperty("warnings").EnumerateArray()
            .Select(w => w.GetString()!).ToList();
        Assert.DoesNotContain(explicitWarnings, w => w.Contains(explicitSlug));
        Assert.DoesNotContain(explicitWarnings, w => w.Contains("unresolved plan"));
    }

    [Fact]
    public async Task McpRoutedSubmitPreflightIgnoresFailedAndForeignFinishedSubmitTargets()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var repoName = "preflight-failed-repo-" + suffix;
        var otherRepoName = "preflight-finished-other-" + suffix;
        await SeedSpokeAsync("legion-preflight-failed-" + suffix, repoName,
            "preflight-failed-plan-" + suffix, "preflight-failed-seed-" + suffix, "submitted",
            "# Seed\n\n## Goal\nx\n");
        await SeedSpokeAsync("legion-preflight-finished-other-" + suffix, otherRepoName,
            "preflight-finished-other-plan-" + suffix, "preflight-finished-other-seed-" + suffix,
            "submitted", "# Other\n\n## Goal\nx\n");
        await using var client = await ConnectAsync();
        var fleet = app.Get<FleetService>();
        var workerStore = app.Get<IWorkerStore>();

        // A failed command must NOT count: the spoke remains authoritative, so the dependency
        // still warns as unresolved.
        var failedName = "failed base " + suffix;
        var failedSlug = PlanSlug.Normalize(failedName);
        var failedBase = await fleet.SubmitAsync(repoName, failedName,
            AgentHQApp.PlanMarkdown("failed base"));
        Assert.True(failedBase.Ok, failedBase.Error);
        Assert.True(failedBase.Routed);
        Assert.NotNull(failedBase.CommandId);
        Assert.True(await workerStore.TrySaveResultAsync(failedBase.CommandId!, false,
            "spoke refused the submit", "h", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

        // A successfully finished submit in another repository/worker is not a known target here.
        var foreignName = "finished foreign base " + suffix;
        var foreignSlug = PlanSlug.Normalize(foreignName);
        var foreignBase = await fleet.SubmitAsync(otherRepoName, foreignName,
            AgentHQApp.PlanMarkdown("finished foreign base"));
        Assert.True(foreignBase.Ok, foreignBase.Error);
        Assert.True(foreignBase.Routed);
        Assert.NotNull(foreignBase.CommandId);
        Assert.True(await workerStore.TrySaveResultAsync(foreignBase.CommandId!, true, null, "h",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1));

        var unknownMd = $"Depends on: {failedSlug}, {foreignSlug}\n" +
            AgentHQApp.PlanMarkdown("failed foreign dep");
        using var unknown = Json(await client.CallToolAsync("submit_plan", new Dictionary<string, object?>
        {
            ["repo"] = repoName, ["name"] = "failed foreign dep " + suffix, ["markdown"] = unknownMd
        }));
        var unknownWarnings = unknown.RootElement.GetProperty("warnings").EnumerateArray()
            .Select(w => w.GetString()!).ToList();
        Assert.Contains(unknownWarnings, w => w.Contains(failedSlug));
        Assert.Contains(unknownWarnings, w => w.Contains(foreignSlug));
        Assert.Contains(unknownWarnings, w => w.Contains("unresolved plan"));
    }

    /// <summary>Simulates the spoke claiming every pending command and posting one result —
    /// what the real SpokeForwarder does within seconds of the SSE down-signal. Retries until
    /// it has actually claimed the routed command: the caller that enqueues it may still be
    /// mid-request when the first claim lands.</summary>
    private async Task SpokePostsResultsAsync(string workerId, bool ok, string? error)
    {
        var store = app.Get<IWorkerStore>();
        var queue = app.Get<CommandQueueService>();
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(4);
        var posted = 0;
        while (posted == 0 && DateTimeOffset.UtcNow < deadline)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var claimed = await store.ClaimAsync(workerId, now, now + 60_000, 10);
            foreach (var c in claimed)
            {
                await queue.PostResultAsync(workerId, new CommandResult(
                    c.Id, ok, error, AgentHqClient.ResultHash(ok, error), DateTimeOffset.UtcNow));
                posted++;
            }
            if (posted == 0) await Task.Delay(100);
        }
        Assert.True(posted > 0, "spoke simulator never claimed a command");
    }

    /// <summary>Routed-refusal surfacing (hq-close-stall): a hub-issued verified→done for a
    /// spoke-owned plan used to return routed=true 202 immediately while the spoke refused it
    /// (done gate) — the caller polled for a status change that never came. The refusal must
    /// come back through the same call as a 422 carrying the spoke's own message, and reach
    /// get_events as a command.failed event.</summary>
    [Fact]
    public async Task RoutedDoneRefusedBySpokeSurfacesLoudly()
    {
        var planId = "spoke-plan-" + Guid.NewGuid().ToString("N")[..8];
        var (workerId, _, _, _) = await SeedSpokeAsync("legion-loud", "loud-repo", planId, "loud-close",
            "verified", "# Loud\n\n## Goal\nClose me.\n");
        app.Get<FleetService>().RoutedResultWait = TimeSpan.FromSeconds(5);
        var sinceSeq = await app.LastSeqAsync();

        // The spoke refuses the routed done (the real done-gate message).
        var poster = SpokePostsResultsAsync(workerId, ok: false,
            error: "done refused: missing required report metadata: userImpact, origin. " +
                   "Declare the missing header line(s) (User impact: / Origin:) in the plan file.");
        var resp = await app.Client.PatchAsJsonAsync($"/plans/{planId}/status",
            new { status = "done", sessionId = "closer-ses" });
        await poster; // surfaces any poster-side exception before the status assert

        Assert.Equal(HttpStatusCode.UnprocessableEntity, resp.StatusCode);
        var body = (await resp.Content.ReadFromJsonAsync<JsonElement>())!;
        Assert.False(body.GetProperty("ok").GetBoolean());
        var error = body.GetProperty("error").GetString() ?? "";
        Assert.Contains("refused by spoke", error);
        Assert.Contains("done refused: missing required report metadata", error);

        // The failure is durable in the event stream, not only in worker_commands.
        var events = await app.EventsSinceAsync(sinceSeq);
        var failed = events.Single(e => e.Type == "command.failed");
        Assert.Contains("done refused", failed.Payload.GetProperty("error").GetString());
        Assert.Equal(workerId, failed.Payload.GetProperty("workerId").GetString());
    }

    /// <summary>The happy path of the same seam: a routed command the spoke applies resolves
    /// as ok=true routed=true once its result lands, not only after the wait window.</summary>
    [Fact]
    public async Task RoutedCommandSuccessResolvesAsRoutedOk()
    {
        var planId = "spoke-plan-" + Guid.NewGuid().ToString("N")[..8];
        var (workerId, _, _, _) = await SeedSpokeAsync("legion-loud-ok", "loud-ok-repo", planId, "loud-ok",
            "verified", "# Loud Ok\n\n## Goal\nClose me.\n");
        app.Get<FleetService>().RoutedResultWait = TimeSpan.FromSeconds(5);

        var poster = SpokePostsResultsAsync(workerId, ok: true, error: null);
        var resp = await app.Client.PatchAsJsonAsync($"/plans/{planId}/status",
            new { status = "done", sessionId = "closer-ses" });
        await poster;

        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
        var body = (await resp.Content.ReadFromJsonAsync<JsonElement>())!;
        Assert.True(body.GetProperty("ok").GetBoolean());
        Assert.True(body.GetProperty("routed").GetBoolean());
    }

}
