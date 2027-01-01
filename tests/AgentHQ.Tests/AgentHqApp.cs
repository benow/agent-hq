using System.Net.Http.Json;
using System.Text.Json;
using AgentHQ.Api;
using AgentHQ.Infrastructure;
using AgentHQ.Infrastructure.Events;
using ILogger = Serilog.ILogger;
using AgentHQ.Core.Events;
using AgentHQ.Infrastructure.Stores;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Serilog;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// Full in-memory host on temp directories: synthetic zcode db, a real repository working
/// tree with docs/plans/, real FileSystemWatchers. Tests trigger watchers by writing files
/// and poll time-boxed instead of sleeping blindly.
/// </summary>
public class AgentHQApp : IAsyncLifetime
{
    // Repositories are keyed by the synthetic zcode db's session.directory, so each test class
    // (own fixture instance) must own its own directory tree: xUnit runs classes in parallel.
    public string RootDir { get; } = Path.Combine(Path.GetTempPath(), "agenthq-it-" + Guid.NewGuid().ToString("N"));
    public string ZCodeRoot { get; } = "/tmp/agenthq-it/zcode-" + Guid.NewGuid().ToString("N");
    public string OtherZCodeRoot { get; } = "/tmp/agenthq-it/zcode-b-" + Guid.NewGuid().ToString("N");
    public string RepoRoot => ZCodeRoot;
    public string PlansDir => Path.Combine(RepoRoot, "docs", "plans");
    public ZCodeFixture ZCode { get; } = new();
    public WebApplication Host { get; private set; } = null!;
    public HttpClient Client { get; private set; } = null!;
    public string AgentHqDbPath => Path.Combine(RootDir, "bridge.sqlite");

    public static readonly ILogger Log = new LoggerConfiguration().MinimumLevel.Warning()
        .WriteTo.Sink(new XunitLogSink()).CreateLogger();

    /// <summary>Process-wide environment overrides for this in-memory host (Exchange options are
    /// read once, in BuildAsync). Reverted when the host is disposed.</summary>
    private readonly Dictionary<string, string?> _savedEnvironment = new();

    /// <summary>When set, the host boots its stores on PostgreSQL instead of SQLite
    /// (Testcontainers-backed tests). Never via process env — classes run in parallel.</summary>
    public string? DbProvider { get; init; }
    public string? PgConnStr { get; init; }

    /// <summary>First-start admin bootstrap and the trusted-edge token (auth, part 2) —
    /// passed through options, never process env, so parallel classes stay isolated.</summary>
    public string? AdminUser { get; init; }
    public string? AdminPassword { get; init; }
    public string? EdgeToken { get; init; }

    /// <summary>Auth-fixture hosts turn the ZCode watcher off: they never touch sessions and
    /// the full-suite parallel run is right at the 128-instance inotify budget (lessons.md).</summary>
    public bool StartWatchers { get; init; } = true;

    /// <summary>Spoke-mode host (part 4): set the hub URL the spoke forwards to, a client
    /// factory so an in-memory hub can answer the spoke's HTTP (production builds a real
    /// client), and a shortened heartbeat for tests. Spoke mode itself is chosen by the
    /// AGENTHQ_HUB_URL environment, which InitializeAsync sets from SpokeHubUrl.</summary>
    public string? SpokeHubUrl { get; init; }
    /// <summary>Explicit plan-projection options for this in-memory host; defaults to disabled
    /// so process environment never enables an engine run inside another test (tests construct
    /// options explicitly, per contract §E.1).</summary>
    public AgentHQ.Models.PlanProjectionOptions? PlanProjection { get; init; }
    public Func<string, HttpClient>? SpokeHttpClientFactory { get; init; }
    public TimeSpan? SpokeHeartbeatInterval { get; init; }
    /// <summary>Build the host but do not start it: an unstarted hub answers nothing — the
    /// hub-down phase of the spoke degradation tests.</summary>
    public bool DeferStart { get; init; }
    /// <summary>Per-host logger override (a spoke fixture wants Debug-level forwarder
    /// traces that the class-wide Warning logger would hide).</summary>
    public Serilog.ILogger? HostLog { get; init; }
    public async Task StartAppAsync()
    {
        await Host.StartAsync();
        Client ??= Host.GetTestClient();
    }

