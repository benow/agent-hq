using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace AgentHQ.Tests;

public sealed class DuplicateHolderFixture : AgentHQApp
{
    public DuplicateHolderFixture() => StartWatchers = false;
}

/// <summary>
/// Watcher-created archive duplicates: the adoption path must not register {slug}-2 when
/// the canonical row already exists, and retire_duplicate_holder must free the path so
/// close_archived_plan can finish the canonical row. Watcher-off fixture so tests plant
/// the duplicate the live hub already holds.
/// </summary>
public class DuplicatePlanHolderTests(DuplicateHolderFixture app) : IClassFixture<DuplicateHolderFixture>
{
    [Fact]
    public async Task CloseRefusesWhenDuplicateHoldsArchivePath()
    {
        var planted = await PlantDuplicateAsync("Held path");
        var resp = await app.Client.PostAsJsonAsync($"/plans/{planted.CanonicalId}/close-archived", new { });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, resp.StatusCode);
        var error = (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();
        Assert.Contains(planted.HolderSlug, error);
        Assert.Contains("retire_duplicate_holder", error);
        Assert.Equal("submitted", (await app.GetPlanAsync(planted.CanonicalId)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task RetireThenCloseFinishesTheCanonicalRow()
    {
        var planted = await PlantDuplicateAsync("Retire then close");
        var retire = await app.Client.PostAsJsonAsync($"/plans/{planted.HolderId}/retire-duplicate", new { });
        Assert.Equal(HttpStatusCode.OK, retire.StatusCode);
        var retireBody = await retire.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(retireBody.GetProperty("ok").GetBoolean());
        Assert.True(retireBody.GetProperty("fileKept").GetBoolean());
        Assert.True(File.Exists(planted.ArchivedPath), "retire must keep the archive file");
        Assert.Null(await app.Get<IPlanStore>().GetAsync(planted.HolderId));

        var close = await app.Client.PostAsJsonAsync($"/plans/{planted.CanonicalId}/close-archived", new { });
        Assert.Equal(HttpStatusCode.OK, close.StatusCode);
        var closed = await close.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(closed.GetProperty("ok").GetBoolean());
        Assert.Equal("done", closed.GetProperty("status").GetString());
        Assert.Equal(Path.GetFullPath(planted.ArchivedPath),
            Path.GetFullPath(closed.GetProperty("file").GetString()!));
    }

    [Fact]
    public async Task McpRetireDuplicateHolderThenClose()
    {
        var planted = await PlantDuplicateAsync("Mcp retire");
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(app.Client.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, app.Client);
        await using var client = await McpClient.CreateAsync(transport);

        var retired = await client.CallToolAsync("retire_duplicate_holder", new Dictionary<string, object?>
        {
            ["planId"] = planted.HolderId, ["canonicalPlanId"] = "", ["sessionId"] = "",
            ["by"] = "openclaw", ["note"] = "watcher duplicate"
        });
        var retireText = string.Concat(retired.Content.OfType<TextContentBlock>().Select(b => b.Text));
        using var rdoc = JsonDocument.Parse(retireText);
        Assert.True(rdoc.RootElement.GetProperty("ok").GetBoolean(), retireText);

        var closed = await client.CallToolAsync("close_archived_plan", new Dictionary<string, object?>
        {
            ["planId"] = planted.CanonicalId, ["archivedPath"] = "", ["sessionId"] = "",
            ["by"] = "openclaw", ["note"] = "file already in done/"
        });
        var closeText = string.Concat(closed.Content.OfType<TextContentBlock>().Select(b => b.Text));
        using var cdoc = JsonDocument.Parse(closeText);
        Assert.True(cdoc.RootElement.GetProperty("ok").GetBoolean(), closeText);
        Assert.Equal("done", cdoc.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task RetireRefusesAGenuinePlan()
    {
        var (_, root) = await app.NewRepoAsync();
        var submitted = await SubmitAsync(root, "Genuine plan");
        var planId = submitted.GetProperty("id").GetString()!;
        var resp = await app.Client.PostAsJsonAsync($"/plans/{planId}/retire-duplicate", new { });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, resp.StatusCode);
        Assert.NotNull(await app.Get<IPlanStore>().GetAsync(planId));
    }

    private async Task<Planted> PlantDuplicateAsync(string name)
    {
        var (repoId, root) = await app.NewRepoAsync();
        var submitted = await SubmitAsync(root, name);
        var canonicalId = submitted.GetProperty("id").GetString()!;
        var slug = submitted.GetProperty("slug").GetString()!;
        var live = Path.Combine(root, "docs", "plans", slug + ".md");
        var doneDir = Path.Combine(root, "docs", "plans", "done");
        Directory.CreateDirectory(doneDir);
        var archived = Path.Combine(doneDir, slug + ".md");
        File.Move(live, archived);

        var holderId = Guid.NewGuid().ToString();
        var holderSlug = slug + "-2";
        var markdown = await File.ReadAllTextAsync(archived);
        await app.Get<IPlanStore>().InsertAsync(new PlanRow
        {
            Id = holderId, Slug = holderSlug, Name = slug, RepositoryId = repoId,
            FilePath = archived, Status = "done",
            ContentHash = PlanDirWatcher.ContentHash(markdown)
        });
        return new Planted(canonicalId, holderId, holderSlug, archived);
    }

    private async Task<JsonElement> SubmitAsync(string root, string name)
    {
        var resp = await app.Client.PostAsJsonAsync("/plans", new
        {
            repo = root, name, markdown = AgentHQApp.PlanMarkdown(name)
        });
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    private sealed record Planted(string CanonicalId, string HolderId, string HolderSlug, string ArchivedPath);
}

/// <summary>Watcher-on: moving a registered plan into done/ must re-point the canonical
/// row and must not insert a {slug}-2 duplicate.</summary>
public class ArchiveMoveDoesNotDuplicateTests(AgentHQApp app) : IClassFixture<AgentHQApp>
{
    [Fact]
    public async Task WatcherRepointsCanonicalInsteadOfAdoptingArchiveCopy()
    {
        var (_, root) = await app.NewRepoAsync();
        var submitted = await app.Client.PostAsJsonAsync("/plans", new
        {
            repo = root, name = "Archive move unique",
            markdown = AgentHQApp.PlanMarkdown("archive-move-unique")
        });
        submitted.EnsureSuccessStatusCode();
        var body = await submitted.Content.ReadFromJsonAsync<JsonElement>();
        var slug = body.GetProperty("slug").GetString()!;
        var planId = body.GetProperty("id").GetString()!;
        var live = Path.Combine(root, "docs", "plans", slug + ".md");
        var doneDir = Path.Combine(root, "docs", "plans", "done");
        Directory.CreateDirectory(doneDir);
        var archived = Path.Combine(doneDir, slug + ".md");
        File.Move(live, archived);

        var store = app.Get<IPlanStore>();
        Assert.True(await AgentHQApp.WaitForAsync(async () =>
        {
            var row = await store.GetAsync(planId);
            return row is not null
                && string.Equals(Path.GetFullPath(row.FilePath), Path.GetFullPath(archived),
                    StringComparison.OrdinalIgnoreCase);
        }, 15000), "canonical row to re-point onto the archive copy");

        await Task.Delay(1500);
        var all = await store.ListAsync();
        Assert.Single(all.Where(p => p.Slug == slug || p.Slug == slug + "-2"));
        Assert.DoesNotContain(all, p => p.Slug == slug + "-2");
        Assert.Equal(Path.GetFullPath(archived), Path.GetFullPath((await store.GetAsync(planId))!.FilePath));
    }
}
