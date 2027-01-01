using System.Reflection;
using System.Text.Json.Serialization;
using AgentHQ.Api.Auth;
using AgentHQ.Api.Endpoints;
using AgentHQ.Api.Mcp;
using AgentHQ.Api.Services;
using AgentHQ.Core.Domain;
using AgentHQ.Core.Exchange;
using AgentHQ.Infrastructure;
using AgentHQ.Infrastructure.Events;
using AgentHQ.Infrastructure.PgStores;
using AgentHQ.Infrastructure.Exchange;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Infrastructure.FeatureWriteups;
using AgentHQ.Infrastructure.Watching;
using AgentHQ.Models;
using AgentHQ.Providers.ZCode;
using Serilog;

namespace AgentHQ.Api;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "install-zcode")
            return AgentHQ.Commands.ZCode.Runner.Run(args.Skip(1).ToArray(), ResolveZCodeDbPath());
        if (args.Length > 0 && args[0] == "adopt-plans")
            return AgentHQ.Api.Cli.AdoptPlans.RunAsync(args.Skip(1).ToArray()).GetAwaiter().GetResult();
        if (args.Length > 0 && args[0] == "reconcile-plans")
            return AgentHQ.Api.Cli.ReconcilePlans.RunAsync(args.Skip(1).ToArray(), Console.Out).GetAwaiter().GetResult();
        if (args.Length > 0 && args[0] == "sync-workflow")
            return AgentHQ.Commands.ZCode.Runner.SyncWorkflow(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--version")
        {
            Console.WriteLine(typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                              ?? typeof(Program).Assembly.GetName().Version?.ToString());
            return 0;
        }

        Directory.CreateDirectory(Path.Combine(DataDir, "logs"));
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.Console()
            .WriteTo.File(
                Path.Combine(DataDir, "logs", "agent-hq-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 10,
                fileSizeLimitBytes: 10 * 1024 * 1024,
                rollOnFileSizeLimit: true)
            .CreateBootstrapLogger();

        try
        {
            // Content root is the application directory, not the working directory: the web UI
            // (wwwroot/) ships next to the assembly, and `dotnet run` from the repo root or a
            // systemd unit started from $HOME must serve the same assets.
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                Args = args,
                ContentRootPath = AppContext.BaseDirectory
            });
            // Graceful SIGTERM shutdown under systemd (a no-op outside it).
            builder.Host.UseSystemd();

            builder.Logging.ClearProviders();
            // Per-request ASP.NET logs are noise for a bridge that talks to itself all day.
            var frameworkLevel = Environment.GetEnvironmentVariable("AGENTHQ_LOG_ASPNET") ?? "Warning";
            builder.Host.UseSerilog((ctx, services, cfg) => cfg
                .ReadFrom.Services(services)
                .MinimumLevel.Information()
                .MinimumLevel.Override("Microsoft.AspNetCore", ParseLevel(frameworkLevel))
                .WriteTo.Console()
                .WriteTo.File(
                    Path.Combine(DataDir, "logs", "agent-hq-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 10,
                    fileSizeLimitBytes: 10 * 1024 * 1024,
                    rollOnFileSizeLimit: true));

            // Bind is configuration, not code: loopback stays the default (widening is a
            // recorded security decision), AGENTHQ_URL overrides it (container mode).
            var url = Environment.GetEnvironmentVariable("AGENTHQ_URL")
                      ?? $"http://127.0.0.1:{Environment.GetEnvironmentVariable("AGENTHQ_PORT") ?? "5317"}";
            builder.WebHost.UseUrls(url);
            // Demo uploads are capped at 512 MiB. Kestrel's default 30 MB body limit would
            // refuse a real screen recording before the handler could stream it to disk.
            builder.WebHost.ConfigureKestrel(o =>
                o.Limits.MaxRequestBodySize = AgentHQ.Infrastructure.FeatureWriteups.FeatureWriteupOptions.DefaultMaxVideoBytes + 64 * 1024);

            var app = await AgentHqHost.BuildAsync(builder, new AgentHqOptions(
                AgentHqDbPath: Environment.GetEnvironmentVariable("AGENTHQ_DB")
                              ?? Path.Combine(DataDir, "agent-hq.sqlite"),
                ZCodeDbPath: ResolveZCodeDbPath(),
                StartWatchers: true,
                WorktreesRoot: ResolveWorktreesRoot(),
                AdminUser: Environment.GetEnvironmentVariable("AGENTHQ_ADMIN_USER"),
                AdminPassword: Environment.GetEnvironmentVariable("AGENTHQ_ADMIN_PASSWORD"),
                EdgeToken: Environment.GetEnvironmentVariable("AGENTHQ_EDGE_TOKEN")),
                Log.Logger);
            await app.RunAsync();
            return 0;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "agent-hq terminated unexpectedly");
            return 1;
        }
        finally
        {
            await Log.CloseAndFlushAsync();
        }
    }

    private static Serilog.Events.LogEventLevel ParseLevel(string text) =>
        Enum.TryParse<Serilog.Events.LogEventLevel>(text, ignoreCase: true, out var level)
            ? level : Serilog.Events.LogEventLevel.Warning;

    public static string DataDir => Environment.GetEnvironmentVariable("AGENTHQ_DATA")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".local", "share", "agent-hq");

    public static string ResolveZCodeDbPath() => Environment.GetEnvironmentVariable("AGENTHQ_ZCODE_DB")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".zcode", "cli", "db", "db.sqlite");

    /// <summary>The plan-claim TTL (collision-guards R1): AGENTHQ_CLAIM_TTL_MINUTES, default
    /// 30. A non-positive or unparseable value falls back to the default rather than making
    /// every claim instantly stale (a TTL of zero would make the guard meaningless).</summary>
    public static TimeSpan ResolveClaimTtl()
    {
        var raw = Environment.GetEnvironmentVariable("AGENTHQ_CLAIM_TTL_MINUTES");
        return int.TryParse(raw, out var minutes) && minutes > 0
            ? TimeSpan.FromMinutes(minutes)
            : TimeSpan.FromMinutes(AgentHQ.Core.Plans.PlanClaim.DefaultTtlMinutes);
    }

    /// <summary>Age after which a fleet-health report is stale. The half-hour check runs every
    /// 30 minutes; 90 minutes is three missed fires. AGENTHQ_FLEET_HEALTH_STALE_MINUTES overrides.</summary>
    public static TimeSpan ResolveFleetHealthStaleAfter()
    {
        var raw = Environment.GetEnvironmentVariable("AGENTHQ_FLEET_HEALTH_STALE_MINUTES");
        return int.TryParse(raw, out var minutes) && minutes > 0
            ? TimeSpan.FromMinutes(minutes)
            : FleetHealthService.DefaultStaleAfter;
    }

    /// <summary>Root of the ZCode git-worktrees tree: worktree cwds under
    /// <c>&lt;root&gt;/&lt;repo-directory-name&gt;/&lt;worktree&gt;</c> resolve back to the
    /// registered repository with that directory name.</summary>
    public static string ResolveWorktreesRoot()
    {
        var configured = Environment.GetEnvironmentVariable("AGENTHQ_WORKTREES_ROOT");
        var path = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".zcode", "worktrees")
            : configured.StartsWith("~/")
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), configured[2..])
                : configured;
        return Path.GetFullPath(path);
    }
}