    public void SetEnvironment(string name, string? value)
    {
        if (!_savedEnvironment.ContainsKey(name)) _savedEnvironment[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    public void ClearEnvironment(string name) => SetEnvironment(name, null);

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(PlansDir);
        Directory.CreateDirectory(RootDir);
        // Repository root must be the synthetic db's session.directory for cwd resolution.
        Directory.CreateDirectory(ZCodeRoot);
        Directory.CreateDirectory(OtherZCodeRoot);
        ZCode.RootA = ZCodeRoot;
        ZCode.RootB = OtherZCodeRoot;
        await ZCode.InitializeAsync();

        Host = await StartAsync();
        // Routed plan commands surface the spoke's result by bounded-waiting on the command
        // row (hq-close-stall). No test hosts a real spoke that posts results except the
        // routed-surfacing tests, which shorten/lengthen the window themselves; keep the
        // fallback 202 snappy for every other test.
        Host.Services.GetRequiredService<AgentHQ.Infrastructure.Services.FleetService>()
            .RoutedResultWait = TimeSpan.FromMilliseconds(700);
        // A deferred host has not started its TestServer yet; StartAppAsync creates the client.
        if (!DeferStart) Client ??= Host.GetTestClient();
    }

    public async Task<WebApplication> StartAsync(string? worktreesRoot = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var app = await AgentHqHost.BuildAsync(builder, new AgentHqOptions(AgentHqDbPath, ZCode.DbPath,
            StartWatchers: StartWatchers, DataDir: Path.Combine(RootDir, "data"), WorktreesRoot: worktreesRoot,
            DbProvider: DbProvider, PgConnStr: PgConnStr,
            AdminUser: AdminUser, AdminPassword: AdminPassword, EdgeToken: EdgeToken,
            SpokeHttpClientFactory: SpokeHttpClientFactory,
            SpokeHeartbeatInterval: SpokeHeartbeatInterval,
            SpokeHubUrl: SpokeHubUrl,
            PlanProjection: PlanProjection ?? new AgentHQ.Models.PlanProjectionOptions()), HostLog ?? Log);
        if (DeferStart) return app; // Client connects when StartAppAsync starts the host
        await app.StartAsync();
        return app;
    }

    public IServiceProvider Services => Host.Services;
    public T Get<T>() where T : notnull => Host.Services.GetRequiredService<T>();

    // ---- helpers ----

    public async Task<string> RegisterRepositoryAsync(string? rootPath = null)
    {
        var resp = await Client.PostAsJsonAsync("/repositories", new { rootPath = rootPath ?? RepoRoot });
        resp.EnsureSuccessStatusCode();
        var doc = await resp.Content.ReadFromJsonAsync<JsonElement>();
        return doc.GetProperty("id").GetString()!;
    }

    /// <summary>A fresh registered repository (with its own docs/plans) for tests that need digest
    /// isolation from their class-mates: the Exchange digest and role inbox are scoped by
    /// repository, so one repository per test keeps one test's mail out of another's assertions
    /// without a second host.</summary>
    public async Task<(string Id, string Root)> NewRepoAsync()
    {
        var root = Path.Combine(RootDir, "ex-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "docs", "plans"));
        return (await RegisterRepositoryAsync(root), root);
    }

    public async Task<JsonElement> SubmitPlanAsync(string name, string markdown,
        IReadOnlyList<string>? writeScope = null)
    {
        var resp = await Client.PostAsJsonAsync("/plans",
            new { repo = RepoRoot, name, markdown, writeScope });
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    public Task<HttpResponseMessage> HookAsync(string sessionId, string prompt, string? cwd = null) =>
        Client.PostAsJsonAsync("/hooks/zcode/prompts",
            new { session_id = sessionId, prompt, cwd = cwd ?? RepoRoot });

    public async Task<JsonElement> GetPlanAsync(string id) =>
        await Client.GetFromJsonAsync<JsonElement>($"/plans/{id}");

    public async Task<long> LastSeqAsync() => await Get<AgentHQ.Infrastructure.Events.IEventStore>().LastSeqAsync();

    public async Task<IReadOnlyList<AgentHqEvent>> EventsSinceAsync(long seq) =>
        await Get<AgentHQ.Infrastructure.Events.IEventStore>().ReadSinceAsync(seq);

    public static async Task<bool> WaitForAsync(Func<Task<bool>> condition, int timeoutMs = 8000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return true;
            await Task.Delay(50);
        }
        return false;
    }

    public async Task WaitForEventAsync(string type, long sinceSeq, int timeoutMs = 20000)
    {
        var ok = await WaitForAsync(async () =>
            (await EventsSinceAsync(sinceSeq)).Any(e => e.Type == type), timeoutMs);
        Assert.True(ok, $"timed out waiting for {type} after seq {sinceSeq}");
    }

    public static string PlanMarkdown(string goal = "Do the thing") => $"""
        # Plan
        User impact: Test fixture impact for {goal}
        Origin: test fixture

        ## Goal
        {goal}

        ## Context
        test

        ## Steps
        - [ ] step one
        - [ ] step two

        ## Verification Criteria
        - tests pass

        ## Documentation
        README

        ## Status Log
        """;

    public async Task DisposeAsync()
    {
        Client?.Dispose();
        // Let long-lived server work (MCP's streamable-HTTP sessions, SSE heartbeats) observe the
        // cancellation and unwind before the host is torn down; disposing mid-flight has caused an
        // intermittent runtime abort in the test host. Bounded so a stuck test cannot hang teardown.
        await Task.Delay(150);
        if (Host is not null)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await Host.StopAsync(stop.Token); } catch (OperationCanceledException) { }
            try { await Host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { }
        }
        await ZCode.DisposeAsync();
        foreach (var (name, value) in _savedEnvironment) Environment.SetEnvironmentVariable(name, value);
        try { Directory.Delete(RootDir, recursive: true); } catch { }
        try { Directory.Delete(ZCodeRoot, recursive: true); } catch { }
        try { Directory.Delete(OtherZCodeRoot, recursive: true); } catch { }
    }
}

/// <summary>
/// Captures everything logged through <see cref="AgentHQApp.Log"/> in memory. Console output is
/// invisible under the xUnit host, so a failing test that needs log evidence calls
/// <see cref="Drain"/> in its assertion message instead of fishing for output that never appears.
/// </summary>
public sealed class XunitLogSink : Serilog.Core.ILogEventSink
{
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();

