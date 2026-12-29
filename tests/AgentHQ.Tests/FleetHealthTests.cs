using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// Fleet-health slice 1: the half-hour report ingest contract, the bounded latest-per-source
/// store, and the get_fleet_health read shape. Every test boots its own in-memory host so
/// "no report yet" is deterministic; the MCP assertions go through the real streamable-HTTP
/// client (same path OpenClaw and the PM loop use).
/// </summary>
public class FleetHealthTests
{
    private static async Task<AgentHQApp> StartAsync()
    {
        var app = new AgentHQApp { StartWatchers = false };
        await app.InitializeAsync();
        return app;
    }

    private static async Task<JsonElement> PostReportAsync(AgentHQApp app, object report)
    {
        var resp = await app.Client.PostAsJsonAsync("/fleet/health", report);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.OK, $"POST /fleet/health -> {(int)resp.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<JsonElement> GetHealthAsync(AgentHQApp app) =>
        await app.Client.GetFromJsonAsync<JsonElement>("/fleet/health");

    private static async Task<JsonElement> CallGetFleetHealthAsync(AgentHQApp app)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(app.Client.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, app.Client);
        await using var client = await McpClient.CreateAsync(transport);
        var result = await client.CallToolAsync("get_fleet_health", new Dictionary<string, object?>());
        var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static object HealthyReport(string? source, long reportedAt) => new
    {
        schema = "fleet-health-report/v1",
        source,
        reportedAt,
        runner = new
        {
            online = true, selfHostedCount = 2, onlineCount = 2,
            offline = Array.Empty<string>(), detail = "all self-hosted runners online"
        },
        deployQueue = new
        {
            activeRuns = 1, oldestQueuedAgeSeconds = 45, stuck = false,
            stuckRuns = Array.Empty<object>()
        },
        ticketLease = new { ok = true, mismatches = Array.Empty<object>() },
        problems = Array.Empty<object>()
    };

    [Fact]
    public async Task No_Report_Is_Unknown_Not_Healthy()
    {
        var app = await StartAsync();
        try
        {
            var health = await GetHealthAsync(app);
            Assert.Equal(FleetHealthService.ReadSchema, health.GetProperty("schema").GetString());
            Assert.Equal("unknown", health.GetProperty("state").GetString());
            Assert.False(health.GetProperty("stale").GetBoolean());
            Assert.False(health.TryGetProperty("reportedAt", out var reported) && reported.ValueKind != JsonValueKind.Null);
            Assert.Equal(0, health.GetProperty("problemCount").GetInt32());
            Assert.Equal(["runner", "deployQueue", "ticketLease"],
                health.GetProperty("unknownChecks").EnumerateArray().Select(e => e.GetString()!).ToArray());
            Assert.Equal("unknown", health.GetProperty("runner").GetProperty("status").GetString());
            Assert.Equal("unknown", health.GetProperty("deployQueue").GetProperty("status").GetString());
            Assert.Equal("unknown", health.GetProperty("ticketLease").GetProperty("status").GetString());

            // The MCP tool returns the same shape (plain camelCase property names, no wrapper).
            var mcp = await CallGetFleetHealthAsync(app);
            Assert.Equal("unknown", mcp.GetProperty("state").GetString());
            Assert.Equal(0, mcp.GetProperty("problemCount").GetInt32());
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Healthy_Report_RoundTrips_And_Reads_Healthy()
    {
        var app = await StartAsync();
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var accepted = await PostReportAsync(app, HealthyReport("nastv-build-health", now));
            Assert.True(accepted.GetProperty("ok").GetBoolean());
            Assert.Equal("nastv-build-health", accepted.GetProperty("source").GetString());
            Assert.True(accepted.TryGetProperty("reportedAt", out _));

            var health = await GetHealthAsync(app);
            Assert.Equal("healthy", health.GetProperty("state").GetString());
            Assert.False(health.GetProperty("stale").GetBoolean());
            Assert.Equal("nastv-build-health", health.GetProperty("source").GetString());
            Assert.Equal(FleetHealthService.ReadSchema, health.GetProperty("schema").GetString());
            Assert.InRange(health.GetProperty("ageSeconds").GetInt64(), 0L, 60L);
            Assert.Equal((long)FleetHealthService.DefaultStaleAfter.TotalSeconds,
                health.GetProperty("staleAfterSeconds").GetInt64());
            Assert.Empty(health.GetProperty("unknownChecks").EnumerateArray());

            var runner = health.GetProperty("runner");
            Assert.Equal("ok", runner.GetProperty("status").GetString());
            Assert.True(runner.GetProperty("online").GetBoolean());
            Assert.Equal(2, runner.GetProperty("selfHostedCount").GetInt32());
            Assert.Equal(2, runner.GetProperty("onlineCount").GetInt32());
            Assert.Equal("all self-hosted runners online", runner.GetProperty("detail").GetString());

            var deploy = health.GetProperty("deployQueue");
            Assert.Equal("ok", deploy.GetProperty("status").GetString());
            Assert.Equal(1, deploy.GetProperty("activeRuns").GetInt32());
            Assert.Equal(45, deploy.GetProperty("oldestQueuedAgeSeconds").GetInt32());
            Assert.False(deploy.GetProperty("stuck").GetBoolean());
            Assert.Empty(deploy.GetProperty("stuckRuns").EnumerateArray());

            var ticket = health.GetProperty("ticketLease");
            Assert.Equal("ok", ticket.GetProperty("status").GetString());
            Assert.True(ticket.GetProperty("ok").GetBoolean());
            Assert.Empty(ticket.GetProperty("mismatches").EnumerateArray());
            Assert.Equal(0, health.GetProperty("problemCount").GetInt32());

            // MCP path returns the same healthy picture.
            var mcp = await CallGetFleetHealthAsync(app);
            Assert.Equal("healthy", mcp.GetProperty("state").GetString());
            Assert.True(mcp.GetProperty("runner").GetProperty("online").GetBoolean());
            Assert.Equal("ok", mcp.GetProperty("ticketLease").GetProperty("status").GetString());
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Degraded_Report_Surfaces_Runner_Deploy_And_Ticket_Problems()
    {
        var app = await StartAsync();
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var report = new
            {
                schema = "fleet-health-report/v1",
                source = "nastv-build-health",
                reportedAt = now,
                runner = new
                {
                    online = false, selfHostedCount = 2, onlineCount = 1,
                    offline = new[] { "nastv-builds" }
                },
                deployQueue = new
                {
                    activeRuns = 2, oldestQueuedAgeSeconds = 1900, stuck = true,
                    stuckRuns = new[]
                    {
                        new { id = "52449999999", sha = "abc123", ageSeconds = 1900, status = "queued" }
                    }
                },
                ticketLease = new
                {
                    ok = false,
                    mismatches = new[]
                    {
                        new { kind = "lease-holder-mismatch", detail = "resource=uat-it holder=Y ticket=X" }
                    }
                },
                problems = new[]
                {
                    new { kind = "runner-offline", detail = "runner=nastv-builds status=offline" },
                    new { kind = "deploy-queue-stuck", detail = "run=52449999999 ageSec=1900 queued=2" },
                    new { kind = "ticket-lease-mismatch", detail = "resource=uat-it holder=Y ticket=X" }
                }
            };
            await PostReportAsync(app, report);

            var health = await GetHealthAsync(app);
            Assert.Equal("degraded", health.GetProperty("state").GetString());
            Assert.False(health.GetProperty("stale").GetBoolean());
            Assert.Equal(3, health.GetProperty("problemCount").GetInt32());
            Assert.Equal(3, health.GetProperty("problems").GetArrayLength());

            var runner = health.GetProperty("runner");
            Assert.Equal("problem", runner.GetProperty("status").GetString());
            Assert.False(runner.GetProperty("online").GetBoolean());
            Assert.Equal(["nastv-builds"],
                runner.GetProperty("offline").EnumerateArray().Select(e => e.GetString()!).ToArray());

            var deploy = health.GetProperty("deployQueue");
            Assert.Equal("stuck", deploy.GetProperty("status").GetString());
            Assert.Equal(2, deploy.GetProperty("activeRuns").GetInt32());
            Assert.Equal(1900, deploy.GetProperty("oldestQueuedAgeSeconds").GetInt32());
            Assert.True(deploy.GetProperty("stuck").GetBoolean());
            var stuck = Assert.Single(deploy.GetProperty("stuckRuns").EnumerateArray());
            Assert.Equal("52449999999", stuck.GetProperty("id").GetString());
            Assert.Equal("abc123", stuck.GetProperty("sha").GetString());
            Assert.Equal(1900, stuck.GetProperty("ageSeconds").GetInt32());
            Assert.Equal("queued", stuck.GetProperty("status").GetString());

            var ticket = health.GetProperty("ticketLease");
            Assert.Equal("mismatch", ticket.GetProperty("status").GetString());
            Assert.False(ticket.GetProperty("ok").GetBoolean());
            var mismatch = Assert.Single(ticket.GetProperty("mismatches").EnumerateArray());
            Assert.Equal("lease-holder-mismatch", mismatch.GetProperty("kind").GetString());
            Assert.Contains("resource=uat-it", mismatch.GetProperty("detail").GetString());
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Stale_Report_Is_Stale_And_Exposes_Age()
    {
        var app = await StartAsync();
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await PostReportAsync(app, HealthyReport("nastv-build-health", now - (long)TimeSpan.FromHours(2).TotalMilliseconds));

            var health = await GetHealthAsync(app);
            Assert.Equal("stale", health.GetProperty("state").GetString());
            Assert.True(health.GetProperty("stale").GetBoolean());
            Assert.True(health.GetProperty("ageSeconds").GetInt64() >= 7200);
            Assert.Equal((long)FleetHealthService.DefaultStaleAfter.TotalSeconds,
                health.GetProperty("staleAfterSeconds").GetInt64());
            // Old data is still reported for diagnosis, but labelled stale.
            Assert.True(health.GetProperty("runner").GetProperty("online").GetBoolean());
            Assert.Equal("ok", health.GetProperty("runner").GetProperty("status").GetString());
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Partial_Report_Leaves_Unreported_Checks_Unknown()
    {
        var app = await StartAsync();
        try
        {
            await PostReportAsync(app, new
            {
                schema = "fleet-health-report/v1",
                reportedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                runner = new { online = true, selfHostedCount = 2, onlineCount = 2 }
            });

            var health = await GetHealthAsync(app);
            Assert.Equal("unknown", health.GetProperty("state").GetString());
            Assert.Equal("ok", health.GetProperty("runner").GetProperty("status").GetString());
            Assert.Equal("unknown", health.GetProperty("deployQueue").GetProperty("status").GetString());
            Assert.Equal("unknown", health.GetProperty("ticketLease").GetProperty("status").GetString());
            Assert.Equal(["deployQueue", "ticketLease"],
                health.GetProperty("unknownChecks").EnumerateArray().Select(e => e.GetString()!).ToArray());
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Report_Without_ReportedAt_Uses_Server_Time_And_Default_Source()
    {
        var app = await StartAsync();
        try
        {
            await PostReportAsync(app, new
            {
                schema = "fleet-health-report/v1",
                runner = new { online = true }
            });

            var health = await GetHealthAsync(app);
            Assert.Equal(FleetHealthService.DefaultSource, health.GetProperty("source").GetString());
            Assert.True(health.TryGetProperty("reportedAt", out var reported));
            Assert.Equal(JsonValueKind.String, reported.ValueKind);
            Assert.True(DateTimeOffset.TryParse(reported.GetString(), out _));
            Assert.True(health.GetProperty("ageSeconds").GetInt64() < 60);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Invalid_Reports_Are_Rejected_With_400()
    {
        var app = await StartAsync();
        try
        {
            object[] bad =
            [
                new { schema = "other/v1", runner = new { online = true } },
                new { schema = "fleet-health-report/v1", runner = new { online = "yes" } },
                new { schema = "fleet-health-report/v1" },
                new
                {
                    schema = "fleet-health-report/v1",
                    reportedAt = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeMilliseconds(),
                    runner = new { online = true }
                },
                new { schema = "fleet-health-report/v1", source = "bad source!", runner = new { online = true } },
                new { schema = "fleet-health-report/v1", deployQueue = new { stuck = "no" } }
            ];
            foreach (var report in bad)
            {
                var resp = await app.Client.PostAsJsonAsync("/fleet/health", report);
                Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
                var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
                Assert.False(body.GetProperty("ok").GetBoolean());
                Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("error").GetString()));
            }

            // Rejected reports leave the host with no report (still explicitly unknown).
            var health = await GetHealthAsync(app);
            Assert.Equal("unknown", health.GetProperty("state").GetString());
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Store_Is_Bounded_To_Latest_Sources()
    {
        var app = await StartAsync();
        try
        {
            var baseMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 100_000;
            for (var i = 0; i < 55; i++)
                await PostReportAsync(app, HealthyReport($"src-{i:00}", baseMs + i * 1000));

            var rows = await app.Get<IFleetHealthStore>().ListLatestAsync(100);
            Assert.Equal(FleetHealthStore.KeepSources, rows.Count);
            Assert.Equal("src-54", rows[0].Source);
            Assert.DoesNotContain(rows, r => r.Source == "src-00");

            var health = await GetHealthAsync(app);
            Assert.Equal("src-54", health.GetProperty("source").GetString());
            Assert.Equal("healthy", health.GetProperty("state").GetString());
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
