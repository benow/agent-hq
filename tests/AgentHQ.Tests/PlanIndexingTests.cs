using System.Net.Http.Json;
using System.Text.Json;
using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using Dapper;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>Watchers off: the sibling-refresh path is inline in RegisterExistingAsync, so the
/// test controls every file state without the adoption backstop racing it.</summary>
public sealed class QuietPlanApp : AgentHQApp
{
    public QuietPlanApp() { StartWatchers = false; }
}

public class SiblingReindexTests(QuietPlanApp app) : IClassFixture<QuietPlanApp>
{
    private static string Sfx() => Guid.NewGuid().ToString("N")[..8];

    private async Task<string> AdoptAsync(string repoId, string name, string filePath)
    {
        var resp = await app.Client.PostAsJsonAsync("/plans", new { repo = repoId, name, filePath });
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, $"adopt {filePath}: {(int)resp.StatusCode} {body}");
        return (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private static async Task WriteAsync(string root, string dir, string file, string content)
    {
        var path = Path.Combine(root, "docs", "plans", dir, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content);
    }

    private static string Doc(string steps) => $"# Plan\n\n## Steps\n{steps}\n";

    private async Task SetHashAsync(string id, string hash)
    {
        await using var conn = app.Get<AgentHqDb>().Open();
        await conn.ExecuteAsync("UPDATE plans SET content_hash = @hash WHERE id = @id", new { hash, id });
    }

    [Fact]
    public async Task Stale_Hash_Sibling_With_Equal_Progress_Is_Reindexed_Without_Bump_Or_Event()
    {
        var (repoId, root) = await app.NewRepoAsync();
        var dir = "sib-" + Sfx();
        await WriteAsync(root, dir, "00-OVERVIEW.md", Doc("- [ ] overview"));
        await WriteAsync(root, dir, "01-part.md", Doc("- [ ] p1\n- [x] p2"));
        await WriteAsync(root, dir, "02-part.md", Doc("- [ ] q1"));

        var overviewId = await AdoptAsync(repoId, "sib overview", $"docs/plans/{dir}/00-OVERVIEW.md");
        var partId = await AdoptAsync(repoId, "sib part one", $"docs/plans/{dir}/01-part.md");
        _ = await AdoptAsync(repoId, "sib part two", $"docs/plans/{dir}/02-part.md");

        var store = app.Get<IPlanStore>();
        // Stale alias hash, progress equal to the file (1/2): the real-world alias-row shape.
        await SetHashAsync(partId, "stale-hash");
        var before = (await store.GetAsync(partId))!;
        Assert.Equal(1, before.Checked);
        Assert.Equal(2, before.Total);
        var seq = await app.LastSeqAsync();

        // A new sibling file with no checkboxes: registering it recomputes the directory's
        // registered siblings, including the stale-hash part with unchanged progress.
        await WriteAsync(root, dir, "03-part.md", "# Part three\n\nno checkboxes\n");
        await AdoptAsync(repoId, "sib part three", $"docs/plans/{dir}/03-part.md");

        var after = (await store.GetAsync(partId))!;
        var fileContent = await File.ReadAllTextAsync(Path.Combine(root, "docs", "plans", dir, "01-part.md"));
        Assert.Equal(PlanDirWatcher.ContentHash(fileContent), after.ContentHash);
        Assert.NotEqual("stale-hash", after.ContentHash);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
        Assert.Equal(before.Checked, after.Checked);
        Assert.Equal(before.Total, after.Total);
        var events = await app.EventsSinceAsync(seq);
        Assert.DoesNotContain(events, e => e.Type == "plan.updated"
            && e.Payload.TryGetProperty("planId", out var pid) && pid.GetString() == partId);

        // Abandoned siblings are never refreshed: set the row abandoned, make its hash stale,
        // register another sibling — the hash must stay untouched.
        await store.SetStatusAsync(partId, "abandoned");
        await SetHashAsync(partId, "stale-abandoned");
        var abandoned = (await store.GetAsync(partId))!;
        await WriteAsync(root, dir, "04-part.md", "# Part four\n\nno checkboxes\n");
        await AdoptAsync(repoId, "sib part four", $"docs/plans/{dir}/04-part.md");
        var stillStale = (await store.GetAsync(partId))!;
        Assert.Equal("stale-abandoned", stillStale.ContentHash);
        Assert.Equal(abandoned.Version, stillStale.Version);
        Assert.Equal(abandoned.UpdatedAt, stillStale.UpdatedAt);
        _ = overviewId;
    }
}
