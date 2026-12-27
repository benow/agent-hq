using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentHQ.Core.Plans;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// The declared write scope + clash rule (agent-hq-collision-guards R2): validation,
/// path-segment prefix overlap (a/b vs a/b/c clash, a/b vs a/bc must NOT), case
/// normalization, empty = none, terminal plans excluded, and advisory-never-blocking —
/// plus the submit/set/persist paths and the board payload.
/// </summary>
public class WriteScopeTests(AgentHQApp app) : IClassFixture<AgentHQApp>
{
    private static IReadOnlyList<string> Norm(params string[] entries) =>
        WriteScope.Validate(entries).Normalized;

    // ---- pure validation ----

    [Fact]
    public void Validation_RelativePaths_Accepted_AndNormalized()
    {
        var (normalized, errors) = WriteScope.Validate(new[] { " src/x ", "docs\\y", "a/b/", "src/x" });
        Assert.Empty(errors);
        Assert.Equal(new[] { "src/x", "docs/y", "a/b" }, normalized); // trimmed, deduped, separators
    }

    [Fact]
    public void Validation_AbsolutePaths_And_Traversal_Refused()
    {
        var (_, errors) = WriteScope.Validate(new[] { "/etc/passwd", "../outside", "C:/temp", "a/../b" });
        Assert.Equal(4, errors.Count);
        Assert.Contains(errors, e => e.Contains("/etc/passwd"));
        Assert.Contains(errors, e => e.Contains(".."));
    }

    [Fact]
    public void Validation_Empty_Is_No_Scope()
    {
        var (normalized, errors) = WriteScope.Validate(new[] { "", "  ", null! });
        Assert.Empty(errors);
        Assert.Empty(normalized);
        Assert.Null(WriteScope.Serialize(normalized)); // undeclared, not an empty array
    }

    [Fact]
    public void Parse_RoundTrips_The_Stored_Json()
    {
        var stored = WriteScope.Serialize(Norm("src/x", "docs/y"));
        Assert.Equal("""["src/x","docs/y"]""", stored);
        Assert.Equal(Norm("src/x", "docs/y"), WriteScope.Parse(stored));
        Assert.Empty(WriteScope.Parse(null));
        Assert.Empty(WriteScope.Parse("not json")); // unreadable scope never fakes a clash
    }

    // ---- the overlap matrix ----

    [Fact]
    public void Overlap_DirectoryPrefix_Clashes()
    {
        var a = Norm("a/b");
        var b = Norm("a/b/c");
        Assert.True(WriteScope.Overlaps(a[0], b[0]));
        Assert.True(WriteScope.Overlaps(b[0], a[0])); // symmetric
        Assert.True(WriteScope.Overlaps("a/b", "a/b")); // equal
    }

    [Fact]
    public void Overlap_CharacterPrefix_Is_Not_A_PathPrefix()
    {
        Assert.False(WriteScope.Overlaps("a", "ab"));
        Assert.False(WriteScope.Overlaps("a/b", "a/bc"));
        Assert.False(WriteScope.Overlaps("src", "src-other"));
    }

    [Fact]
    public void Overlap_Is_CaseInsensitive()
    {
        Assert.True(WriteScope.Overlaps("SRC/X", "src/x"));
        Assert.True(WriteScope.Overlaps("Src", "src/child"));
    }

