using System.Net.Http.Json;
using System.Text.Json;
using AgentHQ.Client;
using AgentHQ.Core.Events;
using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure;
using AgentHQ.Infrastructure.PgStores;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;
using Dapper;
using DbUp;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// One PostgreSQL container for the class (Docker required); each test boots its own
/// in-memory host against a fresh database in that container, so tests stay isolated without
/// extra hosts. Without Docker the whole class skips with a named reason — the SQLite suite
/// always runs (scripts/test.sh keeps working on machines without Docker).
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:17-alpine")
        .Build();

    public string ConnectionString { get; private set; } = "";

    public async Task InitializeAsync()
    {
        if (!File.Exists("/var/run/docker.sock"))
            throw new SkipException("Docker is not available; PostgreSQL-bound hub tests are skipped (named skip, not silent)");
        await _container.StartAsync();
        ConnectionString = _container.GetConnectionString();
    }

    public async Task DisposeAsync()
    {
        if (string.IsNullOrEmpty(ConnectionString)) return; // skipped — never started
        await _container.DisposeAsync();
    }

    /// <summary>A fresh empty database per test (created from the container's template connection).</summary>
    public async Task<string> NewDatabaseAsync()
    {
        var name = "hub_" + Guid.NewGuid().ToString("N");
        await using var conn = new Npgsql.NpgsqlConnection(
            new Npgsql.NpgsqlConnectionStringBuilder(ConnectionString) { Database = "postgres" }.ConnectionString);
        await conn.OpenAsync();
        await new Npgsql.NpgsqlCommand($"CREATE DATABASE {name}", conn).ExecuteNonQueryAsync();
        return new Npgsql.NpgsqlConnectionStringBuilder(ConnectionString) { Database = name }.ConnectionString;
    }

}

