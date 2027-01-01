using System.Text.Json;
using AgentHQ.Api.Spoke;
using AgentHQ.Client;
using AgentHQ.Infrastructure;
using AgentHQ.Infrastructure.Events;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;
using Dapper;
using DbUp;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>Phase 2b transport: pure comparison/counts, envelope shape, WorkerStore/WorkerService
/// transport round-trip, SQLite migration upgrade, snapshot attachment, watcher lifecycle.</summary>
public class SpokeProjectionTransportTests
{
    [Fact]
    public void Envelope_PreservesEngineSnakeCaseAndExplicitNulls_AndToleratesAdditiveKeys()
    {
        var engine = new EnginePlanProjection
        {
            Stage = "implemented", Display = null, Fixing = false,
            Waiting = null, Waits = new(), StaleWaits = new(),
            Overlays = new EngineOverlays(), Terminal = false, Done = false, Abandoned = false,
            LegacyTerminal = false, DeployFact = null, Archived = false,
            PlanId = "alpha", PlanFile = "docs/plans/alpha.md", PlanIdSource = "stem",
            LedgerErrors = new(), MissingMetadata = new(),
            Freshness = "fresh", At = ProjectionTestJson.At, Main = ProjectionTestJson.MainSha,
            Error = ""
        };
        var json = ProjectionJson.SerializeEnvelope(engine);
        using (var doc = JsonDocument.Parse(json))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("contractVersion").GetInt32());
            var p = doc.RootElement.GetProperty("projection");
            Assert.Equal("implemented", p.GetProperty("stage").GetString());
            Assert.Equal(JsonValueKind.Null, p.GetProperty("display").ValueKind);
            Assert.Equal(JsonValueKind.Null, p.GetProperty("waiting").ValueKind);
            Assert.Equal(JsonValueKind.Null, p.GetProperty("deploy_fact").ValueKind);
            Assert.True(p.TryGetProperty("plan_id", out _));
            Assert.True(p.TryGetProperty("plan_file", out _));
            Assert.True(p.TryGetProperty("stale_waits", out _));
            Assert.True(p.TryGetProperty("ledger_errors", out _));
            Assert.True(p.TryGetProperty("missing_metadata", out _));
            Assert.False(p.TryGetProperty("PlanId", out _));
        }

        var parsed = ProjectionJson.TryParseEnvelope(json);
        Assert.NotNull(parsed);
        Assert.Equal("implemented", parsed!.Projection!.Stage);
        Assert.Equal("alpha", parsed.Projection.PlanId);
        Assert.Null(parsed.Projection.Display);

        // Unknown additive keys at the envelope and engine-block level are ignored.
        var additive = "{\"contractVersion\":1,\"futureEnvelopeKey\":true,\"projection\":{"
                       + "\"stage\":\"implemented\",\"futureEngineKey\":{\"x\":1},\"plan_id\":\"alpha\","
                       + "\"plan_file\":\"docs/plans/alpha.md\",\"freshness\":\"fresh\"}}";
        var parsedAdditive = ProjectionJson.TryParseEnvelope(additive);
        Assert.NotNull(parsedAdditive);
        Assert.Equal("alpha", parsedAdditive!.Projection!.PlanId);

        Assert.Null(ProjectionJson.TryParseEnvelope("{not json"));
        Assert.Null(ProjectionJson.TryParseEnvelope(""));

        // Parse is contract-version agnostic; the hub reader rejects a mismatched version.
        var v2 = ProjectionJson.TryParseEnvelope(json.Replace("\"contractVersion\":1", "\"contractVersion\":2"));
        Assert.NotNull(v2);
        Assert.Equal(2, v2!.ContractVersion);
    }

    [Fact]
    public void Comparison_Matrix_MatchesContract()
    {
        static EnginePlanProjection P(string stage, string? display = null, bool done = false,
            bool legacy = false, string error = "", bool terminal = false, bool abandoned = false,
            List<EngineLedgerError>? ledger = null) => new()
        {
            Stage = stage, Display = display, Done = done, LegacyTerminal = legacy, Error = error,
            Terminal = terminal, Abandoned = abandoned, LedgerErrors = ledger ?? new()
        };

        static void Expect(string stored, string freshness, EnginePlanProjection projection,
            string comparison, string? mapped, string reason = "",
            ProjectionAvailability availability = ProjectionAvailability.InScope,
            string? effectiveReason = null)
        {
            var result = PlanProjectionComparison.Compare(stored, freshness, projection, availability,
                effectiveReason);
            Assert.Equal(comparison, result.Comparison);
            Assert.Equal(mapped, result.MappedStatus);
            Assert.Equal(reason, result.Reason);
            Assert.Equal(comparison == "match" ? true : comparison == "mismatch" ? false : null,
                result.MatchesStored);
        }

        Expect("in_review", "fresh", P("started"), "match", "in_review");
        Expect("in_review", "fresh", P("reviewed"), "match", "in_review");
        Expect("in_review", "fresh", P("implemented"), "mismatch", "implemented");
        Expect("implemented", "fresh", P("implemented"), "match", "implemented");
        Expect("verified", "fresh", P("verified", terminal: true), "match", "verified");
        Expect("verified", "fresh", P("landed", terminal: true), "match", "verified");
        Expect("verified", "fresh", P("deployed", terminal: true), "match", "verified");
        Expect("verified", "fresh", P("archived", done: false, terminal: true), "match", "verified");
        Expect("done", "fresh", P("archived", done: true, terminal: true), "match", "done");
        Expect("abandoned", "fresh", P("abandoned", terminal: true, abandoned: true), "match", "abandoned");
        Expect("abandoned", "fresh", P("implemented", abandoned: true), "match", "abandoned");

        Expect("fixing", "fresh", P("implemented", "fixing"), "match", "fixing");
        Expect("fixing", "fresh", P("implemented", "verifying (repair)"), "match", "fixing");
        Expect("verifying", "fresh", P("implemented", "verifying"), "match", "verifying");
        Expect("implementing", "fresh", P("implemented", "implementing"), "match", "implementing");
        Expect("deferred", "fresh", P("started", "deferred"), "match", "deferred");
        Expect("implemented", "fresh", P("implemented", "blocked"), "match", "implemented");
        Expect("implemented", "fresh", P("implemented", null), "match", "implemented");

        Expect("in_review", "fresh", P("none"), "needs-baseline", null);
        Expect("in_review", "fresh", P("archived", done: true, legacy: true, terminal: true),
            "legacy-terminal", null);
        Expect("verified", "fresh", P("archived-incomplete", done: false, terminal: true),
            "archived-incomplete", null);

        Expect("implemented", "fresh", P("error", error: "boom"), "unknown", null, "projection-error");
        Expect("implemented", "fresh", P("ledger-invalid", terminal: true),
            "unknown", null, "ledger-invalid");
        Expect("implemented", "fresh", P("implemented", error: "deploy-facts-invalid: line 2"),
            "unknown", null, "deploy-facts-invalid");
        Expect("implemented", "stale", P("implemented", error: "engine-head-unknown: head differs"),
            "unknown", null, "engine-head-unknown");
        Expect("implemented", "unknown", P("implemented"), "unknown", null, "projection-unknown");
        Expect("implemented", "fresh", P("not-a-real-stage"), "unknown", null, "projection-unknown");

        Expect("implemented", "stale", P("implemented"), "stale", null, "engine-stale");
        Expect("implemented", "stale", P("implemented"), "stale", null, "fresh-ttl-expired",
            effectiveReason: "fresh-ttl-expired");
        Expect("implemented", "unknown", P("implemented"), "unknown", null, "aged-out",
            effectiveReason: "aged-out");

        Expect("implemented", "fresh", P("implemented"), "not-projected", null, "capability-missing",
            ProjectionAvailability.CapabilityMissing);
        Expect("implemented", "fresh", P("implemented"), "not-projected", null, "out-of-scope",
            ProjectionAvailability.OutOfScope);
        Expect("implemented", "fresh", P("implemented"), "not-projected", null,
            "capability-version-mismatch", ProjectionAvailability.CapabilityVersionMismatch);
        Expect("implemented", "fresh", P("implemented"), "not-projected", null, "contract-mismatch",
            ProjectionAvailability.ContractMismatch);
        Expect("implemented", "fresh", null, "not-projected", null, "no-derived-row",
            ProjectionAvailability.NoDerivedRow);
        Expect("implemented", "fresh", P("implemented"), "not-projected", null, "ambiguous-match",
            ProjectionAvailability.AmbiguousMatch);
        Expect("implemented", "fresh", null, "not-projected", null, "no-derived-row");

        // G.3: a v1 envelope that failed validation/parse can carry no typed projection and
        // is classified unknown; only a fresh row with no projection is not-projected.
        Expect("implemented", "unknown", null, "unknown", null, "projection-error",
            effectiveReason: "projection-error");
        Expect("implemented", "unknown", null, "unknown", null, "projection-unknown");
        Expect("implemented", "fresh", null, "not-projected", null, "no-derived-row");

        // E.5 step 5 order is stage error > ledger > deploy-facts > engine-head > freshness.
        Expect("implemented", "fresh",
            P("error", error: "deploy-facts-invalid: x", terminal: true,
                ledger: [new EngineLedgerError { Line = 1, Message = "bad" }]),
            "unknown", null, "projection-error");
        Expect("implemented", "fresh",
            P("implemented", error: "deploy-facts-invalid: x",
                ledger: [new EngineLedgerError { Line = 1, Message = "bad" }]),
            "unknown", null, "ledger-invalid");
        Expect("implemented", "fresh",
            P("implemented", error: "deploy-facts-invalid: x engine-head-unknown: y"),
            "unknown", null, "deploy-facts-invalid");
        Expect("implemented", "fresh", P("implemented", error: "engine-head-unknown: y"),
            "unknown", null, "engine-head-unknown");
    }

    [Fact]
    public void Counts_AreFreshOnly_AndPartitionTheSet()
    {
        PlanDerivedView D(string comparison) => new()
        {
            ContractVersion = 1, Freshness = comparison is "match" or "mismatch"
                or "needs-baseline" or "legacy-terminal" or "archived-incomplete" ? "fresh"
                : comparison is "stale" ? "stale" : "unknown",
            Comparison = comparison,
            MatchesStored = comparison == "match" ? true : comparison == "mismatch" ? false : null,
            StoredStatus = "implemented"
        };

        var counts = DerivedComparisonCounts.From(new[]
        {
            D("match"), D("mismatch"), D("needs-baseline"), D("legacy-terminal"),
            D("archived-incomplete"), D("unknown"), D("stale"), D("not-projected")
        });
        Assert.Equal(8, counts.Total);
        Assert.Equal(5, counts.Fresh);
        Assert.Equal(1, counts.Matches);
        Assert.Equal(1, counts.Mismatches);
        Assert.Equal(1, counts.NeedsBaseline);
        Assert.Equal(1, counts.LegacyTerminal);
        Assert.Equal(1, counts.ArchivedIncomplete);
        Assert.Equal(1, counts.Unknown);
        Assert.Equal(1, counts.Stale);
        Assert.Equal(1, counts.NotProjected);
        Assert.Equal(counts.Total, counts.Fresh + counts.Unknown + counts.Stale + counts.NotProjected);
        Assert.Equal(counts.Fresh, counts.Matches + counts.Mismatches + counts.NeedsBaseline
                                   + counts.LegacyTerminal + counts.ArchivedIncomplete);

        var serialized = JsonSerializer.Serialize(counts, ProjectionJson.Options);
        Assert.Contains("\"needsBaseline\":1", serialized);
        Assert.Contains("\"notProjected\":1", serialized);
        Assert.Contains("\"legacyTerminal\":1", serialized);

        var empty = DerivedComparisonCounts.From(Array.Empty<PlanDerivedView>());
        Assert.Equal(0, empty.Total);
        Assert.Equal(0, empty.Fresh + empty.Unknown + empty.Stale + empty.NotProjected);
    }

    [Fact]
    public async Task WorkerStoreAndWorkerService_RoundTrip_DerivedProjection_AndNull()
    {
        using var env = new ProjectionTestEnv();
        await using (var conn = env.Db.Open())
            await conn.ExecuteAsync(
                "INSERT INTO identities (id, username, role, password_hash, created_at) VALUES ('identity-1','worker-1','worker','x',1)");
        var workers = new WorkerStore(env.Db);
        var worker = await workers.CreateAsync("identity-1");
        var envelope = ProjectionJson.SerializeEnvelope(new EnginePlanProjection
        {
            Stage = "implemented", PlanId = "alpha", PlanFile = "docs/plans/alpha.md",
            Freshness = "fresh", At = ProjectionTestJson.At, Main = ProjectionTestJson.MainSha
        });
        var plans = new[]
        {
            new WorkerPlanRow
            {
                WorkerId = worker.Id, Id = "p1", Slug = "alpha", Name = "Alpha",
                RepositoryId = env.Repo.Id, FilePath = Path.Combine(env.PlansDir, "alpha.md"),
                Status = "implemented", Markdown = "# Alpha", DerivedProjection = envelope
            },
            new WorkerPlanRow
            {
                WorkerId = worker.Id, Id = "p2", Slug = "beta", Name = "Beta",
                RepositoryId = env.Repo.Id, FilePath = Path.Combine(env.PlansDir, "beta.md"),
                Status = "submitted", Markdown = "# Beta", DerivedProjection = null
            }
        };
        var outcome = await workers.ApplySnapshotAsync(worker.Id, Array.Empty<WorkerRepoRow>(), plans,
            Array.Empty<WorkerHistoryRow>(), Array.Empty<WorkerSessionRow>(),
            Array.Empty<WorkerLessonRow>(), Array.Empty<IncomingEvent>());
        Assert.False(outcome.RepoConflict);

        var rows = (await workers.ListPlansAsync(worker.Id)).ToDictionary(r => r.Id);
        Assert.Equal(2, rows.Count);
        Assert.Equal(envelope, rows["p1"].DerivedProjection);
        Assert.Null(rows["p2"].DerivedProjection);
        using (var doc = JsonDocument.Parse(rows["p1"].DerivedProjection!))
            Assert.Equal("implemented",
                doc.RootElement.GetProperty("projection").GetProperty("stage").GetString());

        // A malformed derived payload is opaque transport data: storage must not reject or
        // rewrite it, and status/history stay independent of it.
        var malformed = new[]
        {
            new WorkerPlanRow
            {
                WorkerId = worker.Id, Id = "p3", Slug = "gamma", Name = "Gamma",
                RepositoryId = env.Repo.Id, FilePath = Path.Combine(env.PlansDir, "gamma.md"),
                Status = "verified", Markdown = "# Gamma", DerivedProjection = "{not json"
            }
        };
        var outcome2 = await workers.ApplySnapshotAsync(worker.Id, Array.Empty<WorkerRepoRow>(), malformed,
            Array.Empty<WorkerHistoryRow>(), Array.Empty<WorkerSessionRow>(),
            Array.Empty<WorkerLessonRow>(), Array.Empty<IncomingEvent>());
        Assert.False(outcome2.RepoConflict);
        var malformedRow = Assert.Single(await workers.ListPlansAsync(worker.Id));
        Assert.Equal("{not json", malformedRow.DerivedProjection);
        Assert.Equal("verified", malformedRow.Status);

        // The WorkerService snapshot path deserializes the additive derivedProjection property
        // with the existing camelCase JSON options and stores it as an opaque string.
        var service = new WorkerService(workers, new EventStore(env.Db));
        var snapshotPlan = JsonSerializer.SerializeToElement(malformed[0], Dtos.Json);
        var snapshot = new AgentHQ.Client.Snapshot(
            new[] { new AgentHQ.Client.SnapshotRepo("nastv", env.RepoRoot) },
            new[] { new AgentHQ.Client.SnapshotPlan(snapshotPlan, "# Gamma") },
            Array.Empty<JsonElement>(), Array.Empty<JsonElement>(), Array.Empty<JsonElement>(),
            Array.Empty<AgentHQ.Client.EventDelta>());
        var applied = await service.ApplySnapshotAsync(worker.Id, snapshot);
        Assert.True(applied.Ok);
        var viaService = Assert.Single(await workers.ListPlansAsync(worker.Id));
        Assert.Equal("{not json", viaService.DerivedProjection);
        Assert.Equal("verified", viaService.Status);
        Assert.Equal("# Gamma", viaService.Markdown);
    }

    [Fact]
    public async Task SqliteMigration_UpgradesExistingWorkerPlansRow_WithNullDerived_AndCreatesCacheTables()
    {
        using var env = new ProjectionTestEnv();
        var dbPath = Path.Combine(env.Root, "pre0019-" + Guid.NewGuid().ToString("N") + ".sqlite");
        var logPath = Path.Combine(env.Root, "pre0019-migration.log");
        var cs = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();
        var asm = typeof(AgentHqDb).Assembly;
        var pre = asm.GetManifestResourceNames()
            .Where(n => n.Contains(".Migrations.", StringComparison.Ordinal)
                        && !n.Contains(".Migrations.Pg.", StringComparison.Ordinal)
                        && !n.EndsWith("0019_WorkerPlanProjection.sql", StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal)
            .Select(n =>
            {
                using var stream = asm.GetManifestResourceStream(n)!;
                using var reader = new StreamReader(stream);
                return new DbUp.Engine.SqlScript(n, reader.ReadToEnd());
            }).ToList();
        var preUpgrade = DeployChanges.To.SqliteDatabase(cs).WithScripts(pre)
            .LogToNowhere().Build();
        Assert.True(preUpgrade.PerformUpgrade().Successful);

        await using (var conn = new SqliteConnection(cs))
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

        new AgentHqDb(dbPath).Migrate(logPath);

        await using (var conn = new SqliteConnection(cs))
        {
            await conn.OpenAsync();
            var derived = await conn.ExecuteScalarAsync<string?>(
                "SELECT derived_projection FROM worker_plans WHERE worker_id='w1' AND id='p1'");
            Assert.Null(derived);
            var cacheTable = await conn.ExecuteScalarAsync<long>(
                "SELECT COUNT(1) FROM sqlite_master WHERE type='table' AND name='plan_projection'");
            Assert.Equal(1, cacheTable);
            var runTable = await conn.ExecuteScalarAsync<long>(
                "SELECT COUNT(1) FROM sqlite_master WHERE type='table' AND name='plan_projection_run'");
            Assert.Equal(1, runTable);
            var index = await conn.ExecuteScalarAsync<long>(
                "SELECT COUNT(1) FROM sqlite_master WHERE type='index' AND name='plan_projection_repo_file_idx'");
            Assert.Equal(1, index);
        }

        var workers = new WorkerStore(new AgentHqDb(dbPath));
        var existing = Assert.Single(await workers.ListPlansAsync("w1"));
        Assert.Null(existing.DerivedProjection);
        Assert.Equal("implemented", existing.Status);

        var envelope = ProjectionJson.SerializeEnvelope(new EnginePlanProjection
        {
            Stage = "implemented", PlanId = "p1", PlanFile = "docs/plans/alpha.md",
            Freshness = "fresh", At = ProjectionTestJson.At, Main = ProjectionTestJson.MainSha
        });
        existing.DerivedProjection = envelope;
        var applied = await workers.ApplySnapshotAsync("w1", Array.Empty<WorkerRepoRow>(),
            new[] { existing }, Array.Empty<WorkerHistoryRow>(), Array.Empty<WorkerSessionRow>(),
            Array.Empty<WorkerLessonRow>(), Array.Empty<IncomingEvent>());
        Assert.False(applied.RepoConflict);
        var roundTripped = Assert.Single(await workers.ListPlansAsync("w1"));
        Assert.Equal(envelope, roundTripped.DerivedProjection);
    }

    [Fact]
    public async Task SnapshotBuilder_AttachesEffectiveEnvelopes_ByPathThenIdentity_WithNoGuesses()
    {
        using var env = new ProjectionTestEnv();
        env.WritePayload(ProjectionTestJson.Run(new[]
        {
            new PlanSpec("alpha", "docs/plans/alpha.md", "implemented",
                Waits: new[] { ProjectionTestJson.Wait() }),
            new PlanSpec("beta", "docs/plans/beta.md", "implemented"),
            new PlanSpec("amb1", "docs/plans/ambiguous.md", "implemented"),
            new PlanSpec("amb2", "docs/plans/ambiguous.md", "implemented"),
            new PlanSpec("orphan", "docs/plans/orphan.md", "implemented")
        }));
        var projections = env.Service();
        Assert.True((await projections.RefreshNowAsync()).Ok);

        var otherRoot = Path.Combine(env.Root, "other-repo");
        Directory.CreateDirectory(Path.Combine(otherRoot, "docs", "plans"));
        var otherRepo = await env.Repos.RegisterAsync(otherRoot, "local", null);

        var plans = new PlanStore(env.Db);
        async Task InsertAsync(string repoId, string slug, string filePath)
        {
            await plans.InsertAsync(new PlanRow
            {
                Id = Guid.NewGuid().ToString(), Slug = slug, Name = slug, Title = slug,
                RepositoryId = repoId, FilePath = filePath, Status = "implemented",
                ContentHash = "h", CreatedAt = 1, UpdatedAt = 1
            });
        }
        await InsertAsync(env.Repo.Id, "alpha", Path.Combine(env.PlansDir, "alpha.md"));
        await InsertAsync(env.Repo.Id, "beta", Path.Combine(env.PlansDir, "done", "beta.md"));
        await InsertAsync(env.Repo.Id, "gamma", Path.Combine(env.PlansDir, "gamma.md"));
        await InsertAsync(env.Repo.Id, "ambiguous", Path.Combine(env.PlansDir, "ambiguous.md"));
        await InsertAsync(otherRepo.Id, "other-alpha", Path.Combine(otherRoot, "docs", "plans", "alpha.md"));

        var builder = new SpokeSnapshotBuilder(plans, new SessionStore(env.Db), env.Repos,
            new EventStore(env.Db), _ => "# markdown", projections);
        var (snapshot, _) = await builder.BuildAsync("worker-1");
        var bySlug = snapshot.plans.ToDictionary(p => p.plan.GetProperty("slug").GetString()!,
            p => p.plan);
        Assert.Equal(5, bySlug.Count);

        static string? Derived(JsonElement plan) =>
            plan.TryGetProperty("derivedProjection", out var d) && d.ValueKind == JsonValueKind.String
                ? d.GetString()
                : null;

        var alpha = Derived(bySlug["alpha"]);
        Assert.NotNull(alpha);
        using (var doc = JsonDocument.Parse(alpha!))
        {
            var projection = doc.RootElement.GetProperty("projection");
            Assert.Equal("alpha", projection.GetProperty("plan_id").GetString());
            Assert.Equal("fresh", projection.GetProperty("freshness").GetString());
            Assert.Equal("decision-1", projection.GetProperty("waiting").GetProperty("link").GetString());
            Assert.Equal(JsonValueKind.Null, projection.GetProperty("display").ValueKind);
        }
        var beta = Derived(bySlug["beta"]);
        Assert.NotNull(beta); // path differs (archive re-point) -> plan_id/slug identity
        using (var doc = JsonDocument.Parse(beta!))
            Assert.Equal("beta", doc.RootElement.GetProperty("projection").GetProperty("plan_id").GetString());
        Assert.Null(Derived(bySlug["gamma"])); // no cached row
        Assert.NotNull(bySlug["gamma"]);
        Assert.Null(Derived(bySlug["ambiguous"])); // two cache rows match the path: no guess
        Assert.Null(Derived(bySlug["other-alpha"])); // another repository is out of scope
        Assert.DoesNotContain(snapshot.plans, p => p.plan.GetProperty("slug").GetString() == "orphan");

        // A fresh service over the same cache (pre-first-run) sends startup-downgraded copies
        // while the cache keeps the engine's original fresh rows.
        var startup = env.Service();
        var startupBuilder = new SpokeSnapshotBuilder(plans, new SessionStore(env.Db), env.Repos,
            new EventStore(env.Db), _ => "# markdown", startup);
        var (startupSnapshot, _) = await startupBuilder.BuildAsync("worker-1");
        var startupAlpha = startupSnapshot.plans
            .Select(p => p.plan).Single(p => p.GetProperty("slug").GetString() == "alpha");
        var startupDerived = Derived(startupAlpha);
        Assert.NotNull(startupDerived);
        using (var doc = JsonDocument.Parse(startupDerived!))
        {
            var projection = doc.RootElement.GetProperty("projection");
            Assert.Equal("stale", projection.GetProperty("freshness").GetString());
            Assert.Equal("startup-refresh-pending", projection.GetProperty("error").GetString());
        }
        var stored = (await env.Store.LoadAsync(env.Repo.Id)).Single(r => r.PlanId == "alpha");
        using (var doc = JsonDocument.Parse(stored.ProjectionJson))
            Assert.Equal("fresh", doc.RootElement.GetProperty("projection").GetProperty("freshness").GetString());
    }

    [Fact]
    public async Task PlanService_OwnsBothWatchers_AndStateWatcher_DebouncesAndToleratesMissingDir()
    {
        using var env = new ProjectionTestEnv();
        var plans = new PlanStore(env.Db);
        var events = new EventStore(env.Db);
        var projections = env.Service();
        var planService = new PlanService(plans, env.Repos, events, claimTtl: null,
            projection: projections);
        planService.StartWatcher(env.Repo);
        try
        {
            var watchers = planService.Watchers.ToList();
            Assert.Contains(watchers, w => w is PlanDirWatcher);
            Assert.Contains(watchers, w => w is PlanStateWatcher);
            var stateWatcher = watchers.OfType<PlanStateWatcher>().Single();
            Assert.True(stateWatcher.IsWatching);
        }
        finally
        {
            foreach (var watcher in planService.Watchers) watcher.Dispose();
        }

        // Direct watcher: debounce coalesces a burst into one callback.
        var changes = 0;
        using var debounced = new PlanStateWatcher(env.Repo, _ =>
        {
            Interlocked.Increment(ref changes);
            return Task.CompletedTask;
        }, TimeSpan.FromMilliseconds(150));
        debounced.Start();
        Assert.True(await WaitUntilAsync(() => Task.FromResult(debounced.IsWatching), 3000));
        File.WriteAllText(Path.Combine(env.StateDir, "alpha.jsonl"), "{\"line\":1}\n");
        await Task.Delay(50);
        File.WriteAllText(Path.Combine(env.StateDir, "_deploy-facts.jsonl"), "{\"line\":2}\n");
        await Task.Delay(40);
        File.WriteAllText(Path.Combine(env.StateDir, "beta.jsonl"), "{\"line\":3}\n");
        Assert.True(await WaitUntilAsync(() => Task.FromResult(Volatile.Read(ref changes) >= 1), 4000),
            "state watcher should fire for *.jsonl changes");
        await Task.Delay(500);
        Assert.Equal(1, Volatile.Read(ref changes));
        debounced.Dispose();

        // Missing .state at start: the watcher waits, then attaches once the directory appears.
        var missingRoot = Path.Combine(env.Root, "missing-state");
        Directory.CreateDirectory(Path.Combine(missingRoot, "docs", "plans"));
        var missingRepo = await env.Repos.RegisterAsync(missingRoot, "local", null);
        var missingChanged = 0;
        using var missing = new PlanStateWatcher(missingRepo, _ =>
        {
            Interlocked.Increment(ref missingChanged);
            return Task.CompletedTask;
        }, TimeSpan.FromMilliseconds(100));
        missing.Start();
        Assert.False(missing.IsWatching);
        Directory.CreateDirectory(Path.Combine(missingRoot, "docs", "plans", ".state"));
        Assert.True(await WaitUntilAsync(() => Task.FromResult(missing.IsWatching), 5000),
            "state watcher should attach after the directory appears");
        File.WriteAllText(Path.Combine(missingRoot, "docs", "plans", ".state", "x.jsonl"), "{}\n");
        Assert.True(await WaitUntilAsync(() => Task.FromResult(Volatile.Read(ref missingChanged) >= 1), 4000),
            "state watcher should fire after late attach");
    }

    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> condition, int timeoutMs)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds < timeoutMs)
        {
            if (await condition()) return true;
            await Task.Delay(25);
        }
        return await condition();
    }
}
