using System.Net.Http.Json;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// The OpenClaw side, simulated through the official MCP C# client over our in-memory
/// server transport: discovery, the guide, the PM loop reads, and a submit through MCP.
/// </summary>
public class McpClientTests(AgentHQApp app) : IClassFixture<AgentHQApp>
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

    [Fact]
    public async Task ListsAllTools()
    {
        await using var client = await ConnectAsync();
        var tools = await client.ListToolsAsync();
        var names = tools.Select(t => t.Name).ToHashSet();
        foreach (var expected in new[]
                 {
                     "get_overview", "list_repositories", "list_sessions", "get_session_digest",
                     "get_session_messages", "submit_plan", "list_plans", "read_plan",
                     "update_plan_status", "update_plan", "close_archived_plan",
                     "triage_plan", "bulk_triage_plans",
                     "retire_duplicate_holder",
                     "list_lessons", "get_events", "get_guide",
                     "get_build_status", "list_build_problems", "get_fleet_health",
                     "restore_plan",
                     "pause_build", "resume_build", "cancel_build",
                     "feature_writeup_record", "feature_writeup_publish", "feature_writeup_list_unseen",
                     "feature_writeup_link",
                     "get_daily_digest", "set_plan_metadata", "set_plan_blocked",
                     "record_plan_outcome"
                 })
            Assert.Contains(expected, names);
        Assert.All(tools, t => Assert.False(string.IsNullOrWhiteSpace(t.Description)));
    }

    [Fact]
    public async Task GuideAndOverview()
    {
        await using var client = await ConnectAsync();
        var guide = await client.CallToolAsync("get_guide", new Dictionary<string, object?>());
        Assert.Contains("separation", Text(guide));

        var overview = await client.CallToolAsync("get_overview", new Dictionary<string, object?>());
        using var doc = JsonDocument.Parse(Text(overview));
        Assert.True(doc.RootElement.TryGetProperty("lastEventSeq", out _));
    }

    [Fact]
    public async Task PmLoopSubmitThenCatchUpBySinceSeq()
    {
        await app.RegisterRepositoryAsync();
        await using var client = await ConnectAsync();

        var overview = await client.CallToolAsync("get_overview", new Dictionary<string, object?>());
        using var odoc = JsonDocument.Parse(Text(overview));
        var sinceSeq = odoc.RootElement.GetProperty("lastEventSeq").GetInt64();

        var submitted = await client.CallToolAsync("submit_plan", new Dictionary<string, object?>
        {
            ["repo"] = app.RepoRoot,
            ["name"] = "Mcp submitted plan",
            ["markdown"] = AgentHQApp.PlanMarkdown()
        });
        using var sdoc = JsonDocument.Parse(Text(submitted));
        var planId = sdoc.RootElement.GetProperty("id").GetString()!;

        var events = await client.CallToolAsync("get_events", new Dictionary<string, object?>
        {
            ["sinceSeq"] = sinceSeq, ["types"] = ""
        });
        using var edoc = JsonDocument.Parse(Text(events));
        var list = edoc.RootElement.GetProperty("events").EnumerateArray().ToList();
        Assert.Contains(list, e => e.GetProperty("type").GetString() == "plan.created");
        Assert.True(edoc.RootElement.GetProperty("lastSeq").GetInt64() > sinceSeq);

        var status = await client.CallToolAsync("update_plan_status", new Dictionary<string, object?>
        {
            ["planId"] = planId, ["status"] = "refining", ["by"] = "openclaw",
            ["sessionId"] = "", ["note"] = ""
        });
        using var tdoc = JsonDocument.Parse(Text(status));
        Assert.True(tdoc.RootElement.GetProperty("ok").GetBoolean());

        var read = await client.CallToolAsync("read_plan", new Dictionary<string, object?> { ["planId"] = planId });
        using var rdoc = JsonDocument.Parse(Text(read));
        Assert.Contains("Goal", rdoc.RootElement.GetProperty("content").GetString());
    }

    /// <summary>Criterion 4's MCP leg: a spoke-forwarded event and a hub-origin event land in
    /// one merged seq space, and `get_events` returns both — the tool is a thin wrapper over the
    /// same IEventStore, and this proves it on the path a project manager actually uses.</summary>
    [Fact]
    public async Task GetEventsReturnsSpokeAndHubOriginEventsFromOneStream()
    {
        await using var client = await ConnectAsync();
        var store = app.Get<AgentHQ.Infrastructure.Events.IEventStore>();

        // Hub-origin, then a spoke-forwarded row of the shape an ingest writes (workerId +
        // originSeq + actor + transportedBy in the payload).
        var hubOrigin = await store.AppendAsync("plan.updated", new { slug = "hub-origin" });
        var spokeOrigin = await store.AppendAsync("plan.status_changed", new
        {
            workerId = "worker-x", originSeq = 7, actor = "sess_mcp", transportedBy = "spoke-x",
            from = "refining", to = "in_review"
        });

        var events = await client.CallToolAsync("get_events", new Dictionary<string, object?>
        {
            ["sinceSeq"] = hubOrigin.Seq - 1, ["types"] = ""
        });
        using var doc = JsonDocument.Parse(Text(events));
        var list = doc.RootElement.GetProperty("events").EnumerateArray().ToList();
        var seqs = list.Select(e => e.GetProperty("seq").GetInt64()).ToList();
        Assert.Equal(seqs.OrderBy(s => s).ToList(), seqs);                    // one ordered cursor space
        Assert.Contains(hubOrigin.Seq, seqs);
        Assert.Contains(spokeOrigin.Seq, seqs);
        Assert.True(doc.RootElement.GetProperty("lastSeq").GetInt64() >= spokeOrigin.Seq);

        // The forwarded row keeps its actor through the projection (payload arrives as JSON text).
        var forwarded = list.Single(e => e.GetProperty("seq").GetInt64() == spokeOrigin.Seq);
        using var pdoc = JsonDocument.Parse(forwarded.GetProperty("payload").GetString()!);
        Assert.Equal("sess_mcp", pdoc.RootElement.GetProperty("actor").GetString());
        Assert.Equal("spoke-x", pdoc.RootElement.GetProperty("transportedBy").GetString());
    }

    /// <summary>
    /// VC1: omitted types is a named bind error, not a generic invoke-error, and the
    /// result is not an events payload. A check that merely "contains types" is not coverage.
    /// </summary>
    [Fact]
    public async Task GetEventsOmittedTypesNamesTheMissingArgument()
    {
        await using var client = await ConnectAsync();
        var result = await client.CallToolAsync("get_events", new Dictionary<string, object?>
        {
            ["sinceSeq"] = 0
        });
        var text = Text(result);
        Assert.True(result.IsError, text);
        Assert.Equal("missing required argument 'types'", text);
        Assert.DoesNotContain("events", text, StringComparison.Ordinal);
        Assert.DoesNotContain("An error occurred invoking", text, StringComparison.Ordinal);
    }

    /// <summary>VC1: empty args name sinceSeq first, matching SDK bind order.</summary>
    [Fact]
    public async Task GetEventsEmptyArgsNamesSinceSeq()
    {
        await using var client = await ConnectAsync();
        var result = await client.CallToolAsync("get_events", new Dictionary<string, object?>());
        var text = Text(result);
        Assert.True(result.IsError, text);
        Assert.Equal("missing required argument 'sinceSeq'", text);
        Assert.DoesNotContain("events", text, StringComparison.Ordinal);
    }

    /// <summary>VC2: full sentinels still return events and lastSeq.</summary>
    [Fact]
    public async Task GetEventsFullSentinelsReturnEventsAndLastSeq()
    {
        await using var client = await ConnectAsync();
        var result = await client.CallToolAsync("get_events", new Dictionary<string, object?>
        {
            ["sinceSeq"] = 0, ["types"] = ""
        });
        var text = Text(result);
        Assert.False(result.IsError == true, text);
        using var doc = JsonDocument.Parse(text);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("events").ValueKind);
        Assert.True(doc.RootElement.GetProperty("lastSeq").GetInt64() >= 0);
    }

    [Fact]
    public async Task ListPlansBooleanFlagsBindThroughTheMcpClient()
    {
        await using var client = await ConnectAsync();
        var ok = await client.CallToolAsync("list_plans", new Dictionary<string, object?>
        {
            ["repo"] = "", ["status"] = "", ["ready"] = true, ["blocked"] = false
        });
        using (var doc = JsonDocument.Parse(Text(ok)))
            Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);

        var strings = await client.CallToolAsync("list_plans", new Dictionary<string, object?>
        {
            ["repo"] = "", ["status"] = "", ["ready"] = "true", ["blocked"] = ""
        });
        using (var doc = JsonDocument.Parse(Text(strings)))
            Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);

        var invalid = await client.CallToolAsync("list_plans", new Dictionary<string, object?>
        {
            ["repo"] = "", ["status"] = "", ["ready"] = 42, ["blocked"] = ""
        });
        using (var doc = JsonDocument.Parse(Text(invalid)))
            Assert.Contains("ready must be a boolean",
                doc.RootElement.GetProperty("error").GetString());
    }

    private static string Text(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));
}
