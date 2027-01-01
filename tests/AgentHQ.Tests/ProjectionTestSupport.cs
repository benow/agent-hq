using System.Text.Json.Nodes;
using AgentHQ.Infrastructure;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;

namespace AgentHQ.Tests;

/// <summary>Repo-local scratch root for projection tests. No /tmp: scratch lives under the
/// worktree's gitignored .scratch directory and is deleted by each fixture.</summary>
internal static class ProjectionTestPaths
{
    public static string ScratchRoot => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".scratch", "projection-tests"));
}

/// <summary>A throwaway repository + SQLite database + executable fake engine. Mirrors the
/// ReconcileGitRepo idea without git and without /tmp: local temp root, checked-in fake
/// scripts/nastv-plan-state.sh that emits the payload the test writes and records its argv and
/// run timestamps. No network, no real NASTV engine, no live hub.</summary>
internal sealed class ProjectionTestEnv : IDisposable
{
    private const string EngineScript = """
        #!/usr/bin/env bash
        set -u
        here="$(cd "$(dirname "$0")/.." && pwd)"
        dir="$here/.fake-engine"
        mkdir -p "$dir"
        printf '%s\n' "$*" >> "$dir/args.log"
        stamp() { awk '{print $1}' /proc/uptime; }
        # Atomic single-child detector: a second concurrently running engine cannot take the
        # lock and records the overlap; the lock is released on exit. Together with the
        # monotonic /proc/uptime start/end markers this proves the runner's intervals never
        # overlap without relying on a wall-clock margin.
        locked=0
        if mkdir "$dir/active.lock" 2>/dev/null; then
          locked=1
        else
          printf '%s\n' "$$" >> "$dir/overlaps.log"
        fi
        finish() {
          printf 'end %s\n' "$(stamp)" >> "$dir/children.log"
          if [ "$locked" = 1 ]; then rmdir "$dir/active.lock" 2>/dev/null || true; fi
        }
        trap finish EXIT
        printf 'start %s\n' "$(stamp)" >> "$dir/children.log"
        printf '%s\n' "$(date +%s%3N)" >> "$dir/runs.log"
        mode="$(cat "$dir/mode" 2>/dev/null || echo ok)"
        payload="$dir/payload.json"
        case "$mode" in
          ok) cat "$payload" ;;
          slowok) sleep 0.6; cat "$payload" ;;
          sleep) sleep 30; cat "$payload" ;;
          nonzero) echo "fake engine failed" >&2; exit 7 ;;
          warn) echo "WARN fake engine warning"; cat "$payload" ;;
          empty) : ;;
          badjson) printf 'not json' ;;
          *) echo "unknown fake mode $mode" >&2; exit 9 ;;
        esac
        """;

    public string Root { get; }
    public string RepoRoot { get; }
    public string PlansDir { get; }
    public string StateDir { get; }
    public string EnginePath { get; }
    public string ControlDir { get; }
    public string PayloadPath { get; }
    public string ModePath { get; }
    public string ArgsPath { get; }
    public string RunsPath { get; }
    public string ChildrenPath { get; }
    public string OverlapsPath { get; }
    public string DbPath { get; }
    public AgentHqDb Db { get; }
    public RepositoryStore Repos { get; }
    public PlanProjectionStore Store { get; }
    public RepositoryRow Repo { get; }

