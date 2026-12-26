using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure;
using AgentHQ.Infrastructure.Events;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;

namespace AgentHQ.Api.Cli;

/// <summary>
/// `reconcile-plans [--apply] [--repo &lt;id-or-root&gt;]`: correlate plan rows with plan files on
/// each repository's origin/main tree, classify every row, correct the ledger through
/// PlanService, and set priorities from docs/outstanding-work. Dry-run by default — with no
/// `--apply` it writes nothing (rows, history, events, files, schema). Operates only on a
/// local SQLite store and local git checkouts; never creates or migrates the database.
/// </summary>
public static class ReconcilePlans
{
    public const string Usage =
        "usage: reconcile-plans [--apply] [--repo <repository id or root path>]";

    public static async Task<int> RunAsync(string[] args, TextWriter output, string? dbPath = null,
        Func<string, string?>? environment = null)
    {
        var getEnv = environment ?? Environment.GetEnvironmentVariable;
        var apply = false;
        string? repoRef = null;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--apply")
            {
                apply = true;
            }
            else if (arg == "--repo")
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1])
                    || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    output.WriteLine("reconcile-plans: --repo requires a value");
                    output.WriteLine(Usage);
                    return 1;
                }
                repoRef = args[++i];
            }
            else
            {
                output.WriteLine($"reconcile-plans: unknown argument '{arg}'");
                output.WriteLine(Usage);
                return 1;
            }
        }

        var provider = (getEnv("AGENTHQ_DB_PROVIDER") ?? "")
            .Trim().ToLowerInvariant();
        if (provider.Length > 0 && provider != "sqlite")
        {
            output.WriteLine(
                $"reconcile-plans: AGENTHQ_DB_PROVIDER='{provider}' is not supported — this CLI only operates on local SQLite (unset it or set AGENTHQ_DB_PROVIDER=sqlite)");
            return 1;
        }

        var resolvedDb = dbPath
                         ?? getEnv("AGENTHQ_DB")
                         ?? Path.Combine(Program.DataDir, "agent-hq.sqlite");
        if (!File.Exists(resolvedDb))
        {
            output.WriteLine(
                $"reconcile-plans: database not found at {resolvedDb} — this command never creates or migrates a database");
            return 1;
        }

        var db = new AgentHqDb(resolvedDb);
        var events = new EventStore(db);
        var repositories = new RepositoryStore(db, Program.ResolveWorktreesRoot());
        var plansStore = new PlanStore(db);
        var planService = new PlanService(plansStore, repositories, events);
        var service = new PlanReconcileService(plansStore, repositories, events, planService);

        ReconcilePlan plan;
        try
        {
            plan = await service.BuildReportAsync(repoRef);
        }
        catch (InvalidOperationException ex)
        {
            output.WriteLine($"reconcile-plans: {ex.Message}");
            return 1;
        }

        output.Write(PlanReconcilePlanner.Render(plan));

        if (!apply)
        {
            output.WriteLine("dry-run: no changes written (pass --apply to execute the actions)");
            return 0;
        }

        var result = await service.ApplyAsync(plan);
        foreach (var warning in result.Warnings)
            output.WriteLine($"apply warning: {warning}");
        output.WriteLine($"apply: applied={result.Applied} failed={result.Failed}");
        return result.Failed > 0 ? 1 : 0;
    }
}
