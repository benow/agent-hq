using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace AgentHQ.Tests;

public sealed class CloseArchivedFixture : AgentHQApp
{
    public CloseArchivedFixture() => StartWatchers = false;
}

public class CloseArchivedPlanTests(CloseArchivedFixture app) : IClassFixture<CloseArchivedFixture>
{
    [Fact]
    public async Task ClosesSubmittedPlanAndRepointsToDone()
    {
        var (repoId, root) = await app.NewRepoAsync();
        var submitted = await SubmitAsync(root, "Archive me");
        var planId = submitted.GetProperty("id").GetString()!;
        var slug = submitted.GetProperty("slug").GetString()!;
        var live = Path.Combine(root, "docs", "plans", slug + ".md");
        var doneDir = Path.Combine(root, "docs", "plans", "done");
        Directory.CreateDirectory(doneDir);
        var archived = Path.Combine(doneDir, slug + ".md");
        File.Move(live, archived);

        var outcome = await app.Get<PlanService>().CloseArchivedAsync(
            (await app.Get<IPlanStore>().GetAsync(planId))!,
            archivedPath: null, actorType: "openclaw", actorSessionId: null, note: "archived");
        Assert.True(outcome.Ok, outcome.Error);
        Assert.Equal("done", outcome.Plan!.Status);
        Assert.Equal(Path.GetFullPath(archived), Path.GetFullPath(outcome.Plan.FilePath));

        var detail = await app.Client.GetFromJsonAsync<JsonElement>($"/plans/{planId}");
        Assert.Equal("done", detail.GetProperty("status").GetString());
        Assert.Equal(Path.GetFullPath(archived), Path.GetFullPath(detail.GetProperty("file").GetString()!));
        var history = detail.GetProperty("history").EnumerateArray().ToList();
        Assert.Contains(history, h =>
            h.GetProperty("toStatus").GetString() == "done"
            && h.GetProperty("command").GetString() == "close_archived_plan"
            && h.GetProperty("fromStatus").GetString() == "submitted");
        _ = repoId;
    }