    public ProjectionTestEnv()
    {
        Root = Path.Combine(ProjectionTestPaths.ScratchRoot, Guid.NewGuid().ToString("N"));
        RepoRoot = Path.Combine(Root, "nastv");
        PlansDir = Path.Combine(RepoRoot, "docs", "plans");
        StateDir = Path.Combine(PlansDir, ".state");
        var scriptsDir = Path.Combine(RepoRoot, "scripts");
        EnginePath = Path.Combine(scriptsDir, "nastv-plan-state.sh");
        ControlDir = Path.Combine(RepoRoot, ".fake-engine");
        PayloadPath = Path.Combine(ControlDir, "payload.json");
        ModePath = Path.Combine(ControlDir, "mode");
        ArgsPath = Path.Combine(ControlDir, "args.log");
        RunsPath = Path.Combine(ControlDir, "runs.log");
        ChildrenPath = Path.Combine(ControlDir, "children.log");
        OverlapsPath = Path.Combine(ControlDir, "overlaps.log");
        DbPath = Path.Combine(Root, "projection.sqlite");

        Directory.CreateDirectory(PlansDir);
        Directory.CreateDirectory(scriptsDir);
        Directory.CreateDirectory(ControlDir);
        Directory.CreateDirectory(StateDir);
        File.WriteAllText(EnginePath, EngineScript);
        File.SetUnixFileMode(EnginePath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        WriteMode("ok");

        Db = new AgentHqDb(DbPath);
        Db.Migrate(Path.Combine(Root, "migrations.log"));
        Repos = new RepositoryStore(Db);
        Store = new PlanProjectionStore(Db);
        Repo = Repos.RegisterAsync(RepoRoot, "local", null, isDefault: true).GetAwaiter().GetResult();
    }

    public void WriteMode(string mode) => File.WriteAllText(ModePath, mode);
    public void WritePayload(string json) => File.WriteAllText(PayloadPath, json);

    public void WritePayload(JsonNode node) => WritePayload(node.ToJsonString());

    public async Task<string[]> ReadArgsAsync() =>
        File.Exists(ArgsPath) ? await File.ReadAllLinesAsync(ArgsPath) : Array.Empty<string>();

    public async Task<List<long>> ReadRunsAsync()
    {
        if (!File.Exists(RunsPath)) return new List<long>();
        var lines = await File.ReadAllLinesAsync(RunsPath);
        var result = new List<long>();
        foreach (var line in lines)
            if (long.TryParse(line.Trim(), out var ms)) result.Add(ms);
        return result;
    }

    public async Task<string[]> ReadChildrenAsync() =>
        File.Exists(ChildrenPath) ? await File.ReadAllLinesAsync(ChildrenPath) : Array.Empty<string>();

    public async Task<string[]> ReadOverlapsAsync() =>
        File.Exists(OverlapsPath) ? await File.ReadAllLinesAsync(OverlapsPath) : Array.Empty<string>();

    public PlanProjectionOptions Options(
        bool enabled = true,
        string? repository = null,
        string? enginePath = null,
        int timeoutSeconds = 10,
        bool fetch = true,
        bool fetchBranches = true,
        int quietSeconds = 0,
        int minRefreshSeconds = 0,
        int maxEnvelopeBytes = 65536,
        int maxCacheBytes = 4194304) => new()
    {
        Enabled = enabled,
        Repository = repository ?? "nastv",
        EnginePath = enginePath ?? "scripts/nastv-plan-state.sh",
        TimeoutSeconds = timeoutSeconds,
        Fetch = fetch,
        FetchBranches = fetchBranches,
        QuietSeconds = quietSeconds,
        MinRefreshIntervalSeconds = minRefreshSeconds,
        WatchDebounceMilliseconds = 50,
        MaxEnvelopeBytes = maxEnvelopeBytes,
        MaxCacheBytes = maxCacheBytes
    };

    public PlanProjectionService Service(PlanProjectionOptions? options = null) =>
        new(options ?? Options(), Repos, Store, AgentHQApp.Log);

    public void Dispose()
    {
        var scratch = ProjectionTestPaths.ScratchRoot;
        var full = Path.GetFullPath(Root);
        // Never delete outside the dedicated projection-test scratch directory.
        if (!full.StartsWith(scratch + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException($"refusing to clean unexpected test root {full}");
        if (Directory.Exists(full)) Directory.Delete(full, recursive: true);
    }
}

internal static class ProjectionTestJson
{
    public const string MainSha = "0123456789abcdef0123456789abcdef01234567";
    public const string At = "2027-01-01T00:00:00Z";

    public static JsonObject Wait(
        string kind = "blocked",
        string state = "open",
        string linkType = "decision",
        string link = "decision-1",
        string reason = "waiting on a decision",
        string owner = "(unowned)",
        string deadline = "",
        string recheck = "",
        bool overdue = false,
        bool resolved = false,
        bool repairAllowed = false,
        string detail = "compact detail",
        string resolver = "next") => new()
    {
        ["kind"] = kind,
        ["state"] = state,
        ["link_type"] = linkType,
        ["link"] = link,
        ["reason"] = reason,
        ["owner"] = owner,
        ["deadline"] = deadline,
        ["recheck"] = recheck,
        ["overdue"] = overdue,
        ["resolved"] = resolved,
        ["repair_allowed"] = repairAllowed,
        ["detail"] = detail,
        ["resolver"] = resolver
    };

    public static JsonObject DeployFact(
        string kind = "deploy-run",
        string state = "green",
        string head = MainSha,
        string run = "run-123",
        string @base = "",
        string source = "deploy-workflow",
        string at = At,
        string classification = "deployable",
        string verdict = "green") => new()
    {
        ["kind"] = kind,
        ["state"] = state,
        ["head"] = head,
        ["run"] = run,
        ["base"] = @base,
        ["source"] = source,
        ["at"] = at,
        ["classification"] = classification,
        ["verdict"] = verdict
    };

    public static JsonObject Run(
        IEnumerable<PlanSpec> specs,
        string freshness = "fresh",
        string fetchState = "ok",
        string fetchMain = "ok",
        string fetchBranches = "not-attempted",
        string fetchError = "",
        string deployFactsState = "absent",
        int deployFactsCount = 0,
        string deployFactsError = "",
        string at = At,
        string main = MainSha,
        string? engineHead = null)
    {
        var plans = new JsonArray();
        foreach (var spec in specs)
            plans.Add(BuildPlan(spec, at, main, freshness));
        return new JsonObject
        {
            ["ref"] = "origin/main",
            ["main"] = main,
            ["total_files"] = plans.Count,
            ["counts"] = new JsonObject(),
            ["plans"] = plans,
            ["ambiguous"] = new JsonArray(),
            ["out_of_scope"] = new JsonArray(),
            ["non_plans"] = new JsonArray(),
            ["identity_errors"] = new JsonArray(),
            ["projection"] = new JsonObject
            {
                ["version"] = 1,
                ["at"] = at,
                ["main"] = main,
                ["ref"] = "origin/main",
                ["engine_head"] = engineHead ?? main,
                ["fetch"] = new JsonObject
                {
                    ["state"] = fetchState,
                    ["main"] = fetchMain,
                    ["branches"] = fetchBranches,
                    ["error"] = fetchError
                },
                ["deploy_facts"] = new JsonObject
                {
                    ["state"] = deployFactsState,
                    ["count"] = deployFactsCount,
                    ["error"] = deployFactsError
                },
                ["freshness"] = freshness
            }
        };
    }

    private static JsonObject BuildPlan(PlanSpec spec, string at, string main, string runFreshness)
    {
        var stage = spec.Stage;
        var terminal = spec.Done || stage is "archived" or "archived-incomplete" or "abandoned"
            or "verified" or "landed" or "deployed";
        var waits = new JsonArray();
        foreach (var wait in spec.Waits ?? Array.Empty<JsonObject>())
            waits.Add(wait.DeepClone());
        var waiting = spec.Waits is { Length: > 0 } ? spec.Waits[0].DeepClone() : null;
        var projection = new JsonObject
        {
            ["stage"] = stage,
            ["display"] = spec.Display,
            ["fixing"] = false,
            ["waiting"] = waiting,
            ["waits"] = waits,
            ["stale_waits"] = new JsonArray(),
            ["overlays"] = new JsonObject
            {
                ["implementing"] = false,
                ["verifying"] = false,
                ["repair"] = false,
                ["fixing"] = false,
                ["wait"] = waiting?.DeepClone(),
                ["markers"] = new JsonObject
                {
                    ["implementation-started"] = null,
                    ["verification-started"] = null
                }
            },
            ["terminal"] = terminal,
            ["done"] = spec.Done,
            ["abandoned"] = stage == "abandoned",
            ["legacy_terminal"] = spec.LegacyTerminal,
            ["deploy_fact"] = spec.DeployFact?.DeepClone(),
            ["archived"] = stage is "archived" or "archived-incomplete",
            ["plan_id"] = spec.PlanId,
            ["plan_file"] = spec.PlanFile,
            ["plan_id_source"] = spec.PlanIdSource,
            ["ledger_errors"] = new JsonArray(),
            ["missing_metadata"] = new JsonArray(),
            ["freshness"] = spec.Freshness ?? runFreshness,
            ["at"] = at,
            ["main"] = main,
            ["error"] = spec.Error
        };
        return new JsonObject
        {
            ["plan"] = spec.PlanId,
            ["path"] = spec.PlanFile,
            ["state"] = stage,
            ["projection"] = projection
        };
    }
}

internal sealed record PlanSpec(
    string PlanId,
    string PlanFile,
    string Stage = "implemented",
    string? Freshness = null,
    string? Display = null,
    bool Done = false,
    bool LegacyTerminal = false,
    string Error = "",
    JsonObject[]? Waits = null,
    JsonObject? DeployFact = null,
    string PlanIdSource = "stem");
