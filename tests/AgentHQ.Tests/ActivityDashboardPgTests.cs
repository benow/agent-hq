using System.Net.Http.Json;
using System.Text.Json;
using AgentHQ.Infrastructure;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using Dapper;
using DbUp;
using DbUp.Postgresql;
using Npgsql;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// PostgreSQL coverage for the activity dashboard's finished_at migration and status paths
/// (activity-dashboard V2/V3). Skipped with a named reason when Docker is absent — the SQLite
/// suite in <see cref="ActivityDashboardTests"/> always runs.
/// </summary>
public class ActivityDashboardPgTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private async Task<string> RunPreFinishedAtMigrationsAsync()
    {
        var connStr = await pg.NewDatabaseAsync();
        var asm = typeof(AgentHqPgDb).Assembly;
        var pre = asm.GetManifestResourceNames()
            .Where(n => n.Contains(".Migrations.Pg.", StringComparison.Ordinal)
                        && !n.EndsWith("0010_PlanFinishedAt.sql", StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal)
            .Select(n =>
            {
                using var stream = asm.GetManifestResourceStream(n)!;
                using var reader = new StreamReader(stream);
                var name = n[(n.IndexOf(".Migrations.Pg.", StringComparison.Ordinal) + ".Migrations.Pg.".Length)..];
                return new DbUp.Engine.SqlScript(name, reader.ReadToEnd());
            }).ToList();
        var up = DeployChanges.To.PostgresqlDatabase(connStr)
            .WithScripts(pre)
            .JournalToPostgresqlTable("public", "AgentHqPgSchemaVersions")
            .LogTo(new DbUp.Engine.Output.ConsoleUpgradeLog())
            .Build();
        Assert.True(up.PerformUpgrade().Successful);
        return connStr;
    }

    [SkippableFact]
    public async Task Migration_Backfills_FinishedAt_For_Existing_Terminal_Rows_On_Postgres()
    {
        var connStr = await RunPreFinishedAtMigrationsAsync();
        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                "INSERT INTO repositories (id, root_path, provider, plans_dir, is_default, first_seen_at) VALUES ('r1', '/repo', 'zcode', 'docs/plans', 0, 1)");
            foreach (var (id, status, updated) in new[]
                     {
                         ("p-verified", "verified", 1000L),
                         ("p-done", "done", 2000L),
                         ("p-implementing", "implementing", 3000L),
                     })
            {
                await conn.ExecuteAsync(
                    @"INSERT INTO plans (id, slug, name, repository_id, file_path, status, priority, is_blocked,
                          content_hash, checked, total, version, created_at, updated_at)
                      VALUES (@id, @id, @id, 'r1', @file, @status, 0, 0, 'h', 0, 0, 1, 500, @updated)",
                    new { id, file = "/repo/docs/plans/" + id + ".md", status, updated });
            }
        }

        var logPath = Path.Combine(Path.GetTempPath(), "agenthq-pg-mig-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            new AgentHqPgDb(connStr).Migrate(logPath);
        }
        finally
        {
            try { File.Delete(logPath); } catch (IOException) { }
        }

        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            var rows = (await conn.QueryAsync<(string Id, long? FinishedAt)>(
                "SELECT id, finished_at FROM plans ORDER BY id")).ToList();
            Assert.Equal(1000L, rows.Single(r => r.Id == "p-verified").FinishedAt);
            Assert.Equal(2000L, rows.Single(r => r.Id == "p-done").FinishedAt);
            Assert.Null(rows.Single(r => r.Id == "p-implementing").FinishedAt);
        }
    }

    [SkippableFact]
    public async Task FinishedAt_Transitions_And_Dashboard_Answer_On_Postgres()
    {
        var connStr = await pg.NewDatabaseAsync();
        // StartWatchers=false + store registration: the dashboard tests never depend on a
        // file watcher, and keeping inotify instances low protects the parallel full suite.
        var app = new AgentHQApp { DbProvider = "postgres", PgConnStr = connStr, StartWatchers = false };
        await app.InitializeAsync();
        try
        {
            var repo = await app.Get<IRepositoryStore>().RegisterAsync(app.RepoRoot, "zcode", null);
            var created = await (await app.Client.PostAsJsonAsync("/plans",
                new { repo = repo.Id, name = "pg-dashboard", markdown = AgentHQApp.PlanMarkdown() }))
                .Content.ReadFromJsonAsync<JsonElement>();
            var id = created.GetProperty("id").GetString()!;

            // Drive implementing -> implemented -> verifying -> verified through the real
            // service path, then verify the store persisted finished_at.
            var commands = new[] { "start", "review", "implement", "implemented", "verify", "pass" };
            foreach (var command in commands)
            {
                var resp = await app.Client.PostAsJsonAsync($"/plans/{id}/commands",
                    new { command, note = "", by = "andy" });
                resp.EnsureSuccessStatusCode();
            }
            var store = app.Get<IPlanStore>();
            var verified = (await store.GetAsync(id))!;
            Assert.Equal("verified", verified.Status);
            Assert.NotNull(verified.FinishedAt);

            var dash = await app.Client.GetFromJsonAsync<JsonElement>("/dashboard");
            Assert.Contains(dash.GetProperty("recentlyFinished").EnumerateArray(),
                i => i.GetProperty("id").GetString() == id);

            // Leaving verified clears it; entering done sets it again.
            var defer = await app.Client.PatchAsJsonAsync($"/plans/{id}/status",
                new { status = "deferred", by = "andy", note = "hold" });
            defer.EnsureSuccessStatusCode();
            Assert.Null((await store.GetAsync(id))!.FinishedAt);

            var second = await (await app.Client.PostAsJsonAsync("/plans",
                new { repo = repo.Id, name = "pg-dashboard-done", markdown = AgentHQApp.PlanMarkdown() }))
                .Content.ReadFromJsonAsync<JsonElement>();
            var secondId = second.GetProperty("id").GetString()!;
            foreach (var command in commands.Append("done"))
            {
                var resp = await app.Client.PostAsJsonAsync($"/plans/{secondId}/commands",
                    new { command, note = "", by = "andy" });
                resp.EnsureSuccessStatusCode();
            }
            var doneRow = (await store.GetAsync(secondId))!;
            Assert.Equal("done", doneRow.Status);
            Assert.NotNull(doneRow.FinishedAt);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [SkippableFact]
    public async Task Description_And_Writeup_Links_Persist_On_Postgres()
    {
        var connStr = await pg.NewDatabaseAsync();
        var app = new AgentHQApp { DbProvider = "postgres", PgConnStr = connStr, StartWatchers = false };
        await app.InitializeAsync();
        try
        {
            var repo = await app.Get<IRepositoryStore>().RegisterAsync(app.RepoRoot, "zcode", null);
            var created = await (await app.Client.PostAsJsonAsync("/plans", new
            {
                repo = repo.Id, name = "pg-evidence-plan", markdown = AgentHQApp.PlanMarkdown(),
                description = "PG explicit description"
            })).Content.ReadFromJsonAsync<JsonElement>();
            var id = created.GetProperty("id").GetString()!;
            var detail = await app.GetPlanAsync(id);
            Assert.Equal("PG explicit description", detail.GetProperty("description").GetString());

            var recorded = await app.Client.PostAsJsonAsync("/api/feature-writeups", new
            {
                title = "PG write-up", body = "Linked on PostgreSQL.", planId = id,
                howToView = "Open the plan's Evidence tab."
            });
            recorded.EnsureSuccessStatusCode();
            var rec = await recorded.Content.ReadFromJsonAsync<JsonElement>();
            var writeupId = rec.GetProperty("id").GetString()!;
            var detailAfter = await app.GetPlanAsync(id);
            var linked = detailAfter.GetProperty("writeups").EnumerateArray()
                .Single(w => w.GetProperty("id").GetString() == writeupId);
            Assert.Equal("Open the plan's Evidence tab.", linked.GetProperty("howToView").GetString());

            // Backfill matcher path on the PostgreSQL store: only empty plan_id rows change.
            var store = app.Get<IFeatureWriteupStore>();
            var unlinked = new FeatureWriteupRow
            {
                Id = Guid.NewGuid().ToString("D"), Title = "pg-evidence-plan shipped",
                Body = "The pg-evidence-plan feature is complete.", Audience = "andy",
                RecordedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            await store.InsertAsync(unlinked);
            var report = await app.Get<FeatureWriteupService>().BackfillPlanLinksAsync();
            Assert.Contains(report.Linked, l => l.WriteupId == unlinked.Id && l.PlanId == id);
            Assert.Equal(id, (await store.GetAsync(unlinked.Id))!.PlanId);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