    public void Emit(Serilog.Events.LogEvent logEvent) => _lines.Enqueue(
        logEvent.RenderMessage() + (logEvent.Exception is { } ex ? " :: " + ex : ""));

    /// <summary>Everything captured this process so far, clearing the buffer. Classes run in
    /// parallel, so lines from other classes may interleave.</summary>
    public static IReadOnlyList<string> Drain()
    {
        var all = _lines.ToArray();
        _lines.Clear();
        return all;
    }
}

/// <summary>Mocks a provider that returns nothing — used for isolated store tests.</summary>
public static class EmptyProvider
{
    public static Mock<Core.Domain.IAgentProvider> Create()
    {
        var mock = new Mock<Core.Domain.IAgentProvider>();
        mock.SetupGet(p => p.Id).Returns("zcode");
        mock.SetupGet(p => p.Health).Returns(Core.Domain.ProviderHealth.Ok);
        mock.Setup(p => p.ListSessionsAsync(It.IsAny<Core.Domain.SessionQuery>()))
            .ReturnsAsync(Array.Empty<Core.Domain.SessionInfo>());
        mock.Setup(p => p.ListRepositoriesAsync()).ReturnsAsync(Array.Empty<Core.Domain.RepositoryInfo>());
        mock.Setup(p => p.GetSessionAsync(It.IsAny<string>()))
            .ReturnsAsync((Core.Domain.SessionDetail?)null);
        return mock;
    }
}
