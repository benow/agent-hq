using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentHQ.Infrastructure.Services;
using Microsoft.AspNetCore.TestHost;
using ModelContextProtocol.Client;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// Build-system visibility: lease holders, stack, slow-step problems, retention, auth.
/// Filter: FullyQualifiedName~Build
/// </summary>
public class BuildVisibilityTests(AgentHQApp app) : IClassFixture<AgentHQApp>
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    [Fact]
    public void SlowFormula_Matches_The_Documented_Default()
    {
        Assert.False(BuildService.IsSlow(1000, 1000));
        // Slow when durationMs > max(1.5 × median, median + 60000).
        Assert.True(BuildService.IsSlow(70_000, 1000)); // 70000 > 61000
        Assert.False(BuildService.IsSlow(20_000, 10_000)); // 20000 < 70000 floor
        Assert.True(BuildService.IsSlow(80_000, 10_000)); // 80000 > 70000
        Assert.Equal(20, BuildService.Median([10, 20, 30]));
        Assert.Equal(15, BuildService.Median([10, 20]));
    }

    [Fact]
    public async Task Snapshot_Shows_Six_Leases_Holder_Since_And_PidAlive()
    {
        var acquired = DateTimeOffset.UtcNow.AddMinutes(-12).ToUnixTimeMilliseconds();
        var snap = new
        {
            leases = new Dictionary<string, object>
            {
                ["uat-it"] = new
                {
                    holders = new[]
                    {
                        new
                        {
                            session = "bc-holder",
                            host = "builds",
                            pid = 4242,
                            pidAlive = true,
                            acquiredAt = acquired,
                            units = 1,
                            hold = true
                        }
                    }
                }
            },
            stack = new { up = true, healthy = true, buildSha = "abc123" },
            slots = new object[]
            {
                new { name = "nastv-it", slot = 1, healthPort = 18080, up = true, healthy = true, buildSha = "abc123" },
                new { name = "nastv-it-2", slot = 2, healthPort = 18180, up = true, healthy = true, buildSha = "def456" }
            }
        };
        var posted = await app.Client.PostAsJsonAsync("/build/snapshot", snap);
        posted.EnsureSuccessStatusCode();

        var status = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
        foreach (var id in BuildService.ResourceIds)
            Assert.True(status.GetProperty("leases").TryGetProperty(id, out _), $"missing lease {id}");
        Assert.True(status.GetProperty("leases").GetProperty("tv").GetProperty("empty").GetBoolean());
        var holder = status.GetProperty("leases").GetProperty("uat-it").GetProperty("holders")[0];
        Assert.Equal("bc-holder", holder.GetProperty("session").GetString());
        Assert.True(holder.GetProperty("pidAlive").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(holder.GetProperty("acquiredAt").GetString()));
        Assert.Equal("abc123", status.GetProperty("stack").GetProperty("buildSha").GetString());
        var slotRows = status.GetProperty("slots");
        Assert.Equal(2, slotRows.GetArrayLength());
        Assert.Equal("abc123", slotRows[0].GetProperty("buildSha").GetString());
        Assert.Equal("def456", slotRows[1].GetProperty("buildSha").GetString());
        Assert.True(slotRows[1].GetProperty("up").GetBoolean());
        Assert.Equal("idle", status.GetProperty("currentStep").GetString());

        var overview = await app.Client.GetFromJsonAsync<JsonElement>("/overview");
        Assert.True(overview.TryGetProperty("build", out var build));
        Assert.Equal("bc-holder", build.GetProperty("leases").GetProperty("uat-it")
            .GetProperty("holders")[0].GetProperty("session").GetString());
    }

    [Fact]
    public async Task Stale_Holder_Fixture_Opens_Problem()
    {
        var snap = new
        {
            leases = new
            {
                uat_it = new { holders = Array.Empty<object>() }
            },
            stack = new { up = true, healthy = true, buildSha = "deadpid" }
        };
        // camelCase wire: uat-it
        var body = """
            {"leases":{"uat-it":{"holders":[{"session":"bc-stale","host":"builds","pid":3088520,"pidAlive":false,"acquiredAt":1,"units":1}]}},"stack":{"up":true,"healthy":true,"buildSha":"deadpid"}}
            """;
        var resp = await app.Client.PostAsync("/build/snapshot",
            new StringContent(body, Encoding.UTF8, "application/json"));
        resp.EnsureSuccessStatusCode();
        var problems = await app.Client.GetFromJsonAsync<JsonElement>("/build/problems");
        var fps = problems.EnumerateArray().Select(p => p.GetProperty("fingerprint").GetString()).ToList();
        Assert.Contains("build/uat-it/stale-holder", fps);
        _ = snap;
    }

    [Fact]
    public async Task Slow_Step_Opens_Problem_After_Norm_And_Inside_Norm_Does_Not()
    {
        // Unique step id so parallel facts cannot share a norm.
        var step = "health-slow-" + Guid.NewGuid().ToString("N")[..8];
        for (var i = 0; i < 3; i++)
        {
            await PostEvent(step, "end", durationMs: 1000, skipped: false);
        }
        await PostEvent(step, "end", durationMs: 1000, skipped: false);
        var inside = await app.Client.GetFromJsonAsync<JsonElement>("/build/problems");
        Assert.DoesNotContain(inside.EnumerateArray().Select(p => p.GetProperty("fingerprint").GetString()),
            fp => fp == $"build/{step}/slow");

        await PostEvent(step, "end", durationMs: 80_000, skipped: false);
        var after = await app.Client.GetFromJsonAsync<JsonElement>("/build/problems");
        var slow = after.EnumerateArray().FirstOrDefault(p => p.GetProperty("fingerprint").GetString() == $"build/{step}/slow");
        Assert.Equal($"build/{step}/slow", slow.GetProperty("fingerprint").GetString());
        Assert.Contains("durationMs=80000", slow.GetProperty("detail").GetString());
        Assert.Contains("medianMs=", slow.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Fewer_Than_Three_Successful_Samples_Does_Not_File_Slow()
    {
        var step = "seed-few-" + Guid.NewGuid().ToString("N")[..8];
        await PostEvent(step, "end", durationMs: 1000, skipped: false);
        await PostEvent(step, "end", durationMs: 90_000, skipped: false);
        var problems = await app.Client.GetFromJsonAsync<JsonElement>("/build/problems");
        Assert.DoesNotContain(problems.EnumerateArray().Select(p => p.GetProperty("fingerprint").GetString()),
            fp => fp == $"build/{step}/slow");
    }

    [Fact]
    public async Task Skipped_Samples_Do_Not_Enter_The_Norm()
    {
        var step = "image-skip-" + Guid.NewGuid().ToString("N")[..8];
        await PostEvent(step, "end", durationMs: 10, skipped: true);
        await PostEvent(step, "end", durationMs: 10, skipped: true);
        await PostEvent(step, "end", durationMs: 10, skipped: true);
        await PostEvent(step, "end", durationMs: 90_000, skipped: false);
        var problems = await app.Client.GetFromJsonAsync<JsonElement>("/build/problems");
        Assert.DoesNotContain(problems.EnumerateArray().Select(p => p.GetProperty("fingerprint").GetString()),
            fp => fp == $"build/{step}/slow");
    }

    [Fact]
    public async Task Retention_Keeps_At_Most_500_Rows_Per_Step_And_Reports_Last_Prune()
    {
        var step = "retain-" + Guid.NewGuid().ToString("N")[..8];
        var store = app.Get<AgentHQ.Infrastructure.Stores.IBuildStore>();
        var oldTs = DateTimeOffset.UtcNow.AddDays(-15).ToUnixTimeMilliseconds();
        await store.InsertEventAsync(new AgentHQ.Infrastructure.Stores.BuildStepEventRow
        {
            Step = step, Phase = "end", Session = "retain", Ts = oldTs, DurationMs = 5, Skipped = 1,
            Payload = "{}"
        });
        for (var i = 0; i < 501; i++)
        {
            await store.InsertEventAsync(new AgentHQ.Infrastructure.Stores.BuildStepEventRow
            {
                Step = step, Phase = "end", Session = "retain",
                Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), DurationMs = 5, Skipped = 1,
                Payload = "{}"
            });
        }
        await PostEvent(step, "end", durationMs: 5, skipped: true);
        Assert.True(await store.CountEventsForStepAsync(step) <= 500);
        var health = await app.Client.GetFromJsonAsync<JsonElement>("/health");
        Assert.True(health.GetProperty("build").TryGetProperty("lastPruneAt", out var prune));
        Assert.False(string.IsNullOrWhiteSpace(prune.GetString()));
        _ = JsonOpts;
    }

    [Fact]
    public async Task Event_Ingest_LeaseAcquire_And_Health_Durations()
    {
        await PostEvent("lease-acquire", "start", durationMs: null, skipped: false);
        await PostEvent("lease-acquire", "end", durationMs: 42, skipped: false);
        await PostEvent("health", "start", durationMs: null, skipped: false);
        await PostEvent("health", "end", durationMs: 17, skipped: false);
        var status = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
        var steps = status.GetProperty("recentSteps").EnumerateArray()
            .Select(s => s.GetProperty("step").GetString()).ToList();
        Assert.Contains("lease-acquire", steps);
        Assert.Contains("health", steps);
    }

    [Fact]
    public async Task Phantom_Wait_Past_Deadline_Is_Not_Listed()
    {
        var session = "phantom-" + Guid.NewGuid().ToString("N")[..8];
        var resource = "uat-it-2";
        var oldTs = DateTimeOffset.UtcNow.AddSeconds(-(BuildService.OpenStartMaxAgeSeconds + 30)).ToUnixTimeMilliseconds();
        await PostEvent("lease-wait", "start", durationMs: null, skipped: false,
            session: session, resource: resource, ts: oldTs);
        await PostEmptyHoldersSnapshot();

        var status = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
        Assert.DoesNotContain(status.GetProperty("waiters").EnumerateArray(),
            w => w.GetProperty("session").GetString() == session
                 && w.GetProperty("resource").GetString() == resource);
        if (status.GetProperty("currentStep").ValueKind == JsonValueKind.Object)
            Assert.NotEqual(session, status.GetProperty("currentStep").GetProperty("session").GetString());
    }

    [Fact]
    public async Task Live_Wait_Younger_Than_Deadline_Still_Lists_Without_Holder()
    {
        var session = "livewait-" + Guid.NewGuid().ToString("N")[..8];
        var resource = "uat-image-build";
        var youngTs = DateTimeOffset.UtcNow.AddSeconds(-30).ToUnixTimeMilliseconds();
        await PostEmptyHoldersSnapshot();
        await PostEvent("lease-wait", "start", durationMs: null, skipped: false,
            session: session, resource: resource, ts: youngTs);

        var status = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
        Assert.Contains(status.GetProperty("waiters").EnumerateArray(),
            w => w.GetProperty("session").GetString() == session
                 && w.GetProperty("resource").GetString() == resource);

        await PostEvent("lease-wait", "end", durationMs: 30_000, skipped: false,
            session: session, resource: resource);
    }

    [Fact]
    public async Task Acquire_End_On_Other_Resource_Does_Not_Close_Stuck_Acquire()
    {
        var session = "pair-" + Guid.NewGuid().ToString("N")[..8];
        var stuckTs = DateTimeOffset.UtcNow.AddSeconds(-20).ToUnixTimeMilliseconds();
        await PostEvent("lease-acquire", "start", durationMs: null, skipped: false,
            session: session, resource: "testdb-budget", ts: stuckTs);
        await PostEvent("lease-acquire", "start", durationMs: null, skipped: false,
            session: session, resource: "uat-it-2");
        await PostEvent("lease-acquire", "end", durationMs: 15, skipped: false,
            session: session, resource: "uat-it-2");

        var status = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
        var current = status.GetProperty("currentStep");
        Assert.Equal(JsonValueKind.Object, current.ValueKind);
        Assert.Equal("lease-acquire", current.GetProperty("step").GetString());
        Assert.Equal(session, current.GetProperty("session").GetString());
        Assert.Equal("testdb-budget", current.GetProperty("resource").GetString());

        await PostEvent("lease-acquire", "end", durationMs: 25, skipped: false,
            session: session, resource: "testdb-budget");
    }

    [Fact]
    public async Task Fifo_One_End_Leaves_Newer_Same_Key_Start_Open()
    {
        var session = "fifo-" + Guid.NewGuid().ToString("N")[..8];
        var resource = "tv";
        var olderTs = DateTimeOffset.UtcNow.AddSeconds(-40).ToUnixTimeMilliseconds();
        var newerTs = DateTimeOffset.UtcNow.AddSeconds(-10).ToUnixTimeMilliseconds();
        await PostEvent("lease-acquire", "start", durationMs: null, skipped: false,
            session: session, resource: resource, ts: olderTs);
        await PostEvent("lease-acquire", "start", durationMs: null, skipped: false,
            session: session, resource: resource, ts: newerTs);
        await PostEvent("lease-acquire", "end", durationMs: 12, skipped: false,
            session: session, resource: resource);

        var status = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
        var current = status.GetProperty("currentStep");
        Assert.Equal(JsonValueKind.Object, current.ValueKind);
        Assert.Equal(session, current.GetProperty("session").GetString());
        Assert.Equal(resource, current.GetProperty("resource").GetString());
        var startedAt = DateTimeOffset.Parse(current.GetProperty("startedAt").GetString()!);
        Assert.True(startedAt.ToUnixTimeMilliseconds() >= newerTs - 5,
            "newer same-key start must stay open after one end");

        await PostEvent("lease-acquire", "end", durationMs: 20, skipped: false,
            session: session, resource: resource);
    }

    [Fact]
    public async Task Holder_Closes_Leftover_Acquire_Even_When_Pid_Dead()
    {
        var session = "holder-" + Guid.NewGuid().ToString("N")[..8];
        var resource = "testdb-budget";
        await PostEvent("lease-acquire", "start", durationMs: null, skipped: false,
            session: session, resource: resource);
        var body = "{\"leases\":{\"testdb-budget\":{\"holders\":[{\"session\":\"" + session
                   + "\",\"host\":\"legion\",\"pid\":3152931,\"pidAlive\":false,\"acquiredAt\":1,\"units\":1}]}},"
                   + "\"stack\":{\"up\":true,\"healthy\":true,\"buildSha\":\"holderclose\"}}";
        var resp = await app.Client.PostAsync("/build/snapshot",
            new StringContent(body, Encoding.UTF8, "application/json"));
        resp.EnsureSuccessStatusCode();

        var status = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
        if (status.GetProperty("currentStep").ValueKind == JsonValueKind.Object)
        {
            var current = status.GetProperty("currentStep");
            Assert.False(current.GetProperty("session").GetString() == session
                         && current.GetProperty("resource").GetString() == resource,
                "leftover acquire with a holder present must not stay currentStep");
        }

        await PostEvent("lease-acquire", "end", durationMs: 9, skipped: false,
            session: session, resource: resource);
    }

    [Fact]
    public async Task Recent_Steps_Include_Resource()
    {
        var session = "recentres-" + Guid.NewGuid().ToString("N")[..8];
        await PostEvent("lease-acquire", "start", durationMs: null, skipped: false,
            session: session, resource: "testdb-budget");
        await PostEvent("lease-acquire", "end", durationMs: 11, skipped: false,
            session: session, resource: "testdb-budget");
        await PostEvent("lease-acquire", "start", durationMs: null, skipped: false,
            session: session, resource: "uat-it-2");
        await PostEvent("lease-acquire", "end", durationMs: 13, skipped: false,
            session: session, resource: "uat-it-2");
        await PostEvent("health", "end", durationMs: 4, skipped: false, session: session);

        var status = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
        var rows = status.GetProperty("recentSteps").EnumerateArray()
            .Where(s => s.GetProperty("session").GetString() == session)
            .ToList();
        Assert.Contains(rows, s =>
            s.GetProperty("step").GetString() == "lease-acquire"
            && s.GetProperty("phase").GetString() == "end"
            && s.GetProperty("resource").GetString() == "testdb-budget");
        Assert.Contains(rows, s =>
            s.GetProperty("step").GetString() == "lease-acquire"
            && s.GetProperty("phase").GetString() == "end"
            && s.GetProperty("resource").GetString() == "uat-it-2");
        Assert.Contains(rows, s =>
            s.GetProperty("step").GetString() == "health"
            && s.TryGetProperty("resource", out var res)
            && res.GetString() == "");
    }

    [Fact]
    public async Task Live_Acquire_Without_Holder_Stays_CurrentStep()
    {
        var session = "liveacq-" + Guid.NewGuid().ToString("N")[..8];
        var resource = "live-nas";
        await PostEmptyHoldersSnapshot();
        await PostEvent("lease-acquire", "start", durationMs: null, skipped: false,
            session: session, resource: resource);

        var status = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
        var current = status.GetProperty("currentStep");
        Assert.Equal(JsonValueKind.Object, current.ValueKind);
        Assert.Equal("lease-acquire", current.GetProperty("step").GetString());
        Assert.Equal(session, current.GetProperty("session").GetString());
        Assert.Equal(resource, current.GetProperty("resource").GetString());

        await PostEvent("lease-acquire", "end", durationMs: 8, skipped: false,
            session: session, resource: resource);
    }

    [Fact]
    public async Task InProgress_Slow_Clears_When_Open_Start_Gone()
    {
        var waitStep = "lease-wait";
        var seedStep = "seed";
        for (var i = 0; i < 3; i++)
        {
            await PostEvent(waitStep, "end", durationMs: 1000, skipped: false, session: "norm-wait");
            await PostEvent(seedStep, "end", durationMs: 1000, skipped: false, session: "norm-seed");
        }

        var waitSession = "slowwait-" + Guid.NewGuid().ToString("N")[..8];
        var waitTs = DateTimeOffset.UtcNow.AddMilliseconds(-200_000).ToUnixTimeMilliseconds();
        await PostEvent(waitStep, "start", durationMs: null, skipped: false,
            session: waitSession, resource: "uat-it", ts: waitTs);
        var afterWait = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
        var waitSlow = afterWait.GetProperty("problems").EnumerateArray()
            .FirstOrDefault(p => p.GetProperty("fingerprint").GetString() == "build/lease-wait/slow");
        Assert.Equal("build/lease-wait/slow", waitSlow.GetProperty("fingerprint").GetString());
        Assert.Contains("inProgress=True", waitSlow.GetProperty("detail").GetString());

        // Close with an inside-norm duration so a finished slow row is not filed.
        await PostEvent(waitStep, "end", durationMs: 1000, skipped: false,
            session: waitSession, resource: "uat-it");
        var clearedWait = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
        Assert.DoesNotContain(clearedWait.GetProperty("problems").EnumerateArray()
                .Select(p => p.GetProperty("fingerprint").GetString()),
            fp => fp == "build/lease-wait/slow");

        var store = app.Get<AgentHQ.Infrastructure.Stores.IBuildStore>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await store.UpsertProblemAsync("build/seed/slow", "seed slower than recent norm",
            "durationMs=90000 medianMs=1000 samples=3 inProgress=True", now);
        var seedSession = "slowseed-" + Guid.NewGuid().ToString("N")[..8];
        var seedTs = DateTimeOffset.UtcNow.AddSeconds(-(BuildService.OpenStartMaxAgeSeconds + 60)).ToUnixTimeMilliseconds();
        await PostEvent(seedStep, "start", durationMs: null, skipped: false,
            session: seedSession, ts: seedTs);
        var afterSeed = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
        Assert.DoesNotContain(afterSeed.GetProperty("problems").EnumerateArray()
                .Select(p => p.GetProperty("fingerprint").GetString()),
            fp => fp == "build/seed/slow");

        await PostEvent(seedStep, "end", durationMs: 90_000, skipped: false, session: "norm-seed");
        var finished = await app.Client.GetFromJsonAsync<JsonElement>("/build/problems");
        var seedSlow = finished.EnumerateArray()
            .FirstOrDefault(p => p.GetProperty("fingerprint").GetString() == "build/seed/slow");
        Assert.Equal("build/seed/slow", seedSlow.GetProperty("fingerprint").GetString());
        Assert.Contains("inProgress=False", seedSlow.GetProperty("detail").GetString());
        Assert.Contains("durationMs=90000", seedSlow.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Pause_Build_Records_Receipt_And_Never_Grants_A_Slot()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(app.Client.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, app.Client);
        await using var client = await McpClient.CreateAsync(transport);
        var result = await client.CallToolAsync("pause_build", new Dictionary<string, object?>
        {
            ["requestId"] = "req-" + Guid.NewGuid().ToString("N")[..8],
            ["scope"] = "fleet",
            ["actor"] = "build-test",
            ["reason"] = "s2-compat",
            ["expectedEpoch"] = 1
        });
        var text = result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().First().Text;
        using var doc = JsonDocument.Parse(text);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("routed").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("applied").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("grantedSlot").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("commandId").GetString()));
    }

    [Fact]
    public async Task Mcp_Catalog_Includes_Build_Tools()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(app.Client.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, app.Client);
        await using var client = await McpClient.CreateAsync(transport);
        var names = (await client.ListToolsAsync()).Select(t => t.Name).ToHashSet();
        Assert.Contains("get_build_status", names);
        Assert.Contains("list_build_problems", names);
        Assert.Contains("get_events", names);
        Assert.Contains("pause_build", names);
        Assert.Contains("resume_build", names);
        Assert.Contains("cancel_build", names);
        var overview = await client.CallToolAsync("get_overview", new Dictionary<string, object?>());
        var text = overview.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().First().Text;
        using var doc = JsonDocument.Parse(text);
        Assert.True(doc.RootElement.TryGetProperty("build", out _));
    }

    [Fact]
    public async Task Legacy_Event_Is_Incomplete_And_Start_Appears_In_GetEvents()
    {
        var session = "legacy-" + Guid.NewGuid().ToString("N")[..8];
        var before = await app.Client.GetFromJsonAsync<JsonElement>("/overview");
        var since = before.GetProperty("lastEventSeq").GetInt64();
        await PostEvent("health", "start", durationMs: null, skipped: false, session: session);
        try
        {
            var status = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
            var store = app.Get<AgentHQ.Infrastructure.Stores.IBuildStore>();
            var stored = (await store.ListEventsAsync("health", 200))
                .First(e => e.Session == session && e.Phase == "start");
            Assert.True(BuildEventPayloadIncomplete(stored.Payload));
            Assert.True(status.TryGetProperty("diagnosis", out var diagnosis));
            Assert.True(diagnosis.TryGetProperty("paused", out _));
            Assert.True(diagnosis.TryGetProperty("retainedDemo", out _));

            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(app.Client.BaseAddress!, "/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp
            }, app.Client);
            await using var client = await McpClient.CreateAsync(transport);
            var events = await client.CallToolAsync("get_events", new Dictionary<string, object?>
            {
                ["sinceSeq"] = since,
                ["types"] = "build.step"
            });
            var eventsText = events.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().First().Text;
            Assert.Contains(session, eventsText);
            Assert.Contains("start", eventsText);
        }
        finally
        {
            await PostEvent("health", "end", durationMs: 5, skipped: false, session: session);
        }
    }

    [Fact]
    public async Task OperationId_Pairs_Missing_End_And_Older_Start_Does_Not_Reopen()
    {
        var session = "opid-" + Guid.NewGuid().ToString("N")[..8];
        var op = "op-" + Guid.NewGuid().ToString("N")[..8];
        var startTs = DateTimeOffset.UtcNow.AddSeconds(-20).ToUnixTimeMilliseconds();
        await PostV2("seed", "end", session, op, durationMs: 12, ts: startTs + 5000);
        await PostV2("seed", "start", session, op, durationMs: null, ts: startTs);

        var status = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
        if (status.GetProperty("currentStep").ValueKind == JsonValueKind.Object)
        {
            var current = status.GetProperty("currentStep");
            Assert.False(current.GetProperty("session").GetString() == session,
                "older start must not reopen a terminal operation");
        }
        var store = app.Get<AgentHQ.Infrastructure.Stores.IBuildStore>();
        var stored = (await store.ListEventsAsync("seed", 200))
            .Where(e => e.Session == session)
            .ToList();
        Assert.Contains(stored, e => e.Payload.Contains(op) && e.Payload.Contains("\"incomplete\":false"));
    }

    private static bool BuildEventPayloadIncomplete(string payload)
    {
        using var doc = JsonDocument.Parse(payload);
        return doc.RootElement.TryGetProperty("incomplete", out var flag) && flag.GetBoolean();
    }

    [Fact]
    public async Task Duplicate_EventId_Is_Ignored()
    {
        var session = "dup-" + Guid.NewGuid().ToString("N")[..8];
        var eventId = Guid.NewGuid().ToString();
        var body = new Dictionary<string, object?>
        {
            ["schema"] = "build-events/v2",
            ["step"] = "health",
            ["phase"] = "end",
            ["session"] = session,
            ["host"] = "test",
            ["durationMs"] = 9,
            ["eventId"] = eventId,
            ["operationId"] = "dup-op-" + session
        };
        var first = await app.Client.PostAsJsonAsync("/build/events", body);
        first.EnsureSuccessStatusCode();
        var second = await app.Client.PostAsJsonAsync("/build/events", body);
        second.EnsureSuccessStatusCode();
        var json = await second.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.GetProperty("duplicate").GetBoolean());
        var store = app.Get<AgentHQ.Infrastructure.Stores.IBuildStore>();
        var rows = (await store.ListEventsAsync("health", 200))
            .Where(e => e.Session == session).ToList();
        Assert.Single(rows);
    }

    [Fact]
    public async Task Snapshot_Diagnosis_Shows_Leftover_Testdb_And_Unknown_Demo()
    {
        var body = """
            {"schema":"build-snapshot/v2","leases":{"testdb-budget":{"holders":[{"session":"bc-left","host":"legion","pid":9,"pidAlive":false,"leftover":true,"releaseOverdue":true,"acquiredAt":1}]},"testdb-shared":{"holders":[]}},"stack":{"up":true,"healthy":true,"buildSha":"diag"},"heartbeat":{"progress":"unknown","eta":"unknown"},"diagnosis":{"paused":{"state":"unknown"},"quarantined":{"state":"unknown"},"alreadyPushedDeploymentOutstanding":{"state":"unknown"},"pendingDelivery":{"state":"pending","pendingEvents":2},"leftoverTestdb":[{"resource":"testdb-budget","session":"bc-left","releaseOverdue":true}],"retainedDemo":{"state":"unknown","reason":"no-durable-capture-dir"}}}
            """;
        var resp = await app.Client.PostAsync("/build/snapshot",
            new StringContent(body, Encoding.UTF8, "application/json"));
        resp.EnsureSuccessStatusCode();
        var status = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
        var diagnosis = status.GetProperty("diagnosis");
        Assert.Equal("unknown", diagnosis.GetProperty("paused").GetProperty("state").GetString());
        Assert.Equal("pending", diagnosis.GetProperty("pendingDelivery").GetProperty("state").GetString());
        Assert.Equal("unknown", diagnosis.GetProperty("retainedDemo").GetProperty("state").GetString());
        Assert.Contains(diagnosis.GetProperty("leftoverTestdb").EnumerateArray(),
            h => h.GetProperty("session").GetString() == "bc-left");
        var holder = status.GetProperty("leases").GetProperty("testdb-budget").GetProperty("holders")[0];
        Assert.True(holder.GetProperty("leftover").GetBoolean());
        Assert.True(holder.GetProperty("releaseOverdue").GetBoolean());
    }

    private async Task PostV2(string step, string phase, string session, string operationId,
        long? durationMs, long ts)
    {
        var payload = new Dictionary<string, object?>
        {
            ["schema"] = "build-events/v2",
            ["step"] = step,
            ["phase"] = phase,
            ["session"] = session,
            ["host"] = "test",
            ["operationId"] = operationId,
            ["eventId"] = Guid.NewGuid().ToString(),
            ["ts"] = ts,
            ["incomplete"] = false
        };
        if (durationMs is not null) payload["durationMs"] = durationMs;
        var resp = await app.Client.PostAsJsonAsync("/build/events", payload);
        resp.EnsureSuccessStatusCode();
    }

    private async Task PostEvent(string step, string phase, long? durationMs, bool skipped,
        string? session = null, string? resource = null, long? ts = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["step"] = step,
            ["phase"] = phase,
            ["session"] = session ?? "build-test",
            ["host"] = "test",
            ["skipped"] = skipped
        };
        if (durationMs is not null) payload["durationMs"] = durationMs;
        if (!string.IsNullOrEmpty(resource)) payload["resource"] = resource;
        if (ts is not null) payload["ts"] = ts;
        var resp = await app.Client.PostAsJsonAsync("/build/events", payload);
        resp.EnsureSuccessStatusCode();
    }

    private async Task PostEmptyHoldersSnapshot()
    {
        var snap = new
        {
            leases = new Dictionary<string, object>
            {
                ["uat-it"] = new { holders = Array.Empty<object>() },
                ["uat-it-2"] = new { holders = Array.Empty<object>() },
                ["uat-image-build"] = new { holders = Array.Empty<object>() },
                ["testdb-budget"] = new { holders = Array.Empty<object>() },
                ["live-nas"] = new { holders = Array.Empty<object>() }
            },
            stack = new { up = true, healthy = true, buildSha = "empty-holders" }
        };
        var posted = await app.Client.PostAsJsonAsync("/build/snapshot", snap);
        posted.EnsureSuccessStatusCode();
    }
}