public sealed class PostgresHubTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static async Task<AgentHQApp> StartAppAsync(string connStr)
    {
        var app = new AgentHQApp { DbProvider = "postgres", PgConnStr = connStr };
        await app.InitializeAsync();
        return app;
    }

    private static async Task<JsonElement> PostJsonAsync(HttpClient client, string url, object body)
    {
        var resp = await client.PostAsJsonAsync(url, body);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    [SkippableFact]
    public async Task Projection_DerivedColumn_Migrates_AndRoundTrips_On_Postgres()
    {
        // Build a database at the schema BEFORE 0017, seed an existing worker plan row, then
        // run the real AgentHqPgDb.Migrate() (the SQLite twin 0019 creates the spoke cache
        // tables; PostgreSQL only gets the hub column). Verifies nullable existing rows and
        // the WorkerStorePg select/alias parity.
        var connStr = await pg.NewDatabaseAsync();
        var asm = typeof(AgentHqPgDb).Assembly;
        var pre = asm.GetManifestResourceNames()
            .Where(n => n.Contains(".Migrations.Pg.", StringComparison.Ordinal)
                        && !n.EndsWith("0017_WorkerPlanProjection.sql", StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal)
            .Select(n =>
            {
                using var stream = asm.GetManifestResourceStream(n)!;
                using var reader = new StreamReader(stream);
                var name = n[(n.IndexOf(".Migrations.Pg.", StringComparison.Ordinal) + ".Migrations.Pg.".Length)..];
                return new DbUp.Engine.SqlScript(name, reader.ReadToEnd());
            }).ToList();
        var preUpgrade = DeployChanges.To.PostgresqlDatabase(connStr)
            .WithScripts(pre)
            .JournalToPostgresqlTable("public", "AgentHqPgSchemaVersions")
            .LogToNowhere()
            .Build();
        Assert.True(preUpgrade.PerformUpgrade().Successful);

        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                "INSERT INTO identities (id, username, role, password_hash, created_at) VALUES ('i1','u1','worker','x',1)");
            await conn.ExecuteAsync(
                "INSERT INTO workers (id, identity_id, registered_at) VALUES ('w1','i1',1)");
            await conn.ExecuteAsync(
                """
                INSERT INTO worker_plans (worker_id, id, slug, name, repository_id, file_path, status, markdown)
                VALUES ('w1','p1','alpha','Alpha','r1','/r/alpha.md','implemented','# Alpha')
                """);
        }

        var logPath = Path.Combine(ProjectionTestPaths.ScratchRoot,
            "pg-mig-" + Guid.NewGuid().ToString("N") + ".log");
        Directory.CreateDirectory(ProjectionTestPaths.ScratchRoot);
        try
        {
            new AgentHqPgDb(connStr).Migrate(logPath);
        }
        finally
        {
            try { File.Delete(logPath); }
            catch (IOException) { /* best-effort scratch cleanup */ }
        }

        var store = new WorkerStorePg(new AgentHqPgDb(connStr));
        var existing = Assert.Single(await store.ListPlansAsync("w1"));
        Assert.Null(existing.DerivedProjection);
        Assert.Equal("implemented", existing.Status);

        var envelope = ProjectionJson.SerializeEnvelope(new EnginePlanProjection
        {
            Stage = "implemented", PlanId = "alpha", PlanFile = "docs/plans/alpha.md",
            Freshness = "fresh", At = ProjectionTestJson.At, Main = ProjectionTestJson.MainSha
        });
        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            var column = await conn.ExecuteScalarAsync<long>(
                "SELECT COUNT(1) FROM information_schema.columns WHERE table_name='worker_plans' AND column_name='derived_projection'");
            Assert.Equal(1, column);
            await conn.ExecuteAsync(
                "UPDATE worker_plans SET derived_projection = @envelope WHERE worker_id='w1' AND id='p1'",
                new { envelope });
        }
        var roundTripped = Assert.Single(await store.ListPlansAsync("w1"));
        Assert.Equal(envelope, roundTripped.DerivedProjection);
    }

    [SkippableFact]
    public async Task HubRead_DerivedOverlay_RoundTrips_On_Postgres()
    {
        var connStr = await pg.NewDatabaseAsync();
        var app = await StartAppAsync(connStr);
        var fleet = app.Get<FleetService>();
        var previousClock = fleet.ProjectionNow;
        try
        {
            var repoName = "nastv-" + Guid.NewGuid().ToString("N")[..8];
            var seeded = await HubProjectionReadSeed.WorkerRepoAsync(app, repoName);
            var fixedNow = DateTimeOffset.UtcNow;
            fleet.ProjectionNow = () => fixedNow;
            var planId = "plan-pg-read-" + Guid.NewGuid().ToString("N")[..8];
            var slug = "pg-derived-read";
            await HubProjectionReadSeed.HubPlanAsync(app, seeded.RepoId, seeded.RootPath, planId, slug,
                "implemented");
            var envelope = HubProjectionReadSeed.Envelope(HubProjectionReadSeed.Projection(
                "implemented", slug, $"docs/plans/{slug}.md",
                freshness: "fresh", at: fixedNow.ToString("o")));
            await HubProjectionReadSeed.ApplySnapshotAsync(app, seeded.WorkerId, repoName,
                seeded.RootPath,
                [
                    HubProjectionReadSeed.SpokePlan(seeded.WorkerId, seeded.RepoId, planId, slug,
                        "implemented", envelope)
                ]);

            var list = await app.Client.GetFromJsonAsync<JsonElement>("/plans");
            var listed = list.EnumerateArray().Single(p => p.GetProperty("id").GetString() == planId);
            var derived = listed.GetProperty("derived");
            HubProjectionReadTests.AssertDerivedShape(derived);
            Assert.Equal("fresh", HubProjectionReadTests.StrOrNull(derived, "freshness"));
            Assert.Equal("match", HubProjectionReadTests.StrOrNull(derived, "comparison"));
            Assert.Equal("path", HubProjectionReadTests.StrOrNull(derived, "matchedBy"));
            Assert.Equal("implemented", HubProjectionReadTests.StrOrNull(derived, "storedStatus"));
            Assert.Equal("implemented", HubProjectionReadTests.StrOrNull(derived, "mappedStatus"));
            var projection = derived.GetProperty("projection");
            Assert.Equal(slug, projection.GetProperty("plan_id").GetString());
            Assert.True(projection.TryGetProperty("display", out var display));
            Assert.Equal(JsonValueKind.Null, display.ValueKind);

            var detail = await app.Client.GetFromJsonAsync<JsonElement>($"/plans/{planId}");
            Assert.True(detail.TryGetProperty("derived", out var detailDerived));
            HubProjectionReadTests.AssertSameDerived(derived, detailDerived);

            var stored = (await app.Get<IWorkerStore>().ListPlansAsync(seeded.WorkerId))
                .Single(p => p.Id == planId);
            Assert.Equal(envelope, stored.DerivedProjection);
        }
        finally
        {
            fleet.ProjectionNow = previousClock;
            await app.DisposeAsync();
        }
    }

    [SkippableFact]
    public async Task Migrations_Health_And_Overview_Answer_On_Postgres()
    {
        var connStr = await pg.NewDatabaseAsync();
        var app = await StartAppAsync(connStr);
        var health = await app.Client.GetFromJsonAsync<JsonElement>("/health");
        Assert.Equal("ok", health.GetProperty("status").GetString());
        var overview = await app.Client.GetFromJsonAsync<JsonElement>("/overview");
        Assert.True(overview.TryGetProperty("repositories", out _));
    }

    /// <summary>Collision-guards R1/R2 on the hub dialect: the conditional-UPDATE claim keeps
    /// first-writer-wins on Postgres, the TTL/stale release works, claims clear on done, and
    /// the declared write scope round-trips the JSON column.</summary>
    [SkippableFact]
    public async Task Plan_Claim_WriteScope_And_FirstWriterWins_On_Postgres()
    {
        var connStr = await pg.NewDatabaseAsync();
        var app = await StartAppAsync(connStr);
        try
        {
            await app.RegisterRepositoryAsync();
            var created = await PostJsonAsync(app.Client, "/plans", new
            {
                repo = app.RepoRoot, name = "pg claim", markdown = AgentHQApp.PlanMarkdown(),
                writeScope = new[] { "src/x" }
            });
            var id = created.GetProperty("id").GetString()!;

            var store = app.Get<IPlanStore>();
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var staleBefore = nowMs - (long)TimeSpan.FromMinutes(30).TotalMilliseconds;

            // Two writers, one live claim: exactly one of the racing conditional updates wins.
            var results = await Task.WhenAll(
                store.ClaimAsync(id, "pg-ses-1", nowMs, "wt", "br", staleBefore),
                store.ClaimAsync(id, "pg-ses-2", nowMs, "wt", "br", staleBefore));
            Assert.Single(results.Where(r => r));
            var row = await store.GetAsync(id);
            Assert.Equal("pg-ses-1", row!.ClaimedBy);
            Assert.Equal("wt", row.ClaimWorktree);
            Assert.Equal("br", row.ClaimBranch);

            // The scope round-trips the JSON text column and parses canonically.
            Assert.Equal("""["src/x"]""", row.WriteScope);
            Assert.Equal(new[] { "src/x" }, WriteScope.Parse(row.WriteScope));

            // The REST claim route answers the same refusal message on Pg.
            var refused = await app.Client.PostAsJsonAsync($"/plans/{id}/claim",
                new { sessionId = "pg-ses-3" });
            Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, refused.StatusCode);
            Assert.Contains("pg-ses-1", await refused.Content.ReadAsStringAsync());

            // done clears the claim (same SQL shape as the spoke store).
            await store.SetStatusAsync(id, "done");
            Assert.Null((await store.GetAsync(id))!.ClaimedBy);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [SkippableFact]
    public async Task Plan_Lifecycle_Round_Trip_On_Postgres()
    {
        var connStr = await pg.NewDatabaseAsync();
        var app = await StartAppAsync(connStr);
        var repoId = await app.RegisterRepositoryAsync();
        var plan = await app.SubmitPlanAsync("pg-lifecycle", AgentHQApp.PlanMarkdown());
        var id = plan.GetProperty("id").GetString()!;

        // Hook-driven command path through the real composition (same shape as the E2E:
        // start → review → implement; a /plan:implement on a fresh submission is refused).
        Assert.Equal(200, (int)(await app.HookAsync("sess1", "/plan start docs/plans/pg-lifecycle.md")).StatusCode);
        Assert.Equal(200, (int)(await app.HookAsync("sess2", "/plan review docs/plans/pg-lifecycle.md")).StatusCode);
        var hook = await app.HookAsync("sess1", "/plan:implement docs/plans/pg-lifecycle.md");
        hook.EnsureSuccessStatusCode();
        await app.WaitForEventAsync("plan.status_changed", 0);
        var after = await app.GetPlanAsync(id);
        Assert.Equal("implementing", after.GetProperty("status").GetString());

        // History rows and events persisted
        var store = app.Get<IPlanStore>();
        var history = await store.HistoryAsync(id);
        Assert.Contains(history, h => h.ToStatus == "implementing" && h.ActorSessionId == "sess1");
        var events = await app.EventsSinceAsync(0);
        Assert.Contains(events, e => e.Type == "plan.created");
        Assert.Contains(events, e => e.Type == "plan.status_changed");
    }

    [SkippableFact]
    public async Task Dependencies_Blocks_And_Cas_Update_Behave_On_Postgres()
    {
        var connStr = await pg.NewDatabaseAsync();
        var app = await StartAppAsync(connStr);
        var repoId = await app.RegisterRepositoryAsync();
        var store = app.Get<IPlanStore>();

        var a = await app.SubmitPlanAsync("pg-dep-a", AgentHQApp.PlanMarkdown());
        var b = await app.SubmitPlanAsync("pg-dep-b", AgentHQApp.PlanMarkdown());
        var aId = a.GetProperty("id").GetString()!;
        var bId = b.GetProperty("id").GetString()!;

        Assert.True(await store.AddDependencyAsync(bId, aId));
        Assert.False(await store.AddDependencyAsync(bId, aId));       // idempotent
        Assert.False(await store.AddDependencyAsync(aId, bId));       // cycle refused
        Assert.Single(await store.DependenciesAsync(bId));

        await store.SetBlockedAsync(aId, true, "waiting", null);
        await store.AddBlockAsync(aId, "waiting", "andy");
        var blocked = await store.GetAsync(aId);
        Assert.True(blocked!.IsBlockedBool);
        Assert.Equal("waiting", blocked.BlockedReason);
        await store.ResolveOpenBlockAsync(aId, "done");
        await store.SetBlockedAsync(aId, false, null, null);
        Assert.False((await store.GetAsync(aId))!.IsBlockedBool);

        // Content CAS: first external edit bumps, the same hash again does not.
        var first = await store.UpdateContentAsync(aId, "hash-1", new Core.Plans.PlanProgress(1, 2), externalEdit: true);
        Assert.NotNull(first);
        Assert.Equal(2, first!.Version);
        Assert.Null(await store.UpdateContentAsync(aId, "hash-1", new Core.Plans.PlanProgress(1, 2), externalEdit: true));
    }

    [SkippableFact]
    public async Task Event_Store_Seqs_Are_Ordered_And_Unique_On_Postgres()
    {
        var connStr = await pg.NewDatabaseAsync();
        var app = await StartAppAsync(connStr);
        var events = app.Get<AgentHQ.Infrastructure.Events.IEventStore>();
        var before = await events.LastSeqAsync();   // startup sync may already have appended
        var s1 = (await events.AppendAsync("t.one", new { n = 1 })).Seq;
        var s2 = (await events.AppendAsync("t.two", new { n = 2 })).Seq;
        Assert.True(s2 > s1);
        Assert.Equal(2, (await events.ReadSinceAsync(before)).Count);
        Assert.Equal(s2, await events.LastSeqAsync());
        var filtered = await events.ReadSinceAsync(0, new[] { "t.one" });
        Assert.Single(filtered);
    }

    [SkippableFact]
    public async Task Sessions_Upsert_And_List_On_Postgres()
    {
        var connStr = await pg.NewDatabaseAsync();
        var app = await StartAppAsync(connStr);
        await app.RegisterRepositoryAsync();
        var sessions = app.Get<ISessionStore>();
        var now = DateTimeOffset.UtcNow;
        await sessions.UpsertAsync(new Core.Domain.SessionInfo(
            "sess-pg-1", app.RepoRoot, "T", "dev", null, now, now, false, false), "agent-hq", "excerpt");
        await sessions.UpsertAsync(new Core.Domain.SessionInfo(
            "sess-pg-1", app.RepoRoot, "T2", "dev", null, now, now.AddMinutes(5), false, false), "agent-hq", "excerpt");
        var rows = (await sessions.ListAsync()).Where(r => r.ExternalId == "sess-pg-1").ToList();
        Assert.Single(rows);   // the fixture full-sync adds its own sessions; ours is upserted once, updated
        Assert.Equal("T2", rows[0].Title);
    }

    [SkippableFact]
    public async Task Exchange_Round_Trip_On_Postgres()
    {
        var connStr = await pg.NewDatabaseAsync();
        var app = await StartAppAsync(connStr);
        var (repoId, _) = await app.NewRepoAsync();
        var svc = app.Get<AgentHQ.Infrastructure.Exchange.ExchangeService>();

        var asked = await svc.PostAsync(new AgentHQ.Infrastructure.Exchange.PostRequest(
            new Core.Exchange.ExchangeActor("zcode", "sess1"),
            "question",
            new Core.Exchange.ExchangeActor("linda_v1", "linda"),
            null, repoId, "pg question?", "need answer", "body",
            null, null, null, "turn"));
        Assert.NotNull(asked.Item);

        var answered = await svc.ReplyAsync(asked.Item!.Id,
            new Core.Exchange.ExchangeActor("linda_v1", "linda"), "re: pg question", "pg answer", null);
        Assert.True(answered.Ok, string.Join(";", answered.Error?.Code, answered.Error?.Detail));

        var inbox = await svc.InboxAsync(new Core.Exchange.ExchangeActor("zcode", "sess1"), repository: null, states: null, kinds: null, limit: 100);
        // The answer is addressed back to the asking session; that is what its inbox must show.
        Assert.Contains(inbox, i => i.Id == answered.Item!.Id && i.State == Core.Exchange.ExchangeStates.Delivered);
    }

    [SkippableFact]
    public async Task Command_Lease_Withholds_Then_Redelivers_And_Stays_Pending_On_Postgres()
    {
        var connStr = await pg.NewDatabaseAsync();
        var app = await StartAppAsync(connStr);
        await app.RegisterRepositoryAsync();
        var identity = await app.Get<AgentHQ.Infrastructure.Services.IdentityService>()
            .CreateIdentityAsync("pg-spoke", "pw-pg-spoke", "worker");
        var worker = await app.Get<AgentHQ.Infrastructure.Services.WorkerService>()
            .EnsureForIdentityAsync(identity.Id);
        var repo = "pg-owned-" + Guid.NewGuid().ToString("N")[..8];
        await app.Get<AgentHQ.Infrastructure.Services.WorkerService>().RegisterAsync(worker.Id,
            new AgentHQ.Client.RegisterRequest("pg-spoke", "pg-machine", "1.0.0",
                [new AgentHQ.Client.Capability("plan-engine", repositories: [repo])]));

        var queue = app.Get<AgentHQ.Infrastructure.Services.CommandQueueService>();
        var commandId = await queue.EnqueueAsync("health.check", repo, "sess_crashed",
            JsonSerializer.SerializeToElement(new { check = "runners" }));

        // The store's predicate is the contract (the route layer is the same code on SQLite):
        // live lease → withheld and not queued; expired lease → pending again and redelivered;
        // result → never pending.
        var store = app.Get<IWorkerStore>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var claimed = await store.ClaimAsync(worker.Id, now, now + 60_000, 10);
        Assert.Equal(commandId, Assert.Single(claimed).Id);
        Assert.Empty(await store.ClaimAsync(worker.Id, now + 1_000, now + 61_000, 10));
        Assert.Equal(0, await store.PendingCountAsync(worker.Id, now + 1_000));
        Assert.Equal(1, await store.PendingCountAsync(worker.Id, now + 61_000));
        Assert.Equal(commandId, Assert.Single(await store.ClaimAsync(worker.Id, now + 61_000, now + 121_000, 10)).Id);
        Assert.True(await store.TrySaveResultAsync(commandId, true, null, "h", now + 122_000));
        Assert.Equal(0, await store.PendingCountAsync(worker.Id, now + 122_000));
    }

    [SkippableFact]
    public async Task Open_Starts_Pair_Fifo_By_Resource_On_Postgres()
    {
        var connStr = await pg.NewDatabaseAsync();
        var app = await StartAppAsync(connStr);
        var session = "pg-pair-" + Guid.NewGuid().ToString("N")[..8];
        async Task Post(string phase, string resource, long? duration = null)
        {
            var payload = new Dictionary<string, object?>
            {
                ["step"] = "lease-acquire",
                ["phase"] = phase,
                ["session"] = session,
                ["resource"] = resource,
                ["host"] = "test"
            };
            if (duration is not null) payload["durationMs"] = duration;
            var resp = await app.Client.PostAsJsonAsync("/build/events", payload);
            resp.EnsureSuccessStatusCode();
        }

        await Post("start", "testdb-budget");
        await Post("start", "uat-it-2");
        await Post("end", "uat-it-2", 11);
        var status = await app.Client.GetFromJsonAsync<JsonElement>("/build/status");
        var current = status.GetProperty("currentStep");
        Assert.Equal(JsonValueKind.Object, current.ValueKind);
        Assert.Equal(session, current.GetProperty("session").GetString());
        Assert.Equal("testdb-budget", current.GetProperty("resource").GetString());
        await app.DisposeAsync();
    }

    [SkippableFact]
    public async Task Build_Problem_Dedupe_Event_Prune_And_Session_Activity_On_Postgres()
    {
        var connStr = await pg.NewDatabaseAsync();
        var app = await StartAppAsync(connStr);
        try
        {
            var store = app.Get<IBuildStore>();
            // Step 2 store contract: emit only for newly opened/re-opened or changed title.
            Assert.True(await store.UpsertProblemAsync("build/pg/slow", "t", "d1", 1000));
            Assert.False(await store.UpsertProblemAsync("build/pg/slow", "t", "d2", 2000));
            Assert.True(await store.UpsertProblemAsync("build/pg/slow", "t2", "d3", 3000));
            await store.ResolveFingerprintAsync("build/pg/slow", 4000);
            Assert.True(await store.UpsertProblemAsync("build/pg/slow", "t2", "d4", 5000));
            var row = (await store.ListProblemsAsync(openOnly: true))
                .Single(p => p.Fingerprint == "build/pg/slow");
            Assert.Equal(4, row.Seen);
            Assert.Equal("t2", row.Title);

            // Step 8 read: newest build-step timestamp per session at/after the cutoff.
            await store.InsertEventAsync(new BuildStepEventRow
            {
                Step = "s", Phase = "end", Session = "pg-s1", Ts = 100, DurationMs = 1, Skipped = 1, Payload = "{}"
            });
            await store.InsertEventAsync(new BuildStepEventRow
            {
                Step = "s", Phase = "end", Session = "pg-s1", Ts = 200, DurationMs = 1, Skipped = 1, Payload = "{}"
            });
            await store.InsertEventAsync(new BuildStepEventRow
            {
                Step = "s", Phase = "end", Session = "pg-s2", Ts = 100, DurationMs = 1, Skipped = 1, Payload = "{}"
            });
            var activity = await store.ListSessionActivitySinceAsync(150);
            Assert.Equal(200, activity.Single(a => a.Session == "pg-s1").LastTs);
            Assert.DoesNotContain(activity, a => a.Session == "pg-s2");

            // Step 4 on PostgreSQL: build.problem events pruned to 48 h and 50 per fingerprint.
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var storm = "build/pg-storm-" + Guid.NewGuid().ToString("N")[..8];
            var fresh = "build/pg-fresh-" + Guid.NewGuid().ToString("N")[..8];
            var stormPayload = JsonSerializer.Serialize(new { fingerprint = storm, title = "t", detail = "d" });
            var freshPayload = JsonSerializer.Serialize(new { fingerprint = fresh, title = "t", detail = "d" });
            await using (var conn = new NpgsqlConnection(connStr))
            {
                await conn.OpenAsync();
                for (var i = 0; i < 60; i++)
                    await conn.ExecuteAsync(
                        "INSERT INTO events (type, payload, at) VALUES ('build.problem', @p, @at)",
                        new { p = stormPayload, at = now - i * 1000L });
                for (var i = 0; i < 5; i++)
                    await conn.ExecuteAsync(
                        "INSERT INTO events (type, payload, at) VALUES ('build.problem', @p, @at)",
                        new { p = stormPayload, at = now - 49L * 3600 * 1000 - i * 1000 });
                for (var i = 0; i < 3; i++)
                    await conn.ExecuteAsync(
                        "INSERT INTO events (type, payload, at) VALUES ('build.problem', @p, @at)",
                        new { p = freshPayload, at = now - i * 1000L });
                await conn.ExecuteAsync(
                    "INSERT INTO events (type, payload, at) VALUES ('plan.updated', '{}', @at)",
                    new { at = now - 100L * 3600 * 1000 });
            }

            var events = app.Get<AgentHQ.Infrastructure.Events.IEventStore>();
            await events.PruneBuildProblemsAsync(now - 48L * 3600 * 1000, 50);

            await using (var conn = new NpgsqlConnection(connStr))
            {
                await conn.OpenAsync();
                var cutoff = now - 48L * 3600 * 1000;
                Assert.Equal(50, await conn.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM events WHERE type = 'build.problem' AND payload::jsonb ->> 'fingerprint' = @fp",
                    new { fp = storm }));
                Assert.Equal(0, await conn.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM events WHERE type = 'build.problem' AND payload::jsonb ->> 'fingerprint' = @fp AND at < @cut",
                    new { fp = storm, cut = cutoff }));
                Assert.Equal(3, await conn.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM events WHERE type = 'build.problem' AND payload::jsonb ->> 'fingerprint' = @fp",
                    new { fp = fresh }));
                Assert.Equal(1, await conn.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM events WHERE type = 'plan.updated' AND at = @at",
                    new { at = now - 100L * 3600 * 1000 }));
            }
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    /// <summary>plan-report-metadata on the hub dialect: new columns, relation tables,
    /// actor_harness on history/events, and the daily digest all answer on PostgreSQL.</summary>
    [SkippableFact]
    public async Task ReportMetadata_Relations_Harness_And_Digest_On_Postgres()
    {
        var connStr = await pg.NewDatabaseAsync();
        // No file watcher needed for REST metadata/relations/harness/digest; keeping hosts
        // watcher-light protects the parallel suite's inotify budget.
        var app = new AgentHQApp { DbProvider = "postgres", PgConnStr = connStr, StartWatchers = false };
        await app.InitializeAsync();
        try
        {
            await app.RegisterRepositoryAsync();
            var dep = await PostJsonAsync(app.Client, "/plans",
                new { repo = app.RepoRoot, name = "pg meta dep", markdown = "# Dep\n\n## Goal\nx\n" });
            var old = await PostJsonAsync(app.Client, "/plans",
                new { repo = app.RepoRoot, name = "pg meta old", markdown = "# Old\n\n## Goal\nx\n" });
            var successor = await PostJsonAsync(app.Client, "/plans",
                new { repo = app.RepoRoot, name = "pg meta successor", markdown = "# Successor\n\n## Goal\nx\n" });
            var depSlug = dep.GetProperty("slug").GetString()!;
            var oldSlug = old.GetProperty("slug").GetString()!;
            var successorSlug = successor.GetProperty("slug").GetString()!;
            var md = $"""
                Summary: PG author summary.
                User impact: PG report impact.
                Origin: QA finding PG
                Waiting on: andy
                Depends on: {depSlug}

                # PG Report Title

                ## Goal
                body

                ## Steps
                - [ ] one
                """;
            var created = await PostJsonAsync(app.Client, "/plans",
                new { repo = app.RepoRoot, name = "pg meta main", markdown = md });
            var id = created.GetProperty("id").GetString()!;
            Assert.Equal("PG Report Title", created.GetProperty("title").GetString());
            Assert.Equal("PG author summary.", created.GetProperty("summary").GetString());
            Assert.Equal("PG report impact.", created.GetProperty("userImpact").GetString());
            Assert.Equal("QA finding PG", created.GetProperty("origin").GetString());
            Assert.Equal("andy", created.GetProperty("waitingOn").GetString());

            // Relation tables on Postgres: dependsOn from the header, plus explicit
            // supersedes/supersededBy through the metadata route.
            var patch = await app.Client.PatchAsJsonAsync($"/plans/{id}/metadata", new
            {
                supersedes = new[] { oldSlug }, supersededBy = new[] { successorSlug },
                harness = "dsh", note = "pg relations"
            });
            patch.EnsureSuccessStatusCode();
            var detail = await app.GetPlanAsync(id);
            Assert.Equal(dep.GetProperty("id").GetString(),
                detail.GetProperty("dependsOn").EnumerateArray().Single().GetProperty("id").GetString());
            Assert.Equal(old.GetProperty("id").GetString(),
                detail.GetProperty("supersedes").EnumerateArray().Single().GetProperty("id").GetString());
            Assert.Equal(successor.GetProperty("id").GetString(),
                detail.GetProperty("supersededBy").EnumerateArray().Single().GetProperty("id").GetString());
            var oldDetail = await app.GetPlanAsync(old.GetProperty("id").GetString()!);
            Assert.Equal(id, oldDetail.GetProperty("supersededBy").EnumerateArray().Single().GetProperty("id").GetString());

            // Status transition with explicit harness persists actor_harness on the history
            // row and the enriched event payload.
            var since = DateTimeOffset.UtcNow.AddSeconds(-1);
            var seq = await app.LastSeqAsync();
            var refine = await app.Client.PatchAsJsonAsync($"/plans/{id}/status",
                new { status = "refining", by = "linda", note = "pg start", harness = "cursor" });
            refine.EnsureSuccessStatusCode();
            var after = await app.GetPlanAsync(id);
            var history = after.GetProperty("history").EnumerateArray().Last();
            Assert.Equal("local", history.GetProperty("actorHarness").GetString()); // loopback client harness ignored
            var evt = (await app.EventsSinceAsync(seq)).Single(e => e.Type == "plan.status_changed");
            Assert.Equal("local", evt.Payload.GetProperty("actorHarness").GetString());
            Assert.Equal("pg start", evt.Payload.GetProperty("note").GetString());

            // Waiting-on and blockedReason round-trip on Pg; invalid waitingOn is refused.
            var blocked = await app.Client.PatchAsJsonAsync($"/plans/{id}/status", new
            {
                blocked = true, blockedReason = "pg wait", waitingOn = "external",
                by = "linda", harness = "glm"
            });
            blocked.EnsureSuccessStatusCode();
            var blockedDetail = await app.GetPlanAsync(id);
            Assert.Equal("pg wait", blockedDetail.GetProperty("blockedReason").GetString());
            Assert.Equal("external", blockedDetail.GetProperty("waitingOn").GetString());
            var badUnblock = await app.Client.PatchAsJsonAsync($"/plans/{id}/status",
                new { blocked = false, waitingOn = "boss", by = "linda" });
            Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, badUnblock.StatusCode);

            // Daily digest runs over the Postgres event store and returns the inline metadata.
            var until = DateTimeOffset.UtcNow.AddSeconds(1);
            var digest = await app.Get<DailyDigestService>().BuildAsync(since, until);
            var item = digest.Items.Single(i => i.PlanId == id && i.Transition.Type == "plan.status_changed");
            Assert.Equal("local", item.Transition.ActorHarness);
            Assert.Equal("PG Report Title", item.Plan!.Title);
            Assert.Equal("PG report impact.", item.Plan.UserImpact);
            Assert.Equal(dep.GetProperty("id").GetString(), item.Plan.DependsOn!.Single().Id);
            Assert.Equal(successor.GetProperty("id").GetString(), item.Plan.SupersededBy!.Single().Id);

            // Queued routed-submit target listing (preflight) is filtered, ordered and bounded
            // on the PostgreSQL store too: unfinished plan commands for worker+repo, oldest first.
            var worker = await app.Get<WorkerService>().EnsureForIdentityAsync(
                (await app.Get<IdentityService>().CreateIdentityAsync(
                    "pg-preflight-" + Guid.NewGuid().ToString("N")[..6],
                    "pw-pg-preflight", AgentHQ.Core.Auth.AuthRoles.Worker)).Id);
            var workerStore = app.Get<IWorkerStore>();
            var issued = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var first = await workerStore.InsertCommandAsync(new WorkerCommandRow
            {
                Id = "pg-cmd-1-" + Guid.NewGuid().ToString("N")[..6], WorkerId = worker.Id,
                Kind = "plan.command", Repo = "pg-preflight-repo", Actor = "a",
                Payload = "{}", IssuedAt = issued
            });
            var second = await workerStore.InsertCommandAsync(new WorkerCommandRow
            {
                Id = "pg-cmd-2-" + Guid.NewGuid().ToString("N")[..6], WorkerId = worker.Id,
                Kind = "plan.command", Repo = "pg-preflight-repo", Actor = "a",
                Payload = "{}", IssuedAt = issued + 1
            });
            await workerStore.InsertCommandAsync(new WorkerCommandRow
            {
                Id = "pg-cmd-3-" + Guid.NewGuid().ToString("N")[..6], WorkerId = worker.Id,
                Kind = "plan.command", Repo = "pg-other-repo", Actor = "a",
                Payload = "{}", IssuedAt = issued + 2
            });
            await workerStore.InsertCommandAsync(new WorkerCommandRow
            {
                Id = "pg-cmd-4-" + Guid.NewGuid().ToString("N")[..6], WorkerId = worker.Id,
                Kind = "health.check", Repo = "pg-preflight-repo", Actor = "a",
                Payload = "{}", IssuedAt = issued + 3
            });
            Assert.True(await workerStore.TrySaveResultAsync(first.Id, true, null, "h", issued + 4));
            var failed = await workerStore.InsertCommandAsync(new WorkerCommandRow
            {
                Id = "pg-cmd-5-" + Guid.NewGuid().ToString("N")[..6], WorkerId = worker.Id,
                Kind = "plan.command", Repo = "pg-preflight-repo", Actor = "a",
                Payload = "{}", IssuedAt = issued + 5
            });
            Assert.True(await workerStore.TrySaveResultAsync(failed.Id, false, "nope", "h", issued + 6));
            var pending = await workerStore.ListUnfinishedCommandsAsync(
                worker.Id, "plan.command", "pg-preflight-repo", 10);
            Assert.Equal(second.Id, Assert.Single(pending).Id);
            var limited = await workerStore.ListUnfinishedCommandsAsync(worker.Id, "plan.command", null, 1);
            Assert.Equal(second.Id, Assert.Single(limited).Id);

            // Preflight listing returns unfinished PLUS successfully finished commands for the
            // worker+repo, most recent first, bounded; failed, other-repo and other-kind commands
            // are excluded.
            var preflight = await workerStore.ListPreflightCommandsAsync(
                worker.Id, "plan.command", "pg-preflight-repo", 10);
            Assert.Equal([first.Id, second.Id], preflight.Select(c => c.Id).ToList());
            var preflightLimited = await workerStore.ListPreflightCommandsAsync(
                worker.Id, "plan.command", "pg-preflight-repo", 1);
            Assert.Equal(first.Id, Assert.Single(preflightLimited).Id);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    /// <summary>report-evidence on the hub dialect: identity harness, the done gate and gap
    /// table, facts_backfilled clearing, outcome backfill, and worker projection columns.</summary>
    [SkippableFact]
    public async Task ReportEvidence_RoundTrips_On_Postgres()
    {
        var connStr = await pg.NewDatabaseAsync();
        var app = new AgentHQApp { DbProvider = "postgres", PgConnStr = connStr, StartWatchers = false };
        await app.InitializeAsync();
        try
        {
            await app.RegisterRepositoryAsync();

            // Identity harness create/list/login/patch on the PostgreSQL identity store.
            var username = "pg-harness-" + Guid.NewGuid().ToString("N")[..6];
            var created = await PostJsonAsync(app.Client, "/auth/identities", new
            {
                username, password = "pw-pg-harness", role = "agent", harness = " GLM "
            });
            Assert.Equal("glm", created.GetProperty("harness").GetString());
            var login = await PostJsonAsync(app.Client, "/auth/login",
                new { username, password = "pw-pg-harness", grant = "token" });
            Assert.Equal("glm", login.GetProperty("identity").GetProperty("resolvedHarness").GetString());
            var patched = await app.Client.PatchAsJsonAsync($"/auth/identities/{username}", new { harness = "dsh" });
            patched.EnsureSuccessStatusCode();
            Assert.Equal("dsh", (await patched.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("harness").GetString());
            var identities = await app.Client.GetFromJsonAsync<JsonElement>("/auth/identities");
            Assert.Equal("dsh", identities.EnumerateArray()
                .Single(i => i.GetProperty("username").GetString() == username)
                .GetProperty("harness").GetString());

            // Done gate + gap detection + native facts on the PostgreSQL plan store.
            var md = """
                # PG evidence

                User impact: PG report impact.
                Origin: PG report origin

                ## Goal
                x

                ## Status Log
                FEATURE_WRITEUP: skip reason=capture-unreachable
                """;
            var plan = await PostJsonAsync(app.Client, "/plans",
                new { repo = app.RepoRoot, name = "pg evidence", markdown = md });
            var id = plan.GetProperty("id").GetString()!;
            foreach (var cmd in new[] { "start", "review", "implement", "implemented", "verify", "pass" })
                await PostJsonAsync(app.Client, $"/plans/{id}/commands",
                    new { command = cmd, note = "", by = "andy" });
            var done = await app.Client.PatchAsJsonAsync($"/plans/{id}/status", new
            {
                status = "done", by = "linda", note = "pg done",
                landedSha = "pg111", deployedSha = "pg222"
            });
            done.EnsureSuccessStatusCode();
            var detail = await app.GetPlanAsync(id);
            Assert.Equal("done", detail.GetProperty("status").GetString());
            Assert.Equal("pg111", detail.GetProperty("landedSha").GetString());
            Assert.False(detail.GetProperty("factsBackfilled").GetBoolean());
            Assert.True(detail.GetProperty("hasEvidenceGap").GetBoolean());
            var gap = detail.GetProperty("evidenceGaps").EnumerateArray().Single();
            Assert.Equal(PlanEvidenceGapKinds.WriteupCaptureUnreachable, gap.GetProperty("kind").GetString());
            Assert.Equal("local", gap.GetProperty("actorHarness").GetString());

            // A post-done outcome is a flagged backfill in the PostgreSQL event store.
            var seq = await app.LastSeqAsync();
            var outcome = await app.Client.PostAsJsonAsync($"/plans/{id}/outcome",
                new { deployedSha = "pg333", by = "linda", note = "late deploy" });
            Assert.Equal(System.Net.HttpStatusCode.OK, outcome.StatusCode);
            var after = await app.GetPlanAsync(id);
            Assert.True(after.GetProperty("factsBackfilled").GetBoolean());
            Assert.Equal("pg333", after.GetProperty("deployedSha").GetString());
            Assert.True(after.GetProperty("hasEvidenceGap").GetBoolean()); // outcome does not clear gaps
            var evt = (await app.EventsSinceAsync(seq)).Single(e =>
                e.Type == EventTypes.PlanOutcomeRecorded && e.Payload.GetProperty("planId").GetString() == id);
            Assert.True(evt.Payload.GetProperty("backfill").GetBoolean());
            Assert.True(evt.Payload.GetProperty("factsBackfilled").GetBoolean());

            // Leaving done clears facts_backfilled and deletes the gap rows (SQL CASE on PG).
            var defer = await app.Client.PatchAsJsonAsync($"/plans/{id}/status",
                new { status = "deferred", by = "linda", note = "reopened" });
            defer.EnsureSuccessStatusCode();
            var reopened = await app.GetPlanAsync(id);
            Assert.Equal("deferred", reopened.GetProperty("status").GetString());
            Assert.False(reopened.GetProperty("factsBackfilled").GetBoolean());
            Assert.False(reopened.GetProperty("hasEvidenceGap").GetBoolean());
            Assert.Empty(reopened.GetProperty("evidenceGaps").EnumerateArray());
            Assert.Empty(await app.Get<IPlanStore>().EvidenceGapsAsync(id));

            // Worker snapshot projection persists evidence_gaps + facts_backfilled on PG.
            var worker = await app.Get<WorkerService>().EnsureForIdentityAsync(
                (await app.Get<IdentityService>().CreateIdentityAsync("pg-ev-worker-" + Guid.NewGuid().ToString("N")[..6],
                    "pw-pg-ev-worker", AgentHQ.Core.Auth.AuthRoles.Worker)).Id);
            var gapsJson = JsonSerializer.Serialize(new[]
            {
                new PlanEvidenceGapView(PlanEvidenceGapKinds.WriteupCaptureUnreachable, "capture-unreachable",
                    "pg detail", DateTimeOffset.FromUnixTimeMilliseconds(1700000000000), "linda", "dsh")
            }, Dtos.Json);
            var workerRow = new WorkerPlanRow
            {
                WorkerId = worker.Id, Id = "pg-ev-plan-" + Guid.NewGuid().ToString("N")[..6],
                Slug = "pg-ev-plan", Name = "pg evidence plan", Title = "PG Evidence Plan",
                RepositoryId = "pg-ev-repo-" + Guid.NewGuid().ToString("N")[..6],
                FilePath = "docs/plans/pg-ev-plan.md", Status = "done",
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Markdown = "# PG Evidence Plan\n", FactsBackfilled = 1, EvidenceGaps = gapsJson
            };
            await app.Get<IWorkerStore>().ApplySnapshotAsync(worker.Id,
                [new WorkerRepoRow { WorkerId = worker.Id, RepoName = workerRow.RepositoryId, RootPath = "/spoke-pg" }],
                [workerRow], Array.Empty<WorkerHistoryRow>(), Array.Empty<WorkerSessionRow>(),
                Array.Empty<WorkerLessonRow>(), Array.Empty<IncomingEvent>());
            var projected = (await app.Get<IWorkerStore>().ListPlansAsync(worker.Id))
                .Single(p => p.Id == workerRow.Id);
            Assert.Equal(1, projected.FactsBackfilled);
            Assert.Equal(gapsJson, projected.EvidenceGaps);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    /// <summary>fleet-health slice 1 on the hub dialect: the report table migration applies,
    /// one row per source upserts, and get_fleet_health reads the same degraded picture the
    /// SQLite host reads (runner offline, deploy queue stuck, ticket/lease mismatch).</summary>
    [SkippableFact]
    public async Task FleetHealth_Report_RoundTrips_On_Postgres()
    {
        var connStr = await pg.NewDatabaseAsync();
        var app = await StartAppAsync(connStr);
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var posted = await PostJsonAsync(app.Client, "/fleet/health", new
            {
                schema = "fleet-health-report/v1",
                source = "nastv-build-health",
                reportedAt = now,
                runner = new { online = false, selfHostedCount = 2, onlineCount = 1, offline = new[] { "nastv-builds" } },
                deployQueue = new
                {
                    activeRuns = 1, oldestQueuedAgeSeconds = 1900, stuck = true,
                    stuckRuns = new[] { new { id = "r1", sha = "abc123", ageSeconds = 1900, status = "queued" } }
                },
                ticketLease = new
                {
                    ok = false,
                    mismatches = new[] { new { kind = "lease-holder-mismatch", detail = "resource=uat-it" } }
                },
                problems = new[] { new { kind = "deploy-queue-stuck", detail = "run=r1 ageSec=1900" } }
            });
            Assert.True(posted.GetProperty("ok").GetBoolean());

            var health = await app.Client.GetFromJsonAsync<JsonElement>("/fleet/health");
            Assert.Equal("fleet-health/v1", health.GetProperty("schema").GetString());
            Assert.Equal("degraded", health.GetProperty("state").GetString());
            Assert.Equal("nastv-build-health", health.GetProperty("source").GetString());
            Assert.InRange(health.GetProperty("ageSeconds").GetInt64(), 0L, 60L);
            Assert.Equal("problem", health.GetProperty("runner").GetProperty("status").GetString());
            Assert.Equal("stuck", health.GetProperty("deployQueue").GetProperty("status").GetString());
            Assert.Equal("mismatch", health.GetProperty("ticketLease").GetProperty("status").GetString());
            Assert.Equal(1, health.GetProperty("problemCount").GetInt32());

            // Same source upserts (no append-only history), and the row reflects the newer report.
            var store = app.Get<IFleetHealthStore>();
            var row = await store.GetLatestAsync();
            Assert.NotNull(row);
            Assert.Equal(now, row!.ReportedAt);
            var later = now + 1;
            await PostJsonAsync(app.Client, "/fleet/health", new
            {
                schema = "fleet-health-report/v1",
                source = "nastv-build-health",
                reportedAt = later,
                runner = new { online = true, selfHostedCount = 2, onlineCount = 2 },
                deployQueue = new { activeRuns = 0, oldestQueuedAgeSeconds = 0, stuck = false },
                ticketLease = new { ok = true }
            });
            Assert.Single(await store.ListLatestAsync(10));
            Assert.Equal(later, (await store.GetLatestAsync())!.ReportedAt);
            var healed = await app.Client.GetFromJsonAsync<JsonElement>("/fleet/health");
            Assert.Equal("healthy", healed.GetProperty("state").GetString());
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

}
