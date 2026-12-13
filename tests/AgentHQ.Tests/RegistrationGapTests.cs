using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentHQ.Infrastructure.Stores;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// The registration-gap cluster (docs/plans/registration-gap-cluster.md): a plan drafted in
/// a session reaches the board without a manual registration step — the shared /plan
/// resolver adopts a real file (A1), the watcher adopts a written file no one registered
/// (B1), collisions are visible (A2), and the adoption paths keep the projection-bootstrap
/// property (no history row, mtime timestamps, session: null on the watcher path).
/// One host per class, one repository per test (lessons 2026-10-24); watcher polls are
/// time-boxed and assert on rows/events, never on sleeps.
/// </summary>
public class RegistrationGapTests(AgentHQApp app) : IClassFixture<AgentHQApp>
{
    private static string Get(JsonElement e, string p) => e.GetProperty(p).ToString();

    private async Task<(string RepoId, string Root)> NewRepoAsync()
    {
        var (id, root) = await app.NewRepoAsync();
        return (id, root);
    }

    /// <summary>Submit into THIS test's repository (the fixture helper posts to the class's
    /// default RepoRoot, which a per-test repository must not share).</summary>
    private async Task<JsonElement> SubmitAsync(string root, string name, string markdown)
    {
        var resp = await app.Client.PostAsJsonAsync("/plans", new { repo = root, name, markdown });
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    // ---- V1: hook adoption ----

    [Fact]
    public async Task HookStartOnColdDraftAdoptsThenTransitions()
    {
        var (_, root) = await NewRepoAsync();
        var file = Path.Combine(root, "docs", "plans", "cold-draft.md");
        await File.WriteAllTextAsync(file, AgentHQApp.PlanMarkdown("Drafted before the hub knew"));

        var before = await app.LastSeqAsync();
        var response = await app.HookAsync("sess1", "/plan start cold-draft", root);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("ok").GetBoolean(), body.GetRawText());
        Assert.Equal("refining", Get(body.GetProperty("plan"), "status"));

        // the adoption emitted plan.created, the command its transition — and no hook.rejected
        var events = await app.EventsSinceAsync(before);
        Assert.Contains(events, e => e.Type == "plan.created"
            && e.Payload.GetProperty("slug").GetString() == "cold-draft");
        Assert.DoesNotContain(events, e => e.Type == "hook.rejected");

        var row = await PlanBySlugAsync("cold-draft");
        Assert.NotNull(row);
        Assert.Equal("refining", Get(await app.GetPlanAsync(row!.Id), "status"));
        var detail = await app.GetPlanAsync(row.Id);
        Assert.Equal("sess1", Get(detail, "session")); // the work command linked the adopting session
        Assert.Equal("sess1", Get(detail.GetProperty("history").EnumerateArray().First(), "actorSessionId"));
    }

    [Fact]
    public async Task NonWorkCommandAdoptionCarriesTheSession()
    {
        var (_, root) = await NewRepoAsync();
        var file = Path.Combine(root, "docs", "plans", "reviewed-cold.md");
        await File.WriteAllTextAsync(file, AgentHQApp.PlanMarkdown());

        var response = await app.HookAsync("sess2", "/plan defer reviewed-cold parked for now", root);
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var row = await PlanBySlugAsync("reviewed-cold");
        Assert.NotNull(row);
        // A non-work command links the adopting session at adoption time (A1) — the plan is
        // not left orphaned when a session clearly owns it (a work command would link in
        // ApplyCommandAsync anyway; defer never would).
        Assert.Equal("sess2", Get(await app.GetPlanAsync(row!.Id), "session"));
        Assert.Equal("deferred", Get(await app.GetPlanAsync(row.Id), "status"));
    }

    // ---- V2: rejection keeps its edge ----

