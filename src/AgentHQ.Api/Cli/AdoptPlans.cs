using System.Text.Json.Serialization;
using AgentHQ.Infrastructure;
using AgentHQ.Infrastructure.Events;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using Serilog;

namespace AgentHQ.Api.Cli;

/// <summary>
/// `adopt-plans [rootPath]`: bootstrap a repository's drafted plan files into the store
/// (part 4/8 — the spoke's REST writes are withheld, so a spoke bootstraps through this).
/// Registers the repository if missing, starts nothing (no watchers in a CLI run — the
/// service adopts them live next start), and adopts every markdown file in docs/plans
/// (top level and one directory deep) that is not already registered. Skips lessons.md.
/// </summary>
public static class AdoptPlans
{
    public static async Task<int> RunAsync(string[] args)
    {
        var rootPath = args.Length > 0 ? Path.GetFullPath(args[0]) : null;
        if (rootPath is null || !Directory.Exists(rootPath))
        {
            Console.Error.WriteLine("adopt-plans: pass an existing repository root path");
            return 1;
        }

        var dbPath = Environment.GetEnvironmentVariable("AGENTHQ_DB")
                     ?? Path.Combine(Program.DataDir, "agent-hq.sqlite");
        Log.Logger = new LoggerConfiguration().MinimumLevel.Warning().WriteTo.Console().CreateLogger();
        var db = new AgentHqDb(dbPath);
        db.Migrate();
        var events = new EventStore(db);
        var repos = new RepositoryStore(db, Program.ResolveWorktreesRoot());
        var plansStore = new PlanStore(db);
        var plans = new PlanService(plansStore, repos, events, Log.Logger);

        var repo = await repos.ResolveByCwdAsync(rootPath)
                   ?? await repos.RegisterAsync(rootPath, "zcode", null);

        var plansDir = Path.Combine(rootPath, repo.PlansDir);
        if (!Directory.Exists(plansDir))
        {
            Console.Error.WriteLine($"adopt-plans: no plans directory at {plansDir}");
            return 1;
        }

        var files = Directory.EnumerateFiles(plansDir, "*.md", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith("lessons.md", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var adopted = 0;
        var refreshed = 0;
        var skipped = 0;
        foreach (var file in files)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (string.IsNullOrWhiteSpace(name)) { skipped++; continue; }
            var relative = Path.GetRelativePath(rootPath, file);
            // Bootstrap heuristics: files under a done/ directory are DONE (they were
            // finished outside the lifecycle), and a plan's timestamps are its file's —
            // it may be months old and "43m ago" for all of them misleads everyone.
            var mtime = File.GetLastWriteTimeUtc(file);
            var inferredStatus = file.Replace('\\', '/').Contains("/done/", StringComparison.OrdinalIgnoreCase)
                ? "done" : null;
            try
            {
                var existing = await plansStore.FindByFilePathAsync(repo.Id, file);
                if (existing is null)
                {
                    var (plan, _, _) = await plans.RegisterExistingAsync(repo, file, name);
                    adopted++;
                    Console.WriteLine($"adopted: {relative}");
                    existing = plan;
                }
                if (inferredStatus is not null && existing.Status != inferredStatus)
                {
                    await plansStore.SetStatusAsync(existing.Id, inferredStatus);
                    refreshed++;
                }
                await StampTimes(db, existing.Id, mtime);
            }
            catch (Exception ex)
            {
                skipped++;
                Console.WriteLine($"skipped:  {relative} — {ex.Message}");
            }
        }
        Console.WriteLine($"adopt-plans: {adopted} adopted, {refreshed} status-refreshed, {skipped} skipped in {Path.GetFileName(rootPath.TrimEnd('/'))}");
        return 0;
    }

    /// <summary>Backdates a plan row to its file's mtime (direct update — the CLI is the
    /// projection bootstrap, not a lifecycle actor).</summary>
    private static async Task StampTimes(AgentHqDb db, string planId, DateTimeOffset mtime)
    {
        var ms = mtime.ToUnixTimeMilliseconds();
        await using var conn = db.Open();
        await Dapper.SqlMapper.ExecuteAsync(conn,
            "UPDATE plans SET created_at = MIN(created_at, @ms), updated_at = @ms WHERE id = @id",
            new { ms, id = planId });
    }
}
