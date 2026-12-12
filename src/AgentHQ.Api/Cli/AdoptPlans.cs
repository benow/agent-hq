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
    public static int Run(string[] args)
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

        var repo = repos.ResolveByCwdAsync(rootPath).GetAwaiter().GetResult()
                   ?? repos.RegisterAsync(rootPath, "zcode", null).GetAwaiter().GetResult();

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
        var skipped = 0;
        foreach (var file in files)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (string.IsNullOrWhiteSpace(name)) { skipped++; continue; }
            var existing = plansStore.FindByFilePathAsync(repo.Id, file).GetAwaiter().GetResult();
            if (existing is not null) { skipped++; continue; }
            try
            {
                plans.RegisterExistingAsync(repo, file, name).GetAwaiter().GetResult();
                adopted++;
                Console.WriteLine($"adopted: {Path.GetRelativePath(rootPath, file)}");
            }
            catch (Exception ex)
            {
                skipped++;
                Console.WriteLine($"skipped:  {Path.GetRelativePath(rootPath, file)} — {ex.Message}");
            }
        }
        Console.WriteLine($"adopt-plans: {adopted} adopted, {skipped} skipped in {Path.GetFileName(rootPath.TrimEnd('/'))}");
        return 0;
    }
}
