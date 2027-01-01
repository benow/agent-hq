using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentHQ.Infrastructure.Events;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;
using Dapper;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>Phase 2b transport/store slice — options and fake-engine runner tests (contract
/// §E). All fixtures are repo-local under .scratch/projection-tests; no /tmp, network, live hub
/// or real NASTV engine is used.</summary>
public class PlanProjectionServiceTests
{
    [Fact]
    public void Options_Defaults_And_Environment_Match_Contract()
    {
        var d = new PlanProjectionOptions();
        Assert.False(d.Enabled);
        Assert.Equal("", d.Repository);
        Assert.Equal("scripts/nastv-plan-state.sh", d.EnginePath);
        Assert.Equal(300, d.TimeoutSeconds);
        Assert.True(d.Fetch);
        Assert.True(d.FetchBranches);
        Assert.Equal(5, d.QuietSeconds);
        Assert.Equal(60, d.MinRefreshIntervalSeconds);
        Assert.Equal(500, d.WatchDebounceMilliseconds);
        Assert.Equal(65536, d.MaxEnvelopeBytes);
        Assert.Equal(4194304, d.MaxCacheBytes);
        Assert.Empty(d.ValidationErrors());

        var env = new Dictionary<string, string?>
        {
            ["AGENTHQ_PLAN_PROJECTION_ENABLED"] = "true",
            ["AGENTHQ_PLAN_PROJECTION_REPOSITORY"] = "nastv",
            ["AGENTHQ_PLAN_PROJECTION_ENGINE"] = "tools/engine.sh",
            ["AGENTHQ_PLAN_PROJECTION_TIMEOUT_SECONDS"] = "42",
            ["AGENTHQ_PLAN_PROJECTION_FETCH"] = "false",
            ["AGENTHQ_PLAN_PROJECTION_FETCH_BRANCHES"] = "0",
            ["AGENTHQ_PLAN_PROJECTION_QUIET_SECONDS"] = "7",
            ["AGENTHQ_PLAN_PROJECTION_MIN_REFRESH_SECONDS"] = "11",
            ["AGENTHQ_PLAN_PROJECTION_WATCH_DEBOUNCE_MS"] = "123"
        };
        var o = PlanProjectionOptions.FromEnvironment(k => env.GetValueOrDefault(k));
        Assert.True(o.Enabled);
        Assert.Equal("nastv", o.Repository);
        Assert.Equal("tools/engine.sh", o.EnginePath);
        Assert.Equal(42, o.TimeoutSeconds);
        Assert.False(o.Fetch);
        Assert.False(o.FetchBranches);
        Assert.Equal(7, o.QuietSeconds);
        Assert.Equal(11, o.MinRefreshIntervalSeconds);
        Assert.Equal(123, o.WatchDebounceMilliseconds);
        Assert.Equal(65536, o.MaxEnvelopeBytes);
        Assert.Equal(4194304, o.MaxCacheBytes);
        Assert.Empty(o.ValidationErrors());

        var invalid = new PlanProjectionOptions
        {
            Enabled = true, Repository = "", TimeoutSeconds = 0, QuietSeconds = -1,
            MinRefreshIntervalSeconds = -1, WatchDebounceMilliseconds = -1,
            MaxEnvelopeBytes = 10, MaxCacheBytes = 5
        };
        var errors = invalid.ValidationErrors();
        Assert.Contains(errors, e => e.Contains("Repository"));
        Assert.Contains(errors, e => e.Contains("TimeoutSeconds"));
        Assert.Contains(errors, e => e.Contains("QuietSeconds"));
        Assert.Contains(errors, e => e.Contains("MinRefreshIntervalSeconds"));
        Assert.Contains(errors, e => e.Contains("WatchDebounceMilliseconds"));
        Assert.Contains(errors, e => e.Contains("MaxEnvelopeBytes must be <= MaxCacheBytes"));
    }

    [Fact]
    public async Task FreshRun_StoresSnakeCaseEnvelope_AndEffectiveRows_AsIs()
    {
        using var env = new ProjectionTestEnv();
        var payload = ProjectionTestJson.Run(new[]
        {
            new PlanSpec("alpha", "docs/plans/alpha.md", "implemented",
                Waits: new[] { ProjectionTestJson.Wait() })
        });
        env.WritePayload(payload);
        var service = env.Service();
        var changed = 0;
        service.ProjectionChanged = () =>
        {
            Interlocked.Increment(ref changed);
            return Task.CompletedTask;
        };

        var result = await service.RefreshNowAsync();

        Assert.True(result.Ok, result.Error);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(1, result.PlanCount);
        Assert.Equal("ok", result.FetchState);
        Assert.Equal(ProjectionTestJson.MainSha, result.EngineHead);
        Assert.False(result.TimedOut);
        Assert.Equal(1, changed);

        var cached = Assert.Single(await env.Store.LoadAsync(env.Repo.Id));
        Assert.Equal(env.Repo.Id, cached.RepositoryId);
        Assert.Equal("alpha", cached.PlanId);
        Assert.Equal("docs/plans/alpha.md", cached.PlanFile);
        Assert.True(cached.UpdatedAt > 0);
        Assert.Contains("\"contractVersion\":1", cached.ProjectionJson);
        Assert.Contains("\"plan_id\":\"alpha\"", cached.ProjectionJson);
        Assert.Contains("\"plan_file\":\"docs/plans/alpha.md\"", cached.ProjectionJson);
        Assert.Contains("\"display\":null", cached.ProjectionJson);
        Assert.Contains("\"deploy_fact\":null", cached.ProjectionJson);
        Assert.Contains("\"waiting\":{", cached.ProjectionJson);
        Assert.Contains("\"plan_id_source\":\"stem\"", cached.ProjectionJson);

        var run = await env.Store.GetRunAsync(env.Repo.Id);
        Assert.NotNull(run);
        Assert.Equal(1, run!.LastOk);
        Assert.Equal("", run.LastError);
        Assert.Equal(ProjectionTestJson.At, run.LastAttemptAt);
        Assert.Equal(ProjectionTestJson.At, run.LastSuccessAt);
        Assert.Equal(ProjectionTestJson.MainSha, run.LastEngineHead);
        Assert.Equal("ok", run.LastFetchState);
        Assert.Equal(1, run.ContractVersion);

        var effective = Assert.Single(await service.GetEffectiveAsync());
        Assert.Equal(cached.ProjectionJson, effective.ProjectionJson);
        using (var doc = JsonDocument.Parse(effective.ProjectionJson))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("contractVersion").GetInt32());
            var projection = doc.RootElement.GetProperty("projection");
            Assert.Equal("implemented", projection.GetProperty("stage").GetString());
            Assert.Equal(JsonValueKind.Null, projection.GetProperty("display").ValueKind);
            Assert.Equal("fresh", projection.GetProperty("freshness").GetString());
            Assert.Equal("", projection.GetProperty("error").GetString());
            Assert.Equal("decision-1", projection.GetProperty("waiting").GetProperty("link").GetString());
            Assert.Equal(JsonValueKind.Null,
                projection.GetProperty("overlays").GetProperty("markers")
                    .GetProperty("implementation-started").ValueKind);
        }

        var args = await env.ReadArgsAsync();
        var argLine = Assert.Single(args);
        Assert.Contains("--repo " + env.RepoRoot, argLine);
        Assert.Contains("--fetch-branches", argLine);
        Assert.Contains("shadow --json", argLine);
        Assert.Equal("nastv", await service.GetCapabilityRepositoryNameAsync());

        // The fake engine and the runner never write plans, receipts or events (no synthetic
        // plan.projection_changed); stored status/history stay untouched.
        Assert.False(File.Exists(Path.Combine(env.PlansDir, "alpha.md")));
        Assert.Empty(Directory.GetFiles(env.StateDir));
        await using (var conn = env.Db.Open())
        {
            Assert.Equal(0, await conn.ExecuteScalarAsync<long>("SELECT COUNT(1) FROM events"));
            Assert.Equal(0, await conn.ExecuteScalarAsync<long>("SELECT COUNT(1) FROM plans"));
            Assert.Equal(0, await conn.ExecuteScalarAsync<long>("SELECT COUNT(1) FROM plan_status_history"));
        }
    }

    [Fact]
    public async Task FetchPolicy_ControlsArgs_AndNoFetchObservation_IsCached()
    {
        using var env = new ProjectionTestEnv();
        env.WritePayload(ProjectionTestJson.Run(new[]
        {
            new PlanSpec("beta", "docs/plans/beta.md", "implemented", Freshness: "stale",
                Error: "no-fetch")
        }, freshness: "stale", fetchState: "no-fetch", fetchMain: "not-attempted",
            fetchBranches: "not-attempted"));
        var noFetch = env.Service(env.Options(fetch: false));
        var r1 = await noFetch.RefreshNowAsync();
        Assert.True(r1.Ok, r1.Error);
        Assert.Equal("no-fetch", r1.FetchState);
        var args1 = await env.ReadArgsAsync();
        Assert.Contains("--no-fetch", args1[^1]);
        Assert.DoesNotContain("--fetch-branches", args1[^1]);
        var cached = Assert.Single(await env.Store.LoadAsync(env.Repo.Id));
        using (var doc = JsonDocument.Parse(cached.ProjectionJson))
        {
            var p = doc.RootElement.GetProperty("projection");
            Assert.Equal("stale", p.GetProperty("freshness").GetString());
            Assert.Equal("no-fetch", p.GetProperty("error").GetString());
        }
        Assert.Equal("no-fetch", (await env.Store.GetRunAsync(env.Repo.Id))!.LastFetchState);

        // Fetch without branch fetching: neither --no-fetch nor --fetch-branches is passed.
        env.WritePayload(ProjectionTestJson.Run(new[]
        {
            new PlanSpec("beta", "docs/plans/beta.md", "implemented", Freshness: "stale",
                Error: "branch-fetch-not-enabled")
        }, freshness: "stale", fetchState: "partial", fetchMain: "ok", fetchBranches: "failed",
            fetchError: "branch-fetch-not-enabled: origin/topic"));
        var noBranches = env.Service(env.Options(fetch: true, fetchBranches: false));
        var r2 = await noBranches.RefreshNowAsync();
        Assert.True(r2.Ok, r2.Error);
        Assert.Equal("partial", r2.FetchState);
        var args2 = await env.ReadArgsAsync();
        Assert.Equal(2, args2.Length);
        Assert.DoesNotContain("--no-fetch", args2[^1]);
        Assert.DoesNotContain("--fetch-branches", args2[^1]);
        Assert.Contains("shadow --json", args2[^1]);
    }

    [Fact]
    public async Task WholeRunFailures_PreserveLastGood_AndServeItStale()
    {
        using var env = new ProjectionTestEnv();
        var valid = ProjectionTestJson.Run(new[]
        {
            new PlanSpec("alpha", "docs/plans/alpha.md", "implemented")
        }).ToJsonString();
        env.WritePayload(valid);
        var service = env.Service();

        var cases = new (string Mode, string Expected)[]
        {
            ("nonzero", "engine-exit-7"),
            ("badjson", "engine-stdout-not-single-json"),
            ("warn", "engine-stdout-not-single-json"),
            ("empty", "engine-output-empty")
        };
        foreach (var (mode, expected) in cases)
        {
            env.WriteMode("ok");
            env.WritePayload(valid);
            var ok = await service.RefreshNowAsync();
            Assert.True(ok.Ok, $"precondition for {mode}: {ok.Error}");
            var before = Assert.Single(await env.Store.LoadAsync(env.Repo.Id));

            env.WriteMode(mode);
            var failed = await service.RefreshNowAsync();

            Assert.False(failed.Ok, mode);
            Assert.Contains(expected, failed.Error);
            var after = Assert.Single(await env.Store.LoadAsync(env.Repo.Id));
            Assert.Equal(before.ProjectionJson, after.ProjectionJson);
            var run = await env.Store.GetRunAsync(env.Repo.Id);
            Assert.Equal(0, run!.LastOk);
            Assert.NotEqual("", run.LastError);
            Assert.Equal(ProjectionTestJson.At, run.LastSuccessAt);
            Assert.Equal(ProjectionTestJson.MainSha, run.LastEngineHead);
            Assert.Equal("ok", run.LastFetchState);

            var effective = Assert.Single(await service.GetEffectiveAsync());
            using var doc = JsonDocument.Parse(effective.ProjectionJson);
            var projection = doc.RootElement.GetProperty("projection");
            Assert.Equal("stale", projection.GetProperty("freshness").GetString());
            Assert.StartsWith("last-run-failed: ", projection.GetProperty("error").GetString());
            Assert.Contains(failed.Error, projection.GetProperty("error").GetString());
            using var stored = JsonDocument.Parse(before.ProjectionJson);
            Assert.Equal("fresh",
                stored.RootElement.GetProperty("projection").GetProperty("freshness").GetString());
        }
    }

    [Fact]
    public async Task Failure_WithNoLastGood_YieldsNoDerivedRows_AndFailedRunMetadata()
    {
        using var env = new ProjectionTestEnv();
        env.WritePayload(ProjectionTestJson.Run(new[]
        {
            new PlanSpec("alpha", "docs/plans/alpha.md", "implemented")
        }));
        env.WriteMode("nonzero");
        var service = env.Service();

        var result = await service.RefreshNowAsync();

        Assert.False(result.Ok);
        Assert.Contains("engine-exit-7", result.Error);
        Assert.Empty(await env.Store.LoadAsync(env.Repo.Id));
        var run = await env.Store.GetRunAsync(env.Repo.Id);
        Assert.Equal(0, run!.LastOk);
        Assert.NotEqual("", run.LastError);
        Assert.Equal("", run.LastSuccessAt);
        Assert.Empty(await service.GetEffectiveAsync());
    }

    [Fact]
    public async Task Timeout_KillsChild_PreservesLastGood_AndFailsVisibly()
    {
        using var env = new ProjectionTestEnv();
        env.WritePayload(ProjectionTestJson.Run(new[]
        {
            new PlanSpec("alpha", "docs/plans/alpha.md", "implemented")
        }));
        env.WriteMode("ok");
        var service = env.Service(env.Options(timeoutSeconds: 1));
        Assert.True((await service.RefreshNowAsync()).Ok);
        var before = Assert.Single(await env.Store.LoadAsync(env.Repo.Id));

        env.WriteMode("sleep");
        var stopwatch = Stopwatch.StartNew();
        var failed = await service.RefreshNowAsync();
        stopwatch.Stop();

        Assert.False(failed.Ok);
        Assert.True(failed.TimedOut);
        Assert.Contains("engine-timeout", failed.Error);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(12),
            $"timeout should kill the child promptly, took {stopwatch.Elapsed}");
        var after = Assert.Single(await env.Store.LoadAsync(env.Repo.Id));
        Assert.Equal(before.ProjectionJson, after.ProjectionJson);
        var run = await env.Store.GetRunAsync(env.Repo.Id);
        Assert.Equal(0, run!.LastOk);
        Assert.Equal(ProjectionTestJson.At, run.LastSuccessAt);
        var effective = Assert.Single(await service.GetEffectiveAsync());
        using var doc = JsonDocument.Parse(effective.ProjectionJson);
        Assert.Equal("stale",
            doc.RootElement.GetProperty("projection").GetProperty("freshness").GetString());
        Assert.StartsWith("last-run-failed: ",
            doc.RootElement.GetProperty("projection").GetProperty("error").GetString());

        using var env2 = new ProjectionTestEnv();
        env2.WritePayload(ProjectionTestJson.Run(new[]
        {
            new PlanSpec("alpha", "docs/plans/alpha.md", "implemented")
        }));
        env2.WriteMode("sleep");
        var service2 = env2.Service(env2.Options(timeoutSeconds: 1));
        var failed2 = await service2.RefreshNowAsync();
        Assert.False(failed2.Ok);
        Assert.True(failed2.TimedOut);
        Assert.Empty(await env2.Store.LoadAsync(env2.Repo.Id));
        Assert.Empty(await service2.GetEffectiveAsync());
    }

    [Fact]
    public async Task InvalidEngineSchema_IsAFailedRun_NotAnEmptySuccess()
    {
        var cases = new (string Name, Func<JsonObject> Payload, string Expected)[]
        {
            ("wrong version", () =>
            {
                var root = ProjectionTestJson.Run(new[]
                {
                    new PlanSpec("alpha", "docs/plans/alpha.md", "implemented")
                });
                ((JsonObject)root["projection"]!)["version"] = 2;
                return root;
            }, "unsupported-projection-version"),
            ("missing projection", () =>
            {
                var root = ProjectionTestJson.Run(new[]
                {
                    new PlanSpec("alpha", "docs/plans/alpha.md", "implemented")
                });
                root.Remove("projection");
                return root;
            }, "invalid-engine-schema"),
            ("duplicate cache key", () => ProjectionTestJson.Run(new[]
            {
                new PlanSpec("dup", "docs/plans/dup.md", "implemented"),
                new PlanSpec("dup", "docs/plans/dup-2.md", "implemented")
            }), "duplicate-plan-id"),
            ("stage/state mismatch", () =>
            {
                var root = ProjectionTestJson.Run(new[]
                {
                    new PlanSpec("alpha", "docs/plans/alpha.md", "implemented")
                });
                ((JsonObject)((JsonArray)root["plans"]!)[0]!)["state"] = "reviewed";
                return root;
            }, "stage/state mismatch"),
            ("missing per-plan display", () =>
            {
                var root = ProjectionTestJson.Run(new[]
                {
                    new PlanSpec("alpha", "docs/plans/alpha.md", "implemented")
                });
                ((JsonObject)((JsonArray)root["plans"]!)[0]!["projection"]!).Remove("display");
                return root;
            }, "display"),
            ("wrong field type", () =>
            {
                var root = ProjectionTestJson.Run(new[]
                {
                    new PlanSpec("alpha", "docs/plans/alpha.md", "implemented")
                });
                ((JsonObject)((JsonArray)root["plans"]!)[0]!["projection"]!)["fixing"] = "no";
                return root;
            }, "fixing")
        };

        foreach (var (name, payload, expected) in cases)
        {
            using var env = new ProjectionTestEnv();
            env.WritePayload(payload());
            var service = env.Service();
            var result = await service.RefreshNowAsync();
            Assert.False(result.Ok, name);
            Assert.Contains(expected, result.Error);
            Assert.Empty(await env.Store.LoadAsync(env.Repo.Id));
            Assert.Empty(await service.GetEffectiveAsync());
            Assert.Equal(0, (await env.Store.GetRunAsync(env.Repo.Id))!.LastOk);
        }
    }

    [Fact]
    public async Task EnvelopeAndCacheCaps_AreFailedRuns()
    {
        using var env = new ProjectionTestEnv();
        env.WritePayload(ProjectionTestJson.Run(new[]
        {
            new PlanSpec("alpha", "docs/plans/alpha.md", "implemented",
                Waits: new[] { ProjectionTestJson.Wait() })
        }));
        var tiny = env.Service(env.Options(maxEnvelopeBytes: 100, maxCacheBytes: 100000));
        var r1 = await tiny.RefreshNowAsync();
        Assert.False(r1.Ok);
        Assert.Contains("projection-envelope-too-large", r1.Error);
        Assert.Empty(await env.Store.LoadAsync(env.Repo.Id));

        using var env2 = new ProjectionTestEnv();
        var specs = Enumerable.Range(0, 8)
            .Select(i => new PlanSpec($"p{i}", $"docs/plans/p{i}.md", "implemented",
                Waits: new[] { ProjectionTestJson.Wait(link: $"decision-{i}") }))
            .ToArray();
        var root = ProjectionTestJson.Run(specs);
        env2.WritePayload(root);
        var perPlan = new List<int>();
        foreach (var plan in ((JsonArray)root["plans"]!).Cast<JsonObject>())
        {
            var raw = plan["projection"]!.ToJsonString();
            var envelope = "{\"contractVersion\":1,\"projection\":" + raw + "}";
            perPlan.Add(Encoding.UTF8.GetByteCount(envelope));
        }
        var maxEnvelope = perPlan.Max();
        var total = perPlan.Sum();
        Assert.True(total - 1 > maxEnvelope + 100, "fixture must fit each envelope under a cache cap smaller than the total");
        var capped = env2.Service(env2.Options(maxEnvelopeBytes: maxEnvelope + 100,
            maxCacheBytes: total - 1));
        Assert.Empty(capped.Options.ValidationErrors());
        var r2 = await capped.RefreshNowAsync();
        Assert.False(r2.Ok);
        Assert.Contains("projection-cache-too-large", r2.Error);
        Assert.Empty(await env2.Store.LoadAsync(env2.Repo.Id));
        Assert.Equal(0, (await env2.Store.GetRunAsync(env2.Repo.Id))!.LastOk);
    }

    [Fact]
    public async Task StartupEffectiveFreshness_DowngradesOnCopy_AndPreservesUnknown()
    {
        var cases = new (string Name, string Freshness, string Error, string ExpectedFreshness,
            string ExpectedError)[]
        {
            ("fresh", "fresh", "", "stale", "startup-refresh-pending"),
            ("stale with specific error", "stale", "no-fetch", "stale", "no-fetch"),
            ("stale with empty error", "stale", "", "stale", "startup-refresh-pending"),
            ("unknown", "unknown", "engine-head-unknown", "unknown", "engine-head-unknown")
        };

        foreach (var (name, freshness, error, expectedFreshness, expectedError) in cases)
        {
            using var env = new ProjectionTestEnv();
            env.WritePayload(ProjectionTestJson.Run(new[]
            {
                new PlanSpec("alpha", "docs/plans/alpha.md", "implemented",
                    Freshness: freshness, Error: error)
            }, freshness: freshness));
            var first = env.Service();
            var ok = await first.RefreshNowAsync();
            Assert.True(ok.Ok, $"{name}: {ok.Error}");
            var stored = Assert.Single(await env.Store.LoadAsync(env.Repo.Id));

            // A new process/service before the first run of this process: last-good rows are
            // downgraded on the effective copy only.
            var restarted = env.Service();
            var effective = Assert.Single(await restarted.GetEffectiveAsync());
            using var doc = JsonDocument.Parse(effective.ProjectionJson);
            var projection = doc.RootElement.GetProperty("projection");
            Assert.Equal(expectedFreshness, projection.GetProperty("freshness").GetString());
            Assert.Equal(expectedError, projection.GetProperty("error").GetString());
            var unchanged = Assert.Single(await env.Store.LoadAsync(env.Repo.Id));
            Assert.Equal(stored.ProjectionJson, unchanged.ProjectionJson);
        }
    }

    [Fact]
    public async Task FailedRun_PreservesUnknownFreshness_OverStaleDowngrade()
    {
        using var env = new ProjectionTestEnv();
        env.WritePayload(ProjectionTestJson.Run(new[]
        {
            new PlanSpec("alpha", "docs/plans/alpha.md", "implemented",
                Freshness: "unknown", Error: "engine-head-unknown")
        }, freshness: "unknown"));
        var service = env.Service();
        Assert.True((await service.RefreshNowAsync()).Ok);

        env.WriteMode("nonzero");
        var failed = await service.RefreshNowAsync();
        Assert.False(failed.Ok);

        var effective = Assert.Single(await service.GetEffectiveAsync());
        using var doc = JsonDocument.Parse(effective.ProjectionJson);
        var projection = doc.RootElement.GetProperty("projection");
        Assert.Equal("unknown", projection.GetProperty("freshness").GetString());
        Assert.Equal("engine-head-unknown", projection.GetProperty("error").GetString());
    }

    [Fact]
    public async Task SuccessfulRun_ReplacesAndPrunesCache_AndEmptyRunClearsIt()
    {
        using var env = new ProjectionTestEnv();
        env.WritePayload(ProjectionTestJson.Run(new[]
        {
            new PlanSpec("alpha", "docs/plans/alpha.md", "implemented"),
            new PlanSpec("beta", "docs/plans/beta.md", "implemented")
        }));
        var service = env.Service();
        Assert.True((await service.RefreshNowAsync()).Ok);
        Assert.Equal(2, (await env.Store.LoadAsync(env.Repo.Id)).Count);

        env.WritePayload(ProjectionTestJson.Run(new[]
        {
            new PlanSpec("alpha", "docs/plans/alpha.md", "verified")
        }));
        var second = await service.RefreshNowAsync();
        Assert.True(second.Ok, second.Error);
        var rows = await env.Store.LoadAsync(env.Repo.Id);
        var alpha = Assert.Single(rows);
        Assert.Equal("alpha", alpha.PlanId);
        using (var doc = JsonDocument.Parse(alpha.ProjectionJson))
            Assert.Equal("verified",
                doc.RootElement.GetProperty("projection").GetProperty("stage").GetString());

        env.WritePayload(ProjectionTestJson.Run(Array.Empty<PlanSpec>()));
        var third = await service.RefreshNowAsync();
        Assert.True(third.Ok, third.Error);
        Assert.Empty(await env.Store.LoadAsync(env.Repo.Id));
        Assert.Empty(await service.GetEffectiveAsync());
        Assert.Equal(1, (await env.Store.GetRunAsync(env.Repo.Id))!.LastOk);
        // No skip-cache: each due refresh invoked the engine (three manual refreshes, three runs).
        Assert.Equal(3, (await env.ReadArgsAsync()).Length);
    }

    [Fact]
    public async Task MissingOrNonExecutableEngine_FailsVisibly()
    {
        using var env = new ProjectionTestEnv();
        env.WritePayload(ProjectionTestJson.Run(new[]
        {
            new PlanSpec("alpha", "docs/plans/alpha.md", "implemented")
        }));
        var missing = env.Service(env.Options(enginePath: "scripts/does-not-exist.sh"));
        var r1 = await missing.RefreshNowAsync();
        Assert.False(r1.Ok);
        Assert.Contains("engine-not-found", r1.Error);
        Assert.Empty(await env.Store.LoadAsync(env.Repo.Id));
        var run = await env.Store.GetRunAsync(env.Repo.Id);
        Assert.Equal(0, run!.LastOk);
        Assert.Contains("engine-not-found", run.LastError);

        File.SetUnixFileMode(env.EnginePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var nonExec = env.Service();
        var r2 = await nonExec.RefreshNowAsync();
        Assert.False(r2.Ok);
        Assert.Contains("engine-not-executable", r2.Error);
        Assert.Empty(await env.Store.LoadAsync(env.Repo.Id));
    }

    [Fact]
    public async Task RepositoryResolution_MissingAmbiguousWrongPlansDir_DisablesScope()
    {
        using var env = new ProjectionTestEnv();
        env.WritePayload(ProjectionTestJson.Run(Array.Empty<PlanSpec>()));

        var missing = env.Service(env.Options(repository: "not-registered"));
        Assert.Null(await missing.ResolveRepositoryAsync());
        Assert.Null(await missing.GetCapabilityRepositoryNameAsync());
        var r1 = await missing.RefreshNowAsync();
        Assert.False(r1.Ok);
        Assert.Contains("not registered", r1.Error);
        Assert.Empty(await missing.GetEffectiveAsync());

        // Same basename under two roots is ambiguous; the configured id still resolves.
        var other = Path.Combine(env.Root, "other", "nastv");
        Directory.CreateDirectory(Path.Combine(other, "docs", "plans"));
        await env.Repos.RegisterAsync(other, "local", null);
        var ambiguous = env.Service(env.Options(repository: "nastv"));
        Assert.Null(await ambiguous.ResolveRepositoryAsync());
        var r2 = await ambiguous.RefreshNowAsync();
        Assert.False(r2.Ok);
        Assert.Contains("ambiguous", r2.Error);
        var byId = env.Service(env.Options(repository: env.Repo.Id));
        Assert.Equal(env.Repo.Id, (await byId.ResolveRepositoryAsync())!.Id);

        var custom = Path.Combine(env.Root, "custom");
        Directory.CreateDirectory(Path.Combine(custom, "plans"));
        var customRepo = await env.Repos.RegisterAsync(custom, "local", null, plansDir: "plans");
        var wrongDir = env.Service(env.Options(repository: customRepo.Id));
        Assert.Null(await wrongDir.ResolveRepositoryAsync());
        var r3 = await wrongDir.RefreshNowAsync();
        Assert.False(r3.Ok);
        Assert.Contains("docs/plans", r3.Error);

        var invalid = env.Service(env.Options(enabled: true, repository: ""));
        Assert.False(invalid.IsUsable);
        Assert.Null(await invalid.GetCapabilityRepositoryNameAsync());
        var r4 = await invalid.RefreshNowAsync();
        Assert.False(r4.Ok);
        Assert.Contains("invalid options", r4.Error);

        var disabled = env.Service(env.Options(enabled: false));
        var r5 = await disabled.RefreshNowAsync();
        Assert.False(r5.Ok);
        Assert.Contains("disabled", r5.Error);
        Assert.Empty(await disabled.GetEffectiveAsync());
    }

    [Fact]
    public async Task BackgroundLoop_RunsStartupImmediately_CoalescesDirty_AndRateLimits()
    {
        using var env = new ProjectionTestEnv();
        env.WritePayload(ProjectionTestJson.Run(new[]
        {
            new PlanSpec("alpha", "docs/plans/alpha.md", "implemented")
        }));
        env.WriteMode("slowok"); // 600 ms per child, records start time before sleeping
        var service = env.Service(env.Options(quietSeconds: 0, minRefreshSeconds: 1, timeoutSeconds: 10));
        using var cts = new CancellationTokenSource();
        service.Start(cts.Token);
        try
        {
            Assert.True(await WaitUntilAsync(async () => (await env.ReadRunsAsync()).Count >= 1, 8000),
                "startup run should start immediately");

            // Dirty repeatedly while the first run is still in flight: one pending follow-up.
            for (var i = 0; i < 5; i++) service.MarkDirty(env.Repo.Id, "test-during-run");
            Assert.True(await WaitUntilAsync(async () => (await env.ReadRunsAsync()).Count >= 2, 8000),
                "one follow-up run should start after the min interval");
            // Measure the service-side run starts, not the child's runs.log timestamps: under
            // CI load the first bash child can write its marker ~1s late while the second is
            // prompt, which made a marker-gap assertion look like an 11ms min-interval breach
            // even though the scheduler's own clock respected the 1s wait.
            var starts = service.RunStartTimes;
            Assert.True(starts.Count >= 2, $"service should record both run starts; got {starts.Count}");
            var gap = starts[1] - starts[0];
            Assert.True(gap >= TimeSpan.FromMilliseconds(900),
                $"second service run start must respect the 1s min interval; got {gap.TotalMilliseconds:F0}ms");

            // A new dirty burst while the second run is in flight coalesces to one third run.
            for (var i = 0; i < 2; i++) service.MarkDirty(env.Repo.Id, "test-during-run-2");
            Assert.True(await WaitUntilAsync(async () => (await env.ReadRunsAsync()).Count >= 3, 8000),
                "one more follow-up run should start");
            var startsAfterThird = service.RunStartTimes;
            Assert.True(startsAfterThird.Count >= 3,
                $"service should record the third run start; got {startsAfterThird.Count}");
            var nextGap = startsAfterThird[2] - startsAfterThird[1];
            Assert.True(nextGap >= TimeSpan.FromMilliseconds(900),
                $"third service run start must respect the 1s min interval; got {nextGap.TotalMilliseconds:F0}ms");
            await Task.Delay(1400);
            Assert.Equal(3, (await env.ReadRunsAsync()).Count);
            Assert.Equal(3, service.RunStartTimes.Count);
        }
        finally
        {
            cts.Cancel();
            await service.StopAsync();
        }
    }

    [Fact]
    public async Task BackgroundLoop_NeverOverlapsTwoEngineChildren()
    {
        using var env = new ProjectionTestEnv();
        env.WritePayload(ProjectionTestJson.Run(new[]
        {
            new PlanSpec("alpha", "docs/plans/alpha.md", "implemented")
        }));
        env.WriteMode("slowok"); // 600 ms; the fake engine records atomic lock + start/end markers
        var service = env.Service(env.Options(quietSeconds: 0, minRefreshSeconds: 0, timeoutSeconds: 10));
        using var cts = new CancellationTokenSource();
        service.Start(cts.Token);
        try
        {
            Assert.True(await WaitUntilAsync(async () => (await env.ReadRunsAsync()).Count >= 1, 8000),
                "startup run should start immediately");
            // Dirty the scope while the first child is still running. With quiet=0 and
            // min-refresh=0 the follow-up is due at once, so only single-flight prevents overlap.
            service.MarkDirty(env.Repo.Id, "overlap-test");
            Assert.True(await WaitUntilAsync(async () =>
                    (await env.ReadChildrenAsync()).Count(l => l.StartsWith("end ", StringComparison.Ordinal)) >= 2,
                8000), "both engine children should finish");

            var children = await env.ReadChildrenAsync();
            var starts = children
                .Where(l => l.StartsWith("start ", StringComparison.Ordinal))
                .Select(l => double.Parse(l["start ".Length..], CultureInfo.InvariantCulture))
                .OrderBy(x => x).ToList();
            var ends = children
                .Where(l => l.StartsWith("end ", StringComparison.Ordinal))
                .Select(l => double.Parse(l[4..], CultureInfo.InvariantCulture))
                .OrderBy(x => x).ToList();
            Assert.Equal(2, starts.Count);
            Assert.Equal(2, ends.Count);
            // Atomic lock proof: a second concurrently running child would have failed mkdir and
            // recorded its pid here. No wall-clock threshold or margin is involved.
            Assert.Empty(await env.ReadOverlapsAsync());
            // Monotonic /proc/uptime proof: the second child may start only after the first ends.
            Assert.True(ends[0] <= starts[1],
                $"children overlapped: first ended at {ends[0]:F2}s, second started at {starts[1]:F2}s");
        }
        finally
        {
            cts.Cancel();
            await service.StopAsync();
        }
    }

    [Fact]
    public async Task PlanFileWatcher_Adoption_MarksProjectionDirty_AndRefreshesCache()
    {
        using var env = new ProjectionTestEnv();
        var plans = new PlanStore(env.Db);
        var events = new EventStore(env.Db);
        var projections = env.Service(env.Options(quietSeconds: 0, minRefreshSeconds: 0, timeoutSeconds: 10));
        env.WritePayload(ProjectionTestJson.Run(new[]
        {
            new PlanSpec("alpha", "docs/plans/alpha.md", "implemented")
        }));
        var planService = new PlanService(plans, env.Repos, events, projection: projections);
        using var cts = new CancellationTokenSource();
        try
        {
            planService.StartWatcher(env.Repo);
            projections.Start(cts.Token);
            Assert.True(await WaitUntilAsync(async () =>
                    (await env.Store.LoadAsync(env.Repo.Id)).Any(r => r.PlanId == "alpha"), 10000),
                "the initial engine run should populate the cache");
            // Let the repo-registration/startup follow-up settle before changing the payload.
            await Task.Delay(700);
            var runsBefore = (await env.ReadRunsAsync()).Count;

            env.WritePayload(ProjectionTestJson.Run(new[]
            {
                new PlanSpec("alpha", "docs/plans/alpha.md", "implemented"),
                new PlanSpec("beta", "docs/plans/beta.md", "implemented")
            }));
            await File.WriteAllTextAsync(Path.Combine(env.PlansDir, "beta.md"),
                AgentHQApp.PlanMarkdown("beta projection"));
            Assert.True(await WaitUntilAsync(async () =>
                    (await plans.GetBySlugAsync(env.Repo.Id, "beta")) is not null, 15000),
                "the plan watcher should adopt beta.md");
            Assert.True(await WaitUntilAsync(async () =>
                    (await env.Store.LoadAsync(env.Repo.Id)).Any(r => r.PlanId == "beta"), 10000),
                "adoption must mark projection dirty and refresh the cache promptly");

            Assert.True((await env.ReadRunsAsync()).Count > runsBefore,
                "adoption should trigger a new engine run");
            var log = await events.ReadSinceAsync(0);
            Assert.Contains(log, e => e.Type == "plan.created");
            Assert.DoesNotContain(log, e => e.Type == "plan.projection_changed");
        }
        finally
        {
            cts.Cancel();
            await projections.StopAsync();
            foreach (var watcher in planService.Watchers) watcher.Dispose();
        }
    }

    [Fact]
    public async Task Submit_MarksProjectionDirty_AndRefreshesCache()
    {
        using var env = new ProjectionTestEnv();
        var plans = new PlanStore(env.Db);
        var events = new EventStore(env.Db);
        var projections = env.Service(env.Options(quietSeconds: 0, minRefreshSeconds: 0, timeoutSeconds: 10));
        env.WritePayload(ProjectionTestJson.Run(new[]
        {
            new PlanSpec("alpha", "docs/plans/alpha.md", "implemented")
        }));
        var planService = new PlanService(plans, env.Repos, events, projection: projections);
        using var cts = new CancellationTokenSource();
        try
        {
            projections.Start(cts.Token);
            Assert.True(await WaitUntilAsync(async () =>
                    (await env.Store.LoadAsync(env.Repo.Id)).Any(r => r.PlanId == "alpha"), 10000),
                "the initial engine run should populate the cache");
            await Task.Delay(300);
            var runsBefore = (await env.ReadRunsAsync()).Count;

            env.WritePayload(ProjectionTestJson.Run(new[]
            {
                new PlanSpec("alpha", "docs/plans/alpha.md", "implemented"),
                new PlanSpec("submitted", "docs/plans/submitted.md", "implemented")
            }));
            var (plan, _) = await planService.SubmitAsync(env.Repo, "submitted",
                AgentHQApp.PlanMarkdown("submitted projection"));
            Assert.Equal("submitted", plan.Slug);
            Assert.True(await WaitUntilAsync(async () =>
                    (await env.Store.LoadAsync(env.Repo.Id)).Any(r => r.PlanId == "submitted"), 10000),
                "submit must mark projection dirty and refresh the cache promptly");
            Assert.True((await env.ReadRunsAsync()).Count > runsBefore,
                "submit should trigger a new engine run");
            var log = await events.ReadSinceAsync(0);
            Assert.Contains(log, e => e.Type == "plan.created");
            Assert.DoesNotContain(log, e => e.Type == "plan.projection_changed");
        }
        finally
        {
            cts.Cancel();
            await projections.StopAsync();
        }
    }

    [Fact]
    public async Task MarkDirty_IgnoresOtherRepositories_OnceResolved()
    {
        using var env = new ProjectionTestEnv();
        env.WritePayload(ProjectionTestJson.Run(new[]
        {
            new PlanSpec("alpha", "docs/plans/alpha.md", "implemented")
        }));
        var service = env.Service();
        await service.ResolveRepositoryAsync();
        service.MarkDirty("some-other-repo", "watcher");
        // No run was triggered by the ignored signal; an explicit refresh still works.
        Assert.Empty(await env.ReadArgsAsync());
        var result = await service.RefreshNowAsync();
        Assert.True(result.Ok, result.Error);
        var args = await env.ReadArgsAsync();
        Assert.Single(args);
    }

    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> condition, int timeoutMs)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds < timeoutMs)
        {
            if (await condition()) return true;
            await Task.Delay(25);
        }
        return await condition();
    }
}