    [Fact]
    public async Task ClosesFromNestedArchivePath()
    {
        var (_, root) = await app.NewRepoAsync();
        var submitted = await SubmitAsync(root, "Nested archive");
        var planId = submitted.GetProperty("id").GetString()!;
        var slug = submitted.GetProperty("slug").GetString()!;
        var live = Path.Combine(root, "docs", "plans", slug + ".md");
        var nested = Path.Combine(root, "docs", "plans", "archive", "legacy");
        Directory.CreateDirectory(nested);
        File.Move(live, Path.Combine(nested, slug + ".md"));

        var resp = await app.Client.PostAsJsonAsync($"/plans/{planId}/close-archived", new { });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("ok").GetBoolean());
        Assert.Equal("done", body.GetProperty("status").GetString());
        Assert.Contains("/archive/legacy/", body.GetProperty("file").GetString()!.Replace('\\', '/'));
    }

    [Fact]
    public async Task RefusesWhenLiveFileStillPresent()
    {
        var (_, root) = await app.NewRepoAsync();
        var submitted = await SubmitAsync(root, "Still live");
        var planId = submitted.GetProperty("id").GetString()!;
        var resp = await app.Client.PostAsJsonAsync($"/plans/{planId}/close-archived", new { });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, resp.StatusCode);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("no archived file", body.GetProperty("error").GetString());
        var detail = await app.GetPlanAsync(planId);
        Assert.Equal("submitted", detail.GetProperty("status").GetString());
    }

    [Fact]
    public async Task RefusesWhenLiveFileRemainsBesideArchiveCopy()
    {
        var (_, root) = await app.NewRepoAsync();
        var submitted = await SubmitAsync(root, "Copied not moved");
        var planId = submitted.GetProperty("id").GetString()!;
        var slug = submitted.GetProperty("slug").GetString()!;
        var live = Path.Combine(root, "docs", "plans", slug + ".md");
        var doneDir = Path.Combine(root, "docs", "plans", "done");
        Directory.CreateDirectory(doneDir);
        File.Copy(live, Path.Combine(doneDir, slug + ".md"));

        var resp = await app.Client.PostAsJsonAsync($"/plans/{planId}/close-archived", new { });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, resp.StatusCode);
        Assert.Contains("live path", (await resp.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("error").GetString());
        Assert.Equal("submitted", (await app.GetPlanAsync(planId)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task RefusesActiveWorkEvenIfArchived()
    {
        var (_, root) = await app.NewRepoAsync();
        var submitted = await SubmitAsync(root, "Active work");
        var planId = submitted.GetProperty("id").GetString()!;
        var slug = submitted.GetProperty("slug").GetString()!;
        foreach (var status in new[] { "refining", "in_review", "implementing" })
        {
            var patch = await app.Client.PatchAsJsonAsync($"/plans/{planId}/status", new { status });
            Assert.True(patch.IsSuccessStatusCode, await patch.Content.ReadAsStringAsync());
        }
        var live = Path.Combine(root, "docs", "plans", slug + ".md");
        var doneDir = Path.Combine(root, "docs", "plans", "done");
        Directory.CreateDirectory(doneDir);
        File.Move(live, Path.Combine(doneDir, slug + ".md"));

        var resp = await app.Client.PostAsJsonAsync($"/plans/{planId}/close-archived", new { });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, resp.StatusCode);
        Assert.Contains("active work", (await resp.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("error").GetString());
        Assert.Equal("implementing", (await app.GetPlanAsync(planId)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task UpdatePlanStatusStillCannotJumpSubmittedToDone()
    {
        var (_, root) = await app.NewRepoAsync();
        var submitted = await SubmitAsync(root, "No jump");
        var planId = submitted.GetProperty("id").GetString()!;
        var resp = await app.Client.PatchAsJsonAsync($"/plans/{planId}/status", new { status = "done" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, resp.StatusCode);
        Assert.Equal("submitted", (await app.GetPlanAsync(planId)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task McpCloseArchivedPlanMarksDoneAndRepoints()
    {
        var (_, root) = await app.NewRepoAsync();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(app.Client.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, app.Client);
        await using var client = await McpClient.CreateAsync(transport);
        var submitted = await client.CallToolAsync("submit_plan", new Dictionary<string, object?>
        {
            ["repo"] = root, ["name"] = "Mcp archive close",
            ["markdown"] = AgentHQApp.PlanMarkdown("mcp-archive-close")
        });
        using var sdoc = JsonDocument.Parse(string.Concat(submitted.Content.OfType<TextContentBlock>().Select(b => b.Text)));
        var planId = sdoc.RootElement.GetProperty("id").GetString()!;
        var slug = sdoc.RootElement.GetProperty("slug").GetString()!;
        var doneDir = Path.Combine(root, "docs", "plans", "done");
        Directory.CreateDirectory(doneDir);
        File.Move(Path.Combine(root, "docs", "plans", slug + ".md"), Path.Combine(doneDir, slug + ".md"));

        var closed = await client.CallToolAsync("close_archived_plan", new Dictionary<string, object?>
        {
            ["planId"] = planId, ["archivedPath"] = "", ["sessionId"] = "",
            ["by"] = "openclaw", ["note"] = "file already in done/"
        });
        var text = string.Concat(closed.Content.OfType<TextContentBlock>().Select(b => b.Text));
        using var cdoc = JsonDocument.Parse(text);
        Assert.True(cdoc.RootElement.GetProperty("ok").GetBoolean(), text);
        Assert.Equal("done", cdoc.RootElement.GetProperty("status").GetString());
        Assert.Contains("/done/", cdoc.RootElement.GetProperty("file").GetString()!.Replace('\\', '/'));
    }

    [Fact]
    public async Task IdempotentWhenAlreadyDoneAtArchivePath()
    {
        var (_, root) = await app.NewRepoAsync();
        var submitted = await SubmitAsync(root, "Twice");
        var planId = submitted.GetProperty("id").GetString()!;
        var slug = submitted.GetProperty("slug").GetString()!;
        var live = Path.Combine(root, "docs", "plans", slug + ".md");
        Directory.CreateDirectory(Path.Combine(root, "docs", "plans", "done"));
        File.Move(live, Path.Combine(root, "docs", "plans", "done", slug + ".md"));

        var first = await app.Client.PostAsJsonAsync($"/plans/{planId}/close-archived", new { });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var second = await app.Client.PostAsJsonAsync($"/plans/{planId}/close-archived", new { });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var history = (await app.Client.GetFromJsonAsync<JsonElement>($"/plans/{planId}"))
            .GetProperty("history").EnumerateArray()
            .Count(h => h.GetProperty("command").GetString() == "close_archived_plan");
        Assert.Equal(1, history);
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
}