    [Fact]
    public async Task NonexistentPathStillRejectsAndLessonsIsNeverAdopted()
    {
        var (_, root) = await NewRepoAsync();
        // lessons.md exists on disk and is still never adopted by the hook path
        File.WriteAllText(Path.Combine(root, "docs", "plans", "lessons.md"),
            "# Lessons\n\n- 2026-12-12 — test lesson\n");

        var before = await app.LastSeqAsync();
        var missing = await app.HookAsync("sess1", "/plan start no-such-plan-file", root);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missing.StatusCode);
        var lessons = await app.HookAsync("sess1", "/plan start docs/plans/lessons.md", root);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, lessons.StatusCode);

        var events = await app.EventsSinceAsync(before);
        Assert.Equal(2, events.Count(e => e.Type == "hook.rejected"));
        Assert.DoesNotContain(events, e => e.Type == "plan.created");
        Assert.Null(await PlanBySlugAsync("lessons"));
    }

    // ---- V1/F4: directory argument ----

    [Fact]
    public async Task DirectoryArgumentAdoptsTheAlphabeticallyFirstFile()
    {
        var (_, root) = await NewRepoAsync();
        var dir = Path.Combine(root, "docs", "plans", "multi-part");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "01-STEPS.md"), AgentHQApp.PlanMarkdown("steps"));
        await File.WriteAllTextAsync(Path.Combine(dir, "00-OVERVIEW.md"), AgentHQApp.PlanMarkdown("overview"));

        var response = await app.HookAsync("sess1", "/plan start multi-part", root);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("00-overview", Get(body.GetProperty("plan"), "slug")); // the 00-OVERVIEW convention
        var row = await PlanBySlugAsync("00-overview");
        Assert.NotNull(row);
        Assert.Equal("refining", Get(await app.GetPlanAsync(row!.Id), "status"));
    }

    // ---- V3: watcher adoption ----

    [Fact]
    public async Task WatcherAdoptsNewPlanFileWithMtimeTimestamps()
    {
        var (_, root) = await NewRepoAsync();
        var plansDir = Path.Combine(root, "docs", "plans");
        var file = Path.Combine(plansDir, "watcher-born.md");
        // An "old" file: the adoption must stamp the row from the file's mtime, not now.
        var mtime = DateTimeOffset.UtcNow.AddDays(-30);
        await File.WriteAllTextAsync(file, AgentHQApp.PlanMarkdown("Born on the watcher side"));
        File.SetLastWriteTimeUtc(file, mtime.UtcDateTime);
        var before = await app.LastSeqAsync();

        var mtimeMs = mtime.ToUnixTimeMilliseconds();
        // Wait until the row is stamped (the insert and the mtime backdate are two steps).
        var created = await AgentHQApp.WaitForAsync(async () =>
        {
            var row = await PlanBySlugAsync("watcher-born");
            return row is not null
                && Math.Abs(row.UpdatedAt - mtimeMs) <= 5000
                && Math.Abs(row.CreatedAt - mtimeMs) <= 5000;
        }, 15000);
        Assert.True(created, "watcher adoption did not register (and mtime-stamp) the file");
        await app.WaitForEventAsync("plan.created", before);

        var row = (await PlanBySlugAsync("watcher-born"))!;
        // created_at keeps the earlier value (the backdate), updated_at becomes the mtime.
        Assert.InRange(row.CreatedAt, mtimeMs - 5000, mtimeMs + 5000);
        Assert.InRange(row.UpdatedAt, mtimeMs - 5000, mtimeMs + 5000);
        Assert.Null(row.SessionExternalId); // Linda's decision: visible truth, session: null
        // Adoption is a projection bootstrap: no history row, no status row beyond submitted.
        Assert.Empty(await app.Get<IPlanStore>().HistoryAsync(row.Id));
        Assert.Equal("submitted", row.Status);
    }

    [Fact]
    public async Task WatcherAdoptsFileUnderDoneDirectoryAsDone()
    {
        var (_, root) = await NewRepoAsync();
        var doneDir = Path.Combine(root, "docs", "plans", "done");
        Directory.CreateDirectory(doneDir);
        await File.WriteAllTextAsync(Path.Combine(doneDir, "finished-elsewhere.md"),
            AgentHQApp.PlanMarkdown("Finished outside the lifecycle"));

        Assert.True(await AgentHQApp.WaitForAsync(async () =>
        {
            var row = await PlanBySlugAsync("finished-elsewhere");
            return row is not null && row.Status == "done";
        }, 15000), "the done/ file to adopt with status done");
    }

    [Fact]
    public async Task WatcherNeverAdoptsLessonsAndNeverDuplicatesASubmit()
    {
        var (_, root) = await NewRepoAsync();
        var store = app.Get<IPlanStore>();
        // the hub's own submit: exactly one row, despite the watcher seeing the write
        var submitted = await SubmitAsync(root, "Self write", AgentHQApp.PlanMarkdown());
        File.WriteAllText(Path.Combine(root, "docs", "plans", "lessons.md"), "# Lessons\n");

        Assert.True(await AgentHQApp.WaitForAsync(async () =>
        {
            var all = await store.ListAsync();
            return all.Count(p => p.Slug == "self-write") == 1
                && all.Count(p => p.Slug == "lessons") == 0
                && all.Count(p => p.Slug == Get(submitted, "slug")) == 1;
        }, 8000), "exactly one row after the settle window");
        // give a late watcher burst a chance to double-register, then re-assert
        await Task.Delay(1500);
        var all = await store.ListAsync();
        Assert.Single(all.Where(p => p.Slug == Get(submitted, "slug")));
        Assert.DoesNotContain(all, p => p.Slug == "lessons");
    }

    // ---- V4: collisions are visible ----

    [Fact]
    public async Task SlugCollisionCarriesTheWarningInPlanCreated()
    {
        var (_, root) = await NewRepoAsync();
        await SubmitAsync(root, "Collision case", AgentHQApp.PlanMarkdown()); // slug collision-case
        var file = Path.Combine(root, "docs", "plans", "collision case.md");
        await File.WriteAllTextAsync(file, AgentHQApp.PlanMarkdown("Second file, same derived slug"));
        var before = await app.LastSeqAsync();

        Assert.True(await AgentHQApp.WaitForAsync(async () =>
            await PlanBySlugAsync("collision-case-2") is not null, 15000),
            "the colliding file to register under a suffixed slug");
        var created = (await app.EventsSinceAsync(before))
            .Where(e => e.Type == "plan.created")
            .Select(e => e.Payload)
            .First(p => p.TryGetProperty("slugWarning", out _)
                        && p.GetProperty("slug").GetString() == "collision-case-2");
        var warning = created.GetProperty("slugWarning").GetString()!;
        Assert.Contains("collision-case", warning); // the requested slug
        Assert.Contains("collision-case-2", warning); // the chosen slug
        Assert.Contains("collision case.md", warning); // the file
    }

    // ---- helpers ----

    private async Task<AgentHQ.Models.PlanRow?> PlanBySlugAsync(string slug)
    {
        var store = app.Get<IPlanStore>();
        var all = await store.ListAsync();
        return all.FirstOrDefault(p => p.Slug == slug);
    }
}
