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
        bool online = true, bool blocked = false)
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
                    CreatedAt = now - 1000, UpdatedAt = now, Markdown = markdown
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
}
