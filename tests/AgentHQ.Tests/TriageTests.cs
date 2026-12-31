using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>Bulk-triage reconciliation (triage_plan / bulk_triage_plans): one call walks a plan
/// through its legal lifecycle edges, applies metadata/priority/blocked in the same operation,
/// and refuses an unreachable target before writing anything.</summary>
public class TriageTests(AgentHQApp app) : IClassFixture<AgentHQApp>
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

    private async Task<JsonElement> SubmitAsync(string root, string name)
    {
        var resp = await app.Client.PostAsJsonAsync("/plans", new
        {
            repo = root, name, markdown = AgentHQApp.PlanMarkdown(name)
        });
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string Text(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    [Fact]
    public void PathToUsesOnlyLegalEdges()
    {
        var chain = PlanStateMachine.PathTo(PlanStatus.Submitted, PlanStatus.Implementing);
        Assert.NotNull(chain);
        Assert.Equal(new[] { "start", "review", "implement" }, chain!.Select(h => h.Command).ToArray());
        Assert.Equal(PlanStatus.Implementing, chain[^1].To);
        Assert.Empty(PlanStateMachine.PathTo(PlanStatus.Refining, PlanStatus.Refining)!);
        Assert.Null(PlanStateMachine.PathTo(PlanStatus.Abandoned, PlanStatus.Implementing));
        var reactivate = PlanStateMachine.PathTo(PlanStatus.Deferred, PlanStatus.InReview);
        Assert.NotNull(reactivate);
        Assert.Equal(new[] { "reactivate", "review" }, reactivate!.Select(h => h.Command).ToArray());
    }

    [Fact]
    public async Task TriageWalksTheChainInOneCall()
    {
        var (_, root) = await app.NewRepoAsync();
        var submitted = await SubmitAsync(root, "Triage chain");
        var planId = submitted.GetProperty("id").GetString()!;
        var fleet = app.Get<FleetService>();
        var outcome = await fleet.TriagePlanAsync(planId, "implementing", 200, true,
            "awaiting approval", "andy",
            new PlanMetadataPatch
            {
                HasSummary = true, Summary = "Triage summary",
                HasUserImpact = true, UserImpact = "Triage impact",
                HasOrigin = true, Origin = "Triage origin"
            },
            "triage-test", "triage-session", null, "bulk triage: the work is implemented", awaitResult: true);

        Assert.True(outcome.Ok, outcome.Error);
        Assert.Equal("implementing", outcome.Plan!.Status);
        var row = (await app.Get<IPlanStore>().GetAsync(planId))!;
        Assert.Equal("implementing", row.Status);
        Assert.Equal(200, row.Priority);
        Assert.True(row.IsBlockedBool);
        Assert.Equal("awaiting approval", row.BlockedReason);
        Assert.Equal("andy", row.WaitingOn);
        Assert.Equal("Triage summary", row.Summary);
        Assert.Equal("Triage impact", row.UserImpact);
        Assert.Equal("Triage origin", row.Origin);

        var history = (await app.Client.GetFromJsonAsync<JsonElement>($"/plans/{planId}"))
            .GetProperty("history").EnumerateArray().ToList();
        var triageHops = history.Where(h => h.GetProperty("command").GetString() == "triage").ToList();
        Assert.Equal(3, triageHops.Count);
        Assert.Equal("refining", triageHops[0].GetProperty("toStatus").GetString());
        Assert.Equal("in_review", triageHops[1].GetProperty("toStatus").GetString());
        Assert.Equal("implementing", triageHops[2].GetProperty("toStatus").GetString());
        Assert.All(triageHops, h => Assert.Equal("bulk triage: the work is implemented",
            h.GetProperty("note").GetString()));
    }

    [Fact]
    public async Task TriageRefusesBeforeWritingWhenNoPathExists()
    {
        var (_, root) = await app.NewRepoAsync();
        var submitted = await SubmitAsync(root, "Unreachable triage");
        var planId = submitted.GetProperty("id").GetString()!;
        var plans = app.Get<PlanService>();
        var row = (await app.Get<IPlanStore>().GetAsync(planId))!;
        var abandoned = await plans.ApplyManualTransitionAsync(row, PlanStatus.Abandoned,
            "triage-test", "triage-session", null, "abandon for the test");
        Assert.True(abandoned.Ok, abandoned.Error);

        var outcome = await app.Get<FleetService>().TriagePlanAsync(planId, "implementing", null,
            null, null, null, null, "triage-test", "triage-session", null, "should refuse",
            awaitResult: true);
        Assert.False(outcome.Ok);
        Assert.Contains("no legal lifecycle path", outcome.Error);
        var after = (await app.Get<IPlanStore>().GetAsync(planId))!;
        Assert.Equal("abandoned", after.Status);
        Assert.Equal(0, after.Priority); // nothing written
        var history = (await app.Client.GetFromJsonAsync<JsonElement>($"/plans/{planId}"))
            .GetProperty("history").EnumerateArray().ToList();
        Assert.DoesNotContain(history, h => h.GetProperty("command").GetString() == "triage");
    }

    [Fact]
    public async Task TriageDoneOnInactiveArchivedRowClosesThroughArchive()
    {
        var (_, root) = await app.NewRepoAsync();
        var submitted = await SubmitAsync(root, "Archived triage");
        var planId = submitted.GetProperty("id").GetString()!;
        var slug = submitted.GetProperty("slug").GetString()!;
        Directory.CreateDirectory(Path.Combine(root, "docs", "plans", "done"));
        File.Move(Path.Combine(root, "docs", "plans", slug + ".md"),
            Path.Combine(root, "docs", "plans", "done", slug + ".md"));

        var outcome = await app.Get<FleetService>().TriagePlanAsync(planId, "done", 100, null,
            null, null, new PlanMetadataPatch
            {
                HasSummary = true, Summary = "Done summary",
                HasUserImpact = true, UserImpact = "No user impact — engineering only",
                HasOrigin = true, Origin = "Done origin"
            }, "triage-test", "triage-session", null, "bulk triage: archived complete", awaitResult: true);
        Assert.True(outcome.Ok, outcome.Error);
        var row = (await app.Get<IPlanStore>().GetAsync(planId))!;
        Assert.Equal("done", row.Status);
        Assert.Equal(100, row.Priority);
        Assert.Contains("/docs/plans/done/", row.FilePath.Replace('\\', '/'));
    }

    [Fact]
    public async Task McpTriageAndBulkTriageApplyManyPlansInOneCall()
    {
        var (_, root) = await app.NewRepoAsync();
        var one = await SubmitAsync(root, "Mcp triage one");
        var two = await SubmitAsync(root, "Mcp triage two");
        var oneId = one.GetProperty("id").GetString()!;
        var twoId = two.GetProperty("id").GetString()!;
        await using var client = await ConnectAsync();

        var single = await client.CallToolAsync("triage_plan", new Dictionary<string, object?>
        {
            ["planId"] = oneId, ["targetStatus"] = "in_review", ["priority"] = 200L,
            ["blocked"] = "", ["blockedReason"] = "", ["waitingOn"] = "",
            ["summary"] = "", ["userImpact"] = "", ["origin"] = "",
            ["sessionId"] = "triage-session", ["by"] = "triage-test",
            ["note"] = "bulk triage single", ["awaitResult"] = true
        });
        using (var doc = JsonDocument.Parse(Text(single)))
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), Text(single));
        Assert.Equal("in_review", (await app.Get<IPlanStore>().GetAsync(oneId))!.Status);

        var plansJson = JsonSerializer.Serialize(new object[]
        {
            new { planId = oneId, targetStatus = "implementing", priority = 200, note = "bulk triage" },
            new { planId = twoId, targetStatus = "deferred", priority = 100, blocked = true,
                  blockedReason = "parked", waitingOn = "andy" }
        });
        var bulk = await client.CallToolAsync("bulk_triage_plans", new Dictionary<string, object?>
        {
            ["plansJson"] = plansJson, ["sessionId"] = "triage-session",
            ["by"] = "triage-test", ["note"] = "bulk triage batch"
        });
        using (var doc = JsonDocument.Parse(Text(bulk)))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), Text(bulk));
            Assert.Equal(2, doc.RootElement.GetProperty("accepted").GetInt32());
        }
        var first = (await app.Get<IPlanStore>().GetAsync(oneId))!;
        var second = (await app.Get<IPlanStore>().GetAsync(twoId))!;
        Assert.Equal("implementing", first.Status);
        Assert.Equal(200, first.Priority);
        Assert.Equal("deferred", second.Status);
        Assert.True(second.IsBlockedBool);
        Assert.Equal("andy", second.WaitingOn);
    }
}