/// <summary>
/// Host options. <paramref name="DataDir"/> is the root for provider logs and any data the
/// process derives (reset per in-memory test host so hosts never share files).
/// <paramref name="AdminUser"/>/<paramref name="AdminPassword"/> are the first-start admin
/// bootstrap (AGENTHQ_ADMIN_USER / AGENTHQ_ADMIN_PASSWORD); <paramref name="EdgeToken"/> is
/// the shared secret the external edge proxy must present (AGENTHQ_EDGE_TOKEN).
/// </summary>
public sealed record AgentHqOptions(string AgentHqDbPath, string ZCodeDbPath, bool StartWatchers,
    string? DataDir = null, string? WorktreesRoot = null, string? DbProvider = null, string? PgConnStr = null,
    string? AdminUser = null, string? AdminPassword = null, string? EdgeToken = null,
    Func<string, HttpClient>? SpokeHttpClientFactory = null, TimeSpan? SpokeHeartbeatInterval = null,
    string? SpokeHubUrl = null, PlanProjectionOptions? PlanProjection = null);

/// <summary>
/// Host composition shared by the real host and the in-memory TestServer: services, endpoint
/// mapping, event wiring, startup sync and watchers.
/// </summary>
public static class AgentHqHost
{
    public static async Task<WebApplication> BuildAsync(WebApplicationBuilder builder, AgentHqOptions options,
        Serilog.ILogger logger)
    {
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
            o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        });

        // Spoke mode (distributed part 4): AGENTHQ_HUB_URL set → this process is a spoke
        // beside an agent implementation. The engine stays (watchers, provider, hook ingest,
        // PlanService, local SQLite); public surfaces (UI, MCP, REST reads) are withheld —
        // they belong to the hub, one truth — and the forwarder replicates outcomes upward.
        // Unset, this is exactly today's hub, which is the rollback plan.
        // Explicit options win over the environment: an in-memory test host must never be
        // pushed into (or out of) spoke mode by another fixture's AGENTHQ_HUB_URL.
        var spokeVersion = typeof(Spoke.SpokeForwarder).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        var spoke = options.SpokeHubUrl is not null
            ? new Spoke.SpokeOptions(options.SpokeHubUrl,
                Environment.GetEnvironmentVariable("AGENTHQ_SPOKE_NAME")
                    ?? System.Net.Dns.GetHostName().ToLowerInvariant(),
                Path.Combine(options.DataDir ?? Program.DataDir, "spoke", "worker.json"), spokeVersion,
                options.PlanProjection)
            : Spoke.SpokeOptions.FromEnvironment(Environment.GetEnvironmentVariable,
                options.DataDir ?? Program.DataDir, spokeVersion);
        // Phase 2b plan-projection options (§E.1): explicit options win over the environment so
        // in-memory hosts stay isolated; the service is registered only in spoke mode on
        // SQLite (the cache-of-record tables are SQLite-only in v1). Disabled is the default.
        var projectionOptions = options.PlanProjection
            ?? spoke?.PlanProjection
            ?? PlanProjectionOptions.FromEnvironment(Environment.GetEnvironmentVariable);
        if (spoke is not null)
        {
            builder.Services.AddSingleton(spoke);
            // The snapshot builder feeds the hub-wipe rebuild (overview criterion 8): the
            // markdown read is the plan FILE read — rows and content travel together.
            builder.Services.AddSingleton(sp => new Spoke.SpokeSnapshotBuilder(
                sp.GetRequiredService<IPlanStore>(), sp.GetRequiredService<ISessionStore>(),
                sp.GetRequiredService<IRepositoryStore>(), sp.GetRequiredService<IEventStore>(),
                path => File.Exists(path) ? File.ReadAllText(path) : null,
                sp.GetService<PlanProjectionService>()));
            // The factory seam lets an in-memory test hub answer the spoke's client;
            // production builds the real HttpClient against the configured hub URL.
            builder.Services.AddSingleton(sp => new Spoke.SpokeForwarder(
                sp.GetRequiredService<IEventStore>(), sp.GetRequiredService<IWorkerStore>(),
                sp.GetRequiredService<IRepositoryStore>(), spoke, logger,
                options.SpokeHeartbeatInterval,
                sp.GetRequiredService<Spoke.SpokeSnapshotBuilder>(),
                options.SpokeHttpClientFactory is { } f
                    ? (Func<HttpClient>)(() => f(spoke.HubUrl))
                    : null,
                sp.GetRequiredService<PlanService>(),
                sp.GetService<PlanProjectionService>()));
            builder.Services.AddSingleton(sp => new Spoke.PromptDigestService(
                spoke, Log.Logger,
                options.SpokeHttpClientFactory is { } pf
                    ? (Func<HttpClient>)(() => pf(spoke.HubUrl))
                    : null));
        }

        // Store provider selection: the laptop (and the future spoke) runs SQLite; the hub on
        // builds runs PostgreSQL behind the same interfaces. The SQL is never shared — each
        // provider has its own store classes and its own migration set.
        var dbProvider = (options.DbProvider
                          ?? Environment.GetEnvironmentVariable("AGENTHQ_DB_PROVIDER") ?? "sqlite")
            .Trim().ToLowerInvariant();
        if (dbProvider == "postgres")
        {
            var connStr = options.PgConnStr ?? Environment.GetEnvironmentVariable("AGENTHQ_PG_CONNSTR");
            if (string.IsNullOrWhiteSpace(connStr))
                throw new InvalidOperationException(
                    "AGENTHQ_DB_PROVIDER=postgres but AGENTHQ_PG_CONNSTR is not set. " +
                    "Set the PostgreSQL connection string (compose provides it as " +
                    "Host=db;Database=agent_hq;Username=agent_hq;Password=…) or unset " +
                    "AGENTHQ_DB_PROVIDER to run on SQLite.");
            builder.Services.AddSingleton<AgentHqPgDb>(_ =>
                new AgentHqPgDb(connStr, logger.ForContext("Subsystem", "db")));
            builder.Services.AddSingleton<IAgentHqConnectionFactory>(sp => sp.GetRequiredService<AgentHqPgDb>());
            builder.Services.AddSingleton<IEventStore>(sp => new EventStorePg(
                sp.GetRequiredService<AgentHqPgDb>(), logger.ForContext("Subsystem", "events")));
            builder.Services.AddSingleton<IRepositoryStore>(sp => new RepositoryStorePg(
                sp.GetRequiredService<AgentHqPgDb>(), options.WorktreesRoot));
            builder.Services.AddSingleton<ISessionStore>(sp => new SessionStorePg(
                sp.GetRequiredService<AgentHqPgDb>()));
            builder.Services.AddSingleton<IPlanStore>(sp => new PlanStorePg(
                sp.GetRequiredService<AgentHqPgDb>()));
            builder.Services.AddSingleton<IExchangeStore>(sp => new ExchangeStorePg(
                sp.GetRequiredService<AgentHqPgDb>()));
            builder.Services.AddSingleton<IIdentityStore>(sp => new Infrastructure.PgStores.IdentityStorePg(
                sp.GetRequiredService<AgentHqPgDb>()));
            builder.Services.AddSingleton<IWorkerStore>(sp => new Infrastructure.PgStores.WorkerStorePg(
                sp.GetRequiredService<AgentHqPgDb>()));
            builder.Services.AddSingleton<IMessageStore>(sp => new Infrastructure.PgStores.MessageStorePg(
                sp.GetRequiredService<AgentHqPgDb>()));
            builder.Services.AddSingleton<IBuildStore>(sp => new Infrastructure.PgStores.BuildStorePg(
                sp.GetRequiredService<AgentHqPgDb>()));
            builder.Services.AddSingleton<IFeatureWriteupStore>(sp => new Infrastructure.PgStores.FeatureWriteupStorePg(
                sp.GetRequiredService<AgentHqPgDb>()));
            builder.Services.AddSingleton<IFleetHealthStore>(sp => new Infrastructure.PgStores.FleetHealthStorePg(
                sp.GetRequiredService<AgentHqPgDb>()));
        }
        else
        {
            builder.Services.AddSingleton<AgentHqDb>(_ =>
                new AgentHqDb(options.AgentHqDbPath, logger.ForContext("Subsystem", "db")));
            builder.Services.AddSingleton<IAgentHqConnectionFactory>(sp => sp.GetRequiredService<AgentHqDb>());
            builder.Services.AddSingleton<IEventStore>(sp => new EventStore(sp.GetRequiredService<AgentHqDb>(),
                logger.ForContext("Subsystem", "events")));
            builder.Services.AddSingleton<IRepositoryStore>(sp => new RepositoryStore(sp.GetRequiredService<AgentHqDb>(),
                options.WorktreesRoot));
            builder.Services.AddSingleton<ISessionStore>(sp => new SessionStore(sp.GetRequiredService<AgentHqDb>()));
            builder.Services.AddSingleton<IPlanStore>(sp => new PlanStore(sp.GetRequiredService<AgentHqDb>()));
            builder.Services.AddSingleton<IExchangeStore>(sp => new ExchangeStore(sp.GetRequiredService<AgentHqDb>()));
            builder.Services.AddSingleton<IIdentityStore>(sp => new IdentityStore(sp.GetRequiredService<AgentHqDb>()));
            builder.Services.AddSingleton<IWorkerStore>(sp => new WorkerStore(sp.GetRequiredService<AgentHqDb>()));
            builder.Services.AddSingleton<IMessageStore>(sp => new MessageStore(sp.GetRequiredService<AgentHqDb>()));
            builder.Services.AddSingleton<IBuildStore>(sp => new BuildStore(sp.GetRequiredService<AgentHqDb>()));
            builder.Services.AddSingleton<IFeatureWriteupStore>(sp => new FeatureWriteupStore(sp.GetRequiredService<AgentHqDb>()));
            builder.Services.AddSingleton<IFleetHealthStore>(sp => new FleetHealthStore(sp.GetRequiredService<AgentHqDb>()));
            // Phase 2b spoke-local projection cache-of-record (SQLite-only; PG twin is out of
            // scope for v1). Registered in every SQLite host; the service below decides use.
            builder.Services.AddSingleton<IPlanProjectionStore>(sp =>
                new PlanProjectionStore(sp.GetRequiredService<AgentHqDb>()));
        }
        // Plan projection (Phase 2b): only a spoke with a SQLite cache can run the engine and
        // register the plan-projection capability. Invalid options fail visibly at startup
        // (the service is not registered, so no capability is advertised); PG spokes are not
        // supported in v1 because their cache tables have no PG twin.
        var projectionErrors = projectionOptions.ValidationErrors();
        var projectionRegistered = spoke is not null && projectionOptions.Enabled
                                   && projectionErrors.Count == 0 && dbProvider == "sqlite";
        if (spoke is not null && projectionOptions.Enabled)
        {
            if (projectionErrors.Count > 0)
                logger.Error(
                    "plan projection: disabled — invalid options: {Errors}",
                    string.Join("; ", projectionErrors));
            else if (dbProvider != "sqlite")
                logger.Warning(
                    "plan projection: disabled — Phase 2 cache-of-record tables are SQLite-only (db provider={Provider})",
                    dbProvider);
        }
        if (projectionRegistered)
        {
            builder.Services.AddSingleton(sp => new PlanProjectionService(
                projectionOptions,
                sp.GetRequiredService<IRepositoryStore>(),
                sp.GetRequiredService<IPlanProjectionStore>(),
                logger.ForContext("Subsystem", "projection")));
        }
        builder.Services.AddSingleton(sp => new BuildService(
            sp.GetRequiredService<IBuildStore>(),
            sp.GetRequiredService<IEventStore>(),
            logger.ForContext("Subsystem", "build")));
        // Fleet health: the latest half-hour host-check report (the report is POSTed to
        // /fleet/health; get_fleet_health reads it). Stale window resolves once here from
        // the environment — services never read env vars themselves.
        builder.Services.AddSingleton(sp => new FleetHealthService(
            sp.GetRequiredService<IFleetHealthStore>(),
            Program.ResolveFleetHealthStaleAfter(),
            logger.ForContext("Subsystem", "fleet-health")));
        // Exchange configuration is resolved once here, from the environment and the data dir —
        // services never read environment variables themselves (one composition root).
        var exchangeOptions = ExchangeOptions.FromEnvironment(Environment.GetEnvironmentVariable,
            options.DataDir ?? Program.DataDir);
        builder.Services.AddSingleton(exchangeOptions);
        builder.Services.AddSingleton(sp => new BlobStore(exchangeOptions.BlobDir, exchangeOptions.BlobMaxBytes));
        var featureOptions = AgentHQ.Infrastructure.FeatureWriteups.FeatureWriteupOptions.FromEnvironment(
            Environment.GetEnvironmentVariable, options.DataDir ?? Program.DataDir, exchangeOptions.BlobDir);
        builder.Services.AddSingleton(featureOptions);
        builder.Services.AddSingleton(sp => new AgentHQ.Infrastructure.FeatureWriteups.FeatureVideoStore(
            featureOptions.VideoDir, featureOptions.BlobDir, featureOptions.MaxVideoBytes,
            logger.ForContext("Subsystem", "feature-writeups")));
        builder.Services.AddSingleton(sp => new FeatureWriteupService(
            sp.GetRequiredService<IFeatureWriteupStore>(),
            sp.GetRequiredService<AgentHQ.Infrastructure.FeatureWriteups.FeatureVideoStore>(),
            featureOptions,
            sp.GetRequiredService<IPlanStore>(),
            sp.GetRequiredService<IWorkerStore>(),
            logger: logger.ForContext("Subsystem", "feature-writeups")));
        builder.Services.AddSingleton(sp => new ExchangeService(
            sp.GetRequiredService<IAgentHqConnectionFactory>(),
            sp.GetRequiredService<IExchangeStore>(),
            sp.GetRequiredService<IRepositoryStore>(),
            sp.GetRequiredService<IEventStore>(),
            sp.GetRequiredService<BlobStore>(),
            exchangeOptions,
            logger: logger.ForContext("Subsystem", "exchange")));
        // Claim TTL (collision-guards R1) resolves once here from the environment — services
        // never read env vars themselves. AGENTHQ_CLAIM_TTL_MINUTES, default 30 minutes.
        var claimTtl = Program.ResolveClaimTtl();
        builder.Services.AddSingleton(sp => new PlanService(
            sp.GetRequiredService<IPlanStore>(),
            sp.GetRequiredService<IRepositoryStore>(),
            sp.GetRequiredService<IEventStore>(),
            logger.ForContext("Subsystem", "plans"),
            claimTtl,
            sp.GetService<PlanProjectionService>()));
        builder.Services.AddSingleton(sp => new IdentityService(
            sp.GetRequiredService<IIdentityStore>(),
            logger.ForContext("Subsystem", "auth")));
        // Workers (part 3, distributed): registration/presence/replication services, the
        // command queue and pairing. REST, MCP and the spoke routes sit on the same services.
        builder.Services.AddSingleton(sp => new WorkerService(
            sp.GetRequiredService<IWorkerStore>(),
            sp.GetRequiredService<IEventStore>(),
            logger.ForContext("Subsystem", "workers")));
        builder.Services.AddSingleton(sp => new CommandQueueService(
            sp.GetRequiredService<IWorkerStore>(),
            sp.GetRequiredService<IEventStore>(),
            logger.ForContext("Subsystem", "workers")));
        builder.Services.AddSingleton(sp => new PairingService(
            sp.GetRequiredService<IWorkerStore>(),
            sp.GetRequiredService<IIdentityStore>(),
            sp.GetRequiredService<WorkerService>(),
            logger.ForContext("Subsystem", "workers")));
        builder.Services.AddSingleton(sp => new CiIngestService(
            sp.GetRequiredService<IEventStore>(),
            logger.ForContext("Subsystem", "events")));
        // The lens: hub-local + spoke-projection reads and the downward route for
        // spoke-owned repositories/plans (REST reads, MCP tools, submit/update paths).
        builder.Services.AddSingleton(sp => new FleetService(
            sp.GetRequiredService<IRepositoryStore>(),
            sp.GetRequiredService<IPlanStore>(),
            sp.GetRequiredService<IWorkerStore>(),
            sp.GetRequiredService<PlanService>(),
            sp.GetRequiredService<CommandQueueService>(),
            claimTtl,
            logger.ForContext("Subsystem", "plans")));
        builder.Services.AddSingleton(sp => new DailyDigestService(
            sp.GetRequiredService<IEventStore>(),
            sp.GetRequiredService<FleetService>(),
            sp.GetRequiredService<FeatureWriteupService>(),
            logger.ForContext("Subsystem", "plans")));
        // MCP tool attribution: a tool call carries the authenticated identity as its actor
        // (parity with sessions); the accessor is how the tool façade reads the request.
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<IAgentProvider>(_ =>
            new ZCodeAgentProvider(options.ZCodeDbPath, logger));
        builder.Services.AddSingleton(sp => new SessionSyncService(
            sp.GetRequiredService<IAgentProvider>(),
            sp.GetRequiredService<ISessionStore>(),
            sp.GetRequiredService<IRepositoryStore>(),
            sp.GetRequiredService<IEventStore>(),
            logger));
        builder.Services.AddSingleton(sp => new HookFeedService(
            sp.GetRequiredService<IAgentProvider>(),
            sp.GetRequiredService<IRepositoryStore>(),
            sp.GetRequiredService<ISessionStore>(),
            sp.GetRequiredService<SessionSyncService>(),
            sp.GetRequiredService<IPlanStore>(),
            sp.GetRequiredService<PlanService>(),
            sp.GetRequiredService<IEventStore>(),
            logger));
        builder.Services.AddSingleton(sp => new SseHub(logger));
        if (spoke is null)
        {
            builder.Services.AddMcpServer(o =>
                {
                    o.ServerInfo = new() { Name = "agent-hq", Version = "1.0.0" };
                    o.ServerInstructions =
                        "You manage the work; you never replace it — plans can be development, research, operations or writing. Orient with get_overview, stay current with get_events(sinceSeq, types) and types=\"\" for every type, herd plans through their lifecycle, and verify from recorded evidence — never your own implementation. Close a plan whose file is already in docs/plans/done/ or docs/plans/archive/ with close_archived_plan. If a duplicate row holds the archive path, retire it with retire_duplicate_holder, then close. A live-path {slug}-N holder whose canonical row still owns the same path is retired with retire_duplicate_holder; leave the canonical row unchanged. The tools are self-describing; get_guide carries the full playbook.";
                })
                .WithHttpTransport()
                .WithToolsFromAssembly()
                .WithRequestFilters(filters =>
                {
                    // Reader catalog first so a write call is refused as a role
                    // denial, not as a missing-argument bind error. Required-arg
                    // naming still runs for allowed tools.
                    ReaderMcpFilters.Register(filters);
                    filters.AddCallToolFilter(RequiredArgumentFilter.Filter);
                });
        }

        var app = builder.Build();

        // The perimeter middleware runs first so every route — REST, SSE, MCP, static UI,
        // static everything — is behind it (loopback trusted, tokens elsewhere, edge 404s).
        app.UseAuth(options.EdgeToken);
        // Then the v1 wire-contract header gate for /workers/ + /ci/ (part 3): bad credentials
        // answer 401 before a header mismatch answers 400.
        app.UseContractHeader();

        var provider = app.Services.GetRequiredService<IAgentProvider>();
        var sync = app.Services.GetRequiredService<SessionSyncService>();
        var plans = app.Services.GetRequiredService<PlanService>();
        var sessionStore = app.Services.GetRequiredService<ISessionStore>();
        plans.UseSessions(sessionStore.GetAsync);
        // report-evidence: done-time evidence-gap detection consults linked write-ups so a plan
        // with recorded completion evidence never gets a writeup-missing gap.
        var writeupLookup = app.Services.GetRequiredService<FeatureWriteupService>();
        plans.UseWriteupLinkLookup(async planId => (await writeupLookup.ListByPlanAsync(planId)).Count > 0);
        var repos = app.Services.GetRequiredService<IRepositoryStore>();
        var hub = app.Services.GetRequiredService<SseHub>();
        var events = app.Services.GetRequiredService<IEventStore>();
        Spoke.SpokeForwarder? forwarder = null;
        PlanProjectionService? projections = null;
        if (spoke is null)
        {
            events.Published += hub.PublishAsync;
        }
        else
        {
            // Spoke: the forwarder is the sole subscriber — outcomes replicate upward; SSE,
            // like every public read surface, is the hub's. Subscribe now, but do NOT start
            // it until after Migrate(): started earlier, its background loop opened the
            // SQLite file and queried tables while DbUp was migrating them, racing the
            // schema startup (the 2026-12-27 CI spoke failure).
            forwarder = app.Services.GetRequiredService<Spoke.SpokeForwarder>();
            projections = app.Services.GetService<PlanProjectionService>();
            events.Published += forwarder.OnLocalEventAsync;
        }

        // migrations + startup full sync + watchers (Migrate MUST be the first DB access)
        app.Services.GetRequiredService<IAgentHqConnectionFactory>()
            .Migrate(Path.Combine(options.DataDir ?? Program.DataDir, "logs", "migrations.log"));
        await sync.FullSyncAsync();
        // R1 idempotent backfill: rows created before the description column existed get their
        // deterministic fallback from the plan file; explicit descriptions are never touched.
        await plans.BackfillDescriptionsAsync();
        // plan-report-metadata: idempotent title/summary backfill for rows that predate the
        // columns; no re-index event storm, explicit values stay.
        await plans.BackfillMetadataAsync();
        // First-start admin bootstrap: idempotent by username; later starts warn and ignore.
        // Spoke mode has no auth surface — identities live at the hub.
        if (spoke is null)
            await app.Services.GetRequiredService<IdentityService>()
                .BootstrapAdminAsync(options.AdminUser, options.AdminPassword);
        // release.available fan-out (part 3, rule 9): at hub deploy/start, when the hub's own
        // version changed since last run, one event goes out on the global stream. Spokes
        // compare versions themselves — a redundant signal is a no-op. Spoke mode appends
        // nothing here: the spoke must learn releases from the hub's stream, and a spoke-local
        // copy of this event would break the gap-free drain cursor (no row may be skipped).
        var releaseWorkers = app.Services.GetRequiredService<WorkerService>();
        var workerStore = app.Services.GetRequiredService<IWorkerStore>();
        var hubVersion = WorkerService.HubVersion;
        if (spoke is null)
        {
            if (await workerStore.GetStateAsync("release.version") is { } lastRelease
                && lastRelease != hubVersion)
            {
                await events.AppendAsync("release.available", new { version = hubVersion });
            }
            await workerStore.SetStateAsync("release.version", hubVersion);
        }
        foreach (var repo in await repos.ListAsync())
        {
            plans.StartWatcher(repo);
            await plans.IndexLessonsAsync(repo);
        }
        if (options.StartWatchers)
        {
            var zcodeWatcher = new ZCodeDbWatcher(options.ZCodeDbPath, sync.SyncOnDbChangeAsync, logger: logger);
            zcodeWatcher.Start();
            app.Lifetime.ApplicationStopping.Register(zcodeWatcher.Dispose);
        }
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            foreach (var w in plans.Watchers) w.Dispose();
        });
        if (projections is not null)
        {
            // Explicit projection-change callback (§D.2/§E.2): a completed/failed run marks
            // the snapshot dirty; the forwarder's existing debounced loop rebuilds. No
            // synthetic plan.projection_changed event is appended. Start before the forwarder
            // so the first pairing snapshot sees startup/first-run effective freshness.
            projections.ProjectionChanged = () =>
            {
                forwarder?.MarkProjectionSnapshotDirty();
                return Task.CompletedTask;
            };
            projections.Start(app.Lifetime.ApplicationStopping);
            app.Lifetime.ApplicationStopping.Register(projections.Dispose);
        }
        if (forwarder is not null)
        {
            forwarder.Start(app.Lifetime.ApplicationStopping);
            app.Lifetime.ApplicationStopping.Register(() => forwarder.StopAsync());
        }

        // The expiry sweep: an unanswered question past expires_at leaves every digest, emits
        // exchange.expired and stays readable by id. Reads sweep too; this timer keeps a quiet
        // system honest without waiting for a read.
        var exchange = app.Services.GetRequiredService<ExchangeService>();
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60));
            while (await timer.WaitForNextTickAsync(app.Lifetime.ApplicationStopping))
            {
                try
                {
                    await exchange.SweepExpiredAsync(app.Lifetime.ApplicationStopping);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.Error(ex, "exchange expiry sweep failed; the next tick retries in 60s");
                }
            }
        });
        if (spoke is null)
        {
            var writeups = app.Services.GetRequiredService<FeatureWriteupService>();
            await writeups.EnsureReadyAsync();
            // R2 idempotent backfill: link existing write-ups to the one plan their title/body
            // clearly names; ambiguous/unmatched rows are logged and left unlinked.
            await writeups.BackfillPlanLinksAsync();
            _ = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromHours(24));
                while (await timer.WaitForNextTickAsync(app.Lifetime.ApplicationStopping))
                {
                    try
                    {
                        await writeups.SweepAsync(app.Lifetime.ApplicationStopping);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        logger.Error(ex, "feature-video sweep failed; the next daily tick retries. Alarm fires if no success in 7 days");
                    }
                }
            });
        }

        app.MapGet("/health", async (BuildService? build, FeatureWriteupService? writeups) =>
        {
            object? retention = null;
            if (build is not null)
                retention = await build.RetentionAsync();
            object? featureVideos = null;
            if (writeups is not null)
                featureVideos = await writeups.RetentionAsync();
            return Results.Json(new
            {
                status = "ok",
                provider = provider.Id,
                providerSchema = provider.Health switch
                {
                    ProviderHealth.Ok => "ok",
                    ProviderHealth.SchemaAhead => "schema-ahead",
                    _ => "missing"
                },
                providerDetail = provider.HealthDetail,
                build = retention,
                featureVideos
            });
        });
        // Spoke mode keeps only the loopback engine surfaces: /health and the hook endpoints.
        // Everything below reads or serves the outside world — the hub's job.
        app.MapPost("/hooks/zcode/prompts", HookFeedService.HandleAsync);
        // The injection leg (part 6): prompt-time digest for the harness hook. Spoke mode
        // only — the hook's world is loopback, the spoke decides what is addressable.
        if (spoke is not null)
            app.MapPost("/hooks/zcode/prompt-digest",
                (HookPromptRequest req, Spoke.PromptDigestService svc) => svc.RespondAsync(req.SessionId, req.Cwd, req.Prompt));
        if (spoke is null)
        {
            app.MapGet("/overview", ApiEndpoints.Overview);
            app.MapBuild();
            app.MapFleetHealth();
            app.MapFeatureWriteups();
            app.MapRepositories();
            app.MapSessions();
            app.MapPlans();
            app.MapExchange();
            app.MapEvents();
            app.MapWorkers();
            app.MapAuth();
            app.MapMcp("/mcp");
            // The login page (auth middleware lets /login through anonymous; the redirect
            // target of the browser-negotiated 302). Served from wwwroot like the rest of
            // the UI.
            app.MapGet("/login", async (HttpContext ctx) =>
            {
                ctx.Response.ContentType = "text/html";
                await ctx.Response.SendFileAsync(
                    Path.Combine(AppContext.BaseDirectory, "wwwroot", "login.html"));
            });

            // Web UI: plain static files, no build step (wwwroot/). Falls through to the API
            // routes.
            app.UseDefaultFiles();
            app.UseStaticFiles(new StaticFileOptions
            {
                // no-cache (revalidate via ETag every time): a browser must never keep a
                // stale app.js across deploys — heuristic caching served the pre-fix UI for
                // minutes after the wiring fix shipped (found during the 2026-11-21 LAN
                // verification).
                OnPrepareResponse = ctx =>
                    ctx.Context.Response.Headers.CacheControl = "no-cache"
            });
        }
        return app;
    }
}