    [Fact]
    public void Overlap_Empty_Scope_Clashes_With_Nothing()
    {
        Assert.False(WriteScope.Overlaps("", "src"));
        Assert.False(WriteScope.Overlaps("src", ""));
        (string, string, string, string?, long?, IReadOnlyList<string>)[] rows =
        {
            ("p1", "one", "implementing", "s1", NowMs(), Norm("a/b")),
            ("p2", "two", "implementing", "s2", NowMs(), Array.Empty<string>()),
        };
        Assert.Empty(WriteScope.FindClashes(rows, DateTimeOffset.UtcNow,
            TimeSpan.FromMinutes(PlanClaim.DefaultTtlMinutes)));
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // ---- the clash computation ----

    [Fact]
    public void Clash_Excludes_Terminal_And_Inactive_Plans_And_Live_Claim_Required()
    {
        var now = DateTimeOffset.UtcNow;
        var ttl = TimeSpan.FromMinutes(30);
        var rows = new (string PlanId, string Slug, string Status, string? ClaimedBy, long? ClaimedAt,
            IReadOnlyList<string> Scope)[]
        {
            ("live-a", "live-a", "implementing", "s1", NowMs(), Norm("src/x")),
            ("live-b", "live-b", "implemented", "s2", NowMs(), Norm("src/x")),
            ("verifying", "verifying", "verifying", "s3", NowMs(), Norm("src/x")),
            ("terminal", "terminal", "done", "s4", NowMs(), Norm("src/x")),        // done: no clash
            ("abandoned", "abandoned", "abandoned", "s5", NowMs(), Norm("src/x")), // abandoned: no clash
            ("no-claim", "no-claim", "implementing", null, null, Norm("src/x")),   // unclaimed: no clash
            ("stale", "stale", "implementing", "s7", now.AddMinutes(-45).ToUnixTimeMilliseconds(),
                Norm("src/x")),                                                    // stale claim: no clash
            ("inreview", "inreview", "in_review", "s8", NowMs(), Norm("src/x")),   // not active work
        };
        var clashes = WriteScope.FindClashes(rows, now, ttl);
        var participants = clashes.SelectMany(c => new[] { c.PlanId, c.OtherPlanId }).ToHashSet();
        Assert.Equal(new[] { "live-a", "live-b", "verifying" }, participants.OrderBy(x => x).ToList());
        Assert.All(clashes, c => Assert.Equal(new[] { "src/x" }, c.Paths));
    }

    [Fact]
    public async Task Clash_Never_Blocks_A_Transition()
    {
        // Two claimed plans with overlapping scopes: the transition into implementing still
        // succeeds — the clash is advisory output on the payloads, never a refusal.
        var id = await NewPlanAsync("clash never blocks");
        await OtherPlanAsync("clash partner");

        var resp = await app.Client.PostAsJsonAsync($"/plans/{id}/commands",
            new { command = "start", note = "", by = "andy" });
        Assert.True(resp.IsSuccessStatusCode, resp.ToString());
    }

    // ---- integration: submit persistence + refusal ----

    [Fact]
    public async Task Submit_Persists_Validated_Scope()
    {
        await app.RegisterRepositoryAsync();
        var resp = await app.Client.PostAsJsonAsync("/plans", new
        {
            repo = app.RepoRoot,
            name = "scoped plan",
            markdown = AgentHQApp.PlanMarkdown(),
            writeScope = new[] { "src/x", "docs/y" }
        });
        Assert.True(resp.IsSuccessStatusCode, await resp.Content.ReadAsStringAsync());
        var created = await resp.Content.ReadFromJsonAsync<JsonElement>();
        var id = created.GetProperty("id").GetString()!;

        var detail = await app.GetPlanAsync(id);
        var scope = detail.GetProperty("writeScope");
        Assert.Equal(JsonValueKind.Array, scope.ValueKind);
        Assert.Equal(new[] { "src/x", "docs/y" },
            scope.EnumerateArray().Select(e => e.GetString()).ToList());

        // And the list payload carries it too.
        var rows = await app.Client.GetFromJsonAsync<JsonElement>("/plans");
        var row = rows.EnumerateArray().Single(p => p.GetProperty("id").GetString() == id);
        Assert.Equal(JsonValueKind.Array, row.GetProperty("writeScope").ValueKind);
    }

    [Fact]
    public async Task Submit_Refuses_Invalid_Scope_With_The_Reason()
    {
        await app.RegisterRepositoryAsync();
        var resp = await app.Client.PostAsJsonAsync("/plans", new
        {
            repo = app.RepoRoot,
            name = "bad scope plan",
            markdown = AgentHQApp.PlanMarkdown(),
            writeScope = new[] { "/absolute", "../traversal" }
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, resp.StatusCode);
        var doc = await resp.Content.ReadFromJsonAsync<JsonElement>();
        var error = doc.GetProperty("error").GetString() ?? "";
        Assert.Contains("writeScope refused", error);
        Assert.Contains("/absolute", error);
        Assert.Contains("..", error);
    }

    [Fact]
    public async Task SetWriteScope_Claimant_May_Change_Foreign_Live_Claim_Refused()
    {
        await app.RegisterRepositoryAsync();
        var created = await app.SubmitPlanAsync("scope owner", AgentHQApp.PlanMarkdown(),
            writeScope: new[] { "src/a" });
        var id = created.GetProperty("id").GetString()!;
        await app.Client.PostAsJsonAsync($"/plans/{id}/claim", new { sessionId = "ses-owner" });

        // The claimant replaces the scope (before implementing, the contract's rule).
        var byOwner = await app.Client.PutAsJsonAsync($"/plans/{id}/write-scope",
            new { writeScope = new[] { "src/a", "src/b" }, sessionId = "ses-owner" });
        Assert.True(byOwner.IsSuccessStatusCode, await byOwner.Content.ReadAsStringAsync());
        var scope = (await app.GetPlanAsync(id)).GetProperty("writeScope");
        Assert.Equal(new[] { "src/a", "src/b" },
            scope.EnumerateArray().Select(e => e.GetString()).ToList());

        // An outsider cannot change a claimed plan's scope.
        var byOther = await app.Client.PutAsJsonAsync($"/plans/{id}/write-scope",
            new { writeScope = new[] { "src/z" }, sessionId = "ses-other" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, byOther.StatusCode);
        Assert.Contains("ses-owner", (await byOther.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("error").GetString());

        // Clearing is explicit (empty list) once the claim is released.
        await app.Client.PostAsJsonAsync($"/plans/{id}/release", new { sessionId = "ses-owner", note = "" });
        var cleared = await app.Client.PutAsJsonAsync($"/plans/{id}/write-scope",
            new { writeScope = Array.Empty<string>() });
        Assert.True(cleared.IsSuccessStatusCode, await cleared.Content.ReadAsStringAsync());
        var after = await app.GetPlanAsync(id);
        Assert.False(after.TryGetProperty("writeScope", out _) &&
            after.GetProperty("writeScope").ValueKind == JsonValueKind.Array,
            after.ToString());
    }

    [Fact]
    public async Task Dashboard_Shows_Clashes_On_Items_And_An_Attention_Entry()
    {
        await app.RegisterRepositoryAsync();
        var first = await app.SubmitPlanAsync("clash first", AgentHQApp.PlanMarkdown(),
            writeScope: new[] { "src/shared" });
        var second = await app.SubmitPlanAsync("clash second", AgentHQApp.PlanMarkdown(),
            writeScope: new[] { "src/shared", "src/shared/deep" });
        var firstId = first.GetProperty("id").GetString()!;
        var secondId = second.GetProperty("id").GetString()!;

        // Two DIFFERENT holders: A walks start/review as the UI actor, claims as ses-a and
        // implements via the manual path; B does the same through ses-b.
        await app.Client.PostAsJsonAsync($"/plans/{firstId}/commands", new { command = "start", note = "", by = "andy" });
        await app.Client.PostAsJsonAsync($"/plans/{firstId}/commands", new { command = "review", note = "", by = "andy" });
        await app.Client.PostAsJsonAsync($"/plans/{firstId}/claim", new { sessionId = "ses-a" });
        await app.Client.PatchAsJsonAsync($"/plans/{firstId}/status",
            new { status = "implementing", sessionId = "ses-a", by = "andy" });

        await app.Client.PostAsJsonAsync($"/plans/{secondId}/commands", new { command = "start", note = "", by = "andy" });
        await app.Client.PostAsJsonAsync($"/plans/{secondId}/commands", new { command = "review", note = "", by = "andy" });
        await app.Client.PatchAsJsonAsync($"/plans/{secondId}/status",
            new { status = "implementing", sessionId = "ses-b", by = "andy" });

        var dash = await app.Client.GetFromJsonAsync<JsonElement>("/dashboard");
        var firstCard = dash.GetProperty("inProgress").EnumerateArray()
            .Single(i => i.GetProperty("id").GetString() == firstId);
        var clashes = firstCard.GetProperty("clashes");
        Assert.Equal(JsonValueKind.Array, clashes.ValueKind);
        var clashRow = clashes.EnumerateArray()
            .Single(c => c.GetProperty("planId").GetString() == secondId);
        Assert.Contains("src/shared", clashRow.GetProperty("paths").EnumerateArray()
            .Select(p => p.GetString()).ToList());

        // Attention: one unordered pair listing both plans and the paths.
        var attentionClashes = dash.GetProperty("attention").GetProperty("clashes");
        Assert.Equal(JsonValueKind.Array, attentionClashes.ValueKind);
        var pair = attentionClashes.EnumerateArray().Single();
        var ids = new[] { pair.GetProperty("planId").GetString(), pair.GetProperty("otherPlanId").GetString() };
        Assert.Contains(firstId, ids);
        Assert.Contains(secondId, ids);
    }

    private async Task<string> NewPlanAsync(string name)
    {
        await app.RegisterRepositoryAsync();
        var created = await app.SubmitPlanAsync(name, AgentHQApp.PlanMarkdown());
        return created.GetProperty("id").GetString()!;
    }

    private async Task<string> OtherPlanAsync(string name) => await NewPlanAsync(name);
}