public class BuildAuthTests(AuthFixture app) : IClassFixture<AuthFixture>
{
    private const string LanIp = "192.168.0.77";

    private HttpClient AsRemote()
    {
        return new HttpClient(app.Host.GetTestServer().CreateHandler(
            ctx => ctx.Connection.RemoteIpAddress = IPAddress.Parse(LanIp)))
        { BaseAddress = app.Client.BaseAddress };
    }

    [Fact]
    public async Task Unauthenticated_Build_Ingest_On_NonLoopback_Is_401()
    {
        var client = AsRemote();
        var resp = await client.PostAsync("/build/events",
            new StringContent("""{"step":"health","phase":"start"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task Worker_Bearer_Build_Ingest_Is_403()
    {
        var identities = app.Get<AgentHQ.Infrastructure.Services.IdentityService>();
        if ((await identities.ListIdentitiesAsync()).All(i => i.Username != "worker-bot"))
            await identities.CreateIdentityAsync("worker-bot", "worker-pass-1", AgentHQ.Core.Auth.AuthRoles.Worker);
        var loginClient = AsRemote();
        var login = await loginClient.PostAsJsonAsync("/auth/login",
            new { username = "worker-bot", password = "worker-pass-1", grant = "token" });
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        var client = AsRemote();
        var msg = new HttpRequestMessage(HttpMethod.Post, "/build/events")
        {
            Content = new StringContent("""{"step":"health","phase":"start"}""", Encoding.UTF8, "application/json")
        };
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var resp = await client.SendAsync(msg);
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }
}
