using System.Diagnostics;
using System.Text;
using AgentHQ.Core.Events;
using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure.Events;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;

namespace AgentHQ.Infrastructure.Services;

public sealed record ReconcileApplyResult(
    int Applied,
    int Failed,
    IReadOnlyList<string> Warnings,
    IReadOnlySet<string> FailedRowIds);

/// <summary>
/// The `reconcile-plans` engine (plan-ledger-reconcile): reads each registered repository's
/// `origin/main` plan tree and `docs/outstanding-work` queue through bounded git subprocesses,
/// lets <see cref="PlanReconcilePlanner"/> decide the ledger corrections, and applies them
/// through <see cref="PlanService"/> — never a raw status or re-point write. Read-only when
/// only <see cref="BuildReportAsync"/> runs.
/// </summary>
public sealed class PlanReconcileService
{
    private readonly IPlanStore _plans;
    private readonly IRepositoryStore _repositories;
    private readonly IEventStore _events;
    private readonly PlanService _planService;
    private readonly Serilog.ILogger _log;

    public PlanReconcileService(IPlanStore plans, IRepositoryStore repositories, IEventStore events,
        PlanService planService, Serilog.ILogger? logger = null)
    {
        _plans = plans;
        _repositories = repositories;
        _events = events;
        _planService = planService;
        _log = (logger ?? Serilog.Log.ForContext<PlanReconcileService>()).ForContext("Subsystem", "plans");
    }

    /// <summary>Read-only report: repositories, rows, git reads, planner. Writes nothing.</summary>
    public async Task<ReconcilePlan> BuildReportAsync(string? repoRef = null)
    {
        var allRepos = await _repositories.ListAsync();
        var allRows = await _plans.ListAsync();
        var selected = allRepos.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(repoRef))
        {
            var match = await _repositories.GetAsync(repoRef);
            if (match is null)
                throw new InvalidOperationException(
                    $"unknown repository '{repoRef}' — pass a registered repository id or root path");
            selected = new[] { match };
        }

        var repoList = selected.OrderBy(r => r.Id, StringComparer.Ordinal).ToList();
        var knownIds = new HashSet<string>(allRepos.Select(r => r.Id), StringComparer.Ordinal);
        var rowsByRepo = allRows
            .GroupBy(r => r.RepositoryId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var repoWarnings = new List<string>();
        var inputs = new List<ReconcileRepoInput>();

        foreach (var repo in repoList)
        {
            var rows = rowsByRepo.TryGetValue(repo.Id, out var list) ? list : new List<PlanRow>();
            inputs.Add(await BuildRepoInputAsync(repo, rows, repoWarnings));
        }

        // Rows whose repository is not registered at all are reported skipped and untouched.
        if (string.IsNullOrWhiteSpace(repoRef))
        {
            foreach (var kv in rowsByRepo
                         .Where(kv => !knownIds.Contains(kv.Key))
                         .OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                _log.Warning("reconcile skipped unknown repository {Repo}: rows left untouched", kv.Key);
                inputs.Add(new ReconcileRepoInput(
                    RepositoryId: kv.Key, RootExists: false, OriginMainSha: null, PlansDir: "docs/plans",
                    PlanTreePaths: Array.Empty<string>(), OutstandingItems: Array.Empty<OutstandingItem>(),
                    SkipReason: "unknown repository", Rows: MapRows(kv.Value, null),
                    LocalPlanPaths: Array.Empty<string>()));
            }
        }

        var plan = PlanReconcilePlanner.Plan(inputs);
        if (repoWarnings.Count > 0)
            plan = plan with { Warnings = repoWarnings.Concat(plan.Warnings).ToList() };
        return plan;
    }

    private async Task<ReconcileRepoInput> BuildRepoInputAsync(RepositoryRow repo, List<PlanRow> rows,
        List<string> warnings)
    {
        var plansDir = ReconcilePaths.NormalizePlansDir(repo.PlansDir);
        var rowInputs = MapRows(rows, repo.RootPath);
        if (string.IsNullOrWhiteSpace(repo.RootPath) || !Directory.Exists(repo.RootPath))
        {
            _log.Warning("reconcile skipped repository {Repo}: root missing at {Root}; rows left untouched",
                repo.Id, repo.RootPath);
            return new ReconcileRepoInput(repo.Id, false, null, plansDir,
                Array.Empty<string>(), Array.Empty<OutstandingItem>(), "root missing", rowInputs);
        }
        var root = repo.RootPath;

        var rev = await GitAsync(root, ["rev-parse", "--verify", "origin/main"], 10_000, 64 * 1024);
        if (!rev.Ok)
        {
            var reason = !rev.SpawnError && !rev.Stderr.Contains("not a git repository", StringComparison.OrdinalIgnoreCase)
                ? "no origin/main"
                : $"git error: {FirstLine(rev.SpawnError ? rev.Error : rev.Stderr)}";
            _log.Warning("reconcile skipped repository {Repo}: {Reason}; rows left untouched", repo.Id, reason);
            return new ReconcileRepoInput(repo.Id, true, null, plansDir,
                Array.Empty<string>(), Array.Empty<OutstandingItem>(), reason, rowInputs,
                Array.Empty<string>());
        }
        var sha = rev.Stdout.Trim();

        var tree = await GitAsync(root,
            ["ls-tree", "-r", "--name-only", "origin/main", "--", plansDir], 10_000, 8 * 1024 * 1024);
        if (!tree.Ok)
        {
            var reason = $"git error: {FirstLine(tree.SpawnError ? tree.Error : tree.Stderr)}";
            _log.Warning("reconcile skipped repository {Repo}: {Reason}; rows left untouched", repo.Id, reason);
            return new ReconcileRepoInput(repo.Id, true, sha, plansDir,
                Array.Empty<string>(), Array.Empty<OutstandingItem>(), reason, rowInputs,
                Array.Empty<string>());
        }
        var treePaths = tree.Stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(ReconcilePaths.Normalize)
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        var localPaths = new List<string>();
        var absPlans = Path.Combine(root, plansDir);
        if (Directory.Exists(absPlans))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(absPlans, "*", SearchOption.AllDirectories))
                    localPaths.Add(ReconcilePaths.Normalize(Path.GetRelativePath(root, file)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var reason = $"git error: cannot read working tree: {ex.Message}";
                _log.Warning("reconcile skipped repository {Repo}: {Reason}; rows left untouched", repo.Id, reason);
                return new ReconcileRepoInput(repo.Id, true, sha, plansDir,
                    Array.Empty<string>(), Array.Empty<OutstandingItem>(), reason, rowInputs,
                    Array.Empty<string>());
            }
        }

        var outstandingTree = await GitAsync(root,
            ["ls-tree", "-r", "--name-only", "origin/main", "--", "docs/outstanding-work"],
            10_000, 4 * 1024 * 1024);
        if (!outstandingTree.Ok)
        {
            // Never compute priorities from an unreadable queue: an unmatched row would lose
            // its priority. Skip the whole repository, rows untouched.
            var reason = $"git error: {FirstLine(outstandingTree.SpawnError ? outstandingTree.Error : outstandingTree.Stderr)}";
            _log.Warning("reconcile skipped repository {Repo}: {Reason}; rows left untouched", repo.Id, reason);
            return new ReconcileRepoInput(repo.Id, true, sha, plansDir,
                Array.Empty<string>(), Array.Empty<OutstandingItem>(), reason, rowInputs,
                Array.Empty<string>());
        }

        var items = new List<OutstandingItem>();
        var queueWarnings = new List<string>();
        var outstandingPaths = outstandingTree.Stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(ReconcilePaths.Normalize)
            .Where(p => p.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
        foreach (var path in outstandingPaths)
        {
            var basename = ReconcilePaths.Basename(path);
            if (basename.Equals("README.md", StringComparison.OrdinalIgnoreCase)
                || basename.Equals("RUNS.md", StringComparison.OrdinalIgnoreCase)
                || basename.Equals("LIST.md", StringComparison.OrdinalIgnoreCase))
                continue;
            var show = await GitAsync(root, ["show", $"origin/main:{path}"], 10_000, 1024 * 1024);
            if (!show.Ok)
            {
                var reason = $"git error: {FirstLine(show.SpawnError ? show.Error : show.Stderr)}";
                _log.Warning("reconcile skipped repository {Repo}: {Reason}; rows left untouched", repo.Id, reason);
                return new ReconcileRepoInput(repo.Id, true, sha, plansDir,
                    Array.Empty<string>(), Array.Empty<OutstandingItem>(), reason, rowInputs,
                    Array.Empty<string>());
            }
            var rel = path.StartsWith("docs/outstanding-work/", StringComparison.Ordinal)
                ? path["docs/outstanding-work/".Length..]
                : path;
            var sourcePath = rel.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? rel[..^3] : rel;
            if (OutstandingWorkParser.TryParse(sourcePath, show.Stdout, out var item, out var warning))
            {
                if (item is not null) items.Add(item);
            }
            else if (warning is not null)
            {
                queueWarnings.Add($"repository {repo.Id}: {warning}");
            }
        }
        warnings.AddRange(queueWarnings);

        return new ReconcileRepoInput(repo.Id, true, sha, plansDir,
            treePaths, items, null, rowInputs, localPaths);
    }

    private static List<ReconcileRowInput> MapRows(IEnumerable<PlanRow> rows, string? rootPath)
    {
        var list = new List<ReconcileRowInput>();
        var root = string.IsNullOrWhiteSpace(rootPath) ? null : Path.GetFullPath(rootPath);
        foreach (var r in rows)
        {
            string rel;
            if (root is not null)
            {
                var full = Path.IsPathRooted(r.FilePath)
                    ? Path.GetFullPath(r.FilePath)
                    : Path.GetFullPath(Path.Combine(root, r.FilePath));
                rel = ReconcilePaths.Normalize(Path.GetRelativePath(root, full));
            }
            else
            {
                rel = ReconcilePaths.Normalize(r.FilePath);
            }
            list.Add(new ReconcileRowInput(r.Id, r.Slug, r.Name, r.Status, r.Priority, rel,
                r.ContentHash, r.CreatedAt, ReconcilePaths.Stem(rel)));
        }
        return list;
    }

    /// <summary>Executes the planner's ordered actions. Each action is independent: a failure
    /// warns, marks the row failed (skipping its later actions, notably priority), and apply
    /// continues with the remaining rows.</summary>
    public async Task<ReconcileApplyResult> ApplyAsync(ReconcilePlan plan)
    {
        var applied = 0;
        var failed = 0;
        var failedRows = new HashSet<string>(StringComparer.Ordinal);
        var warnings = new List<string>();

        foreach (var action in plan.Actions)
        {
            if (failedRows.Contains(action.RowId)) continue;
            var row = await _plans.GetAsync(action.RowId);
            if (row is null)
            {
                failed++;
                failedRows.Add(action.RowId);
                var warning = $"action {action.Kind} on {action.RowId} in {action.RepositoryId} failed: plan row not found";
                warnings.Add(warning);
                _log.Warning("{Warning}", warning);
                continue;
            }
            try
            {
                switch (action.Kind)
                {
                    case ReconcileActionKind.Abandon:
                    {
                        var outcome = await _planService.ApplyCommandAsync(row,
                            new PlanCommand("abandon", row.Slug, action.Reason),
                            new TransitionActor("reconcile", null), bulk: true);
                        if (!outcome.Ok)
                            throw new InvalidOperationException(outcome.Error ?? "abandon refused");
                        // R3: an abandon sweep marks the superseded plan with its successor.
                        // A duplicate row's successor is the canonical row the planner chose;
                        // stale-no-file abandons carry no successor and stay unlinked.
                        if (!string.IsNullOrWhiteSpace(action.SuccessorRowId))
                        {
                            row = await _plans.GetAsync(row.Id) ?? row;
                            var successor = await _plans.GetAsync(action.SuccessorRowId)
                                ?? throw new InvalidOperationException(
                                    $"abandoned duplicate but successor plan {action.SuccessorRowId} was not found");
                            var link = await _planService.SetMetadataAsync(row,
                                new PlanMetadataPatch
                                {
                                    HasSupersededBy = true,
                                    SupersededBy = new[] { successor.Id }
                                },
                                "reconcile", null, harness: null, note: action.Reason);
                            if (!link.Ok)
                                throw new InvalidOperationException(link.Error ?? "supersession link refused");
                            _log.Information("reconcile marked {Slug} ({RowId}) superseded by {SuccessorSlug} ({SuccessorId})",
                                row.Slug, row.Id, successor.Slug, successor.Id);
                        }
                        applied++;
                        _log.Information("reconcile abandoned {Slug} ({RowId}) in {Repo}: {Reason}",
                            row.Slug, row.Id, action.RepositoryId, action.Reason);
                        break;
                    }
                    case ReconcileActionKind.MarkDone:
                    case ReconcileActionKind.Repoint:
                    {
                        var outcome = await _planService.ReconcileApplyAsync(row,
                            markDone: action.Kind == ReconcileActionKind.MarkDone,
                            newFilePath: action.NewFilePath, note: action.Reason);
                        if (!outcome.Ok)
                            throw new InvalidOperationException(outcome.Error ?? "reconcile apply refused");
                        applied++;
                        _log.Information("reconcile {Kind} {Slug} ({RowId}) in {Repo}{Target}: {Reason}",
                            action.Kind, row.Slug, row.Id, action.RepositoryId,
                            action.NewFilePath is null ? "" : $" → {action.NewFilePath}", action.Reason);
                        break;
                    }
                    case ReconcileActionKind.SetPriority:
                    {
                        await _plans.UpdateMetaAsync(row.Id, priority: action.Priority);
                        try
                        {
                            await _events.AppendAsync(EventTypes.PlanReconciled, new
                            {
                                planId = row.Id, slug = row.Slug, repositoryId = row.RepositoryId,
                                priority = action.Priority, previousPriority = row.Priority,
                                matchedOutstanding = action.MatchedOutstanding, reason = action.Reason,
                                actor = "reconcile", actorType = "reconcile", actorHarness = "local"
                            });
                        }
                        catch (Exception ex)
                        {
                            // The two writes are not one transaction: the priority changed, the
                            // event did not. The second run sees the priority already set so the
                            // event is not retried — the failed action is visible via exit 1 and
                            // the warning; an operator restores priority/event by hand if needed.
                            throw new InvalidOperationException(
                                $"priority updated for '{row.Slug}' but plan.reconciled event failed: {ex.Message}", ex);
                        }
                        applied++;
                        _log.Information("reconcile priority {Slug} ({RowId}) {Previous} → {Priority}: {Reason}",
                            row.Slug, row.Id, row.Priority, action.Priority, action.Reason);
                        break;
                    }
                    default:
                        throw new InvalidOperationException($"unknown action kind {action.Kind}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                failedRows.Add(action.RowId);
                var warning = $"action {action.Kind} on plan '{row.Slug}' ({row.Id}) in {action.RepositoryId} failed: {ex.Message}";
                warnings.Add(warning);
                _log.Warning(ex, "reconcile action failed for {Slug} ({RowId}) in {Repo}; later actions for this row are skipped and apply continues: {Error}",
                    row.Slug, row.Id, action.RepositoryId, ex.Message);
            }
        }

        return new ReconcileApplyResult(applied, failed, warnings, failedRows);
    }

    private sealed record GitResult(bool Ok, string Stdout, string Stderr, string Error, bool SpawnError);

    private static string FirstLine(string text)
    {
        var trimmed = (text ?? "").Trim();
        var nl = trimmed.IndexOf('\n');
        return (nl < 0 ? trimmed : trimmed[..nl]).Trim();
    }

    private static async Task<GitResult> GitAsync(string root, string[] args, int timeoutMs, int maxBytes)
    {
        try
        {
            var psi = new ProcessStartInfo("git")
            {
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var process = Process.Start(psi);
            if (process is null)
                return new GitResult(false, "", "", "git process did not start", true);
            var outTask = ReadBoundedAsync(process.StandardOutput, maxBytes);
            var errTask = ReadBoundedAsync(process.StandardError, maxBytes);
            using var cts = new CancellationTokenSource(timeoutMs);
            try
            {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { /* already exited */ }
                catch (System.ComponentModel.Win32Exception) { /* already gone */ }
                return new GitResult(false, "", "",
                    $"git {string.Join(' ', args)} timed out after {timeoutMs} ms", true);
            }
            var stdout = await outTask;
            var stderr = await errTask;
            return new GitResult(process.ExitCode == 0, stdout, stderr,
                process.ExitCode == 0 ? "" : stderr, false);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException
                                       or UnauthorizedAccessException or InvalidOperationException)
        {
            return new GitResult(false, "", "", ex.Message, true);
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars)
    {
        var sb = new StringBuilder();
        var buffer = new char[8192];
        while (sb.Length < maxChars)
        {
            var want = Math.Min(buffer.Length, maxChars - sb.Length);
            var read = await reader.ReadAsync(buffer.AsMemory(0, want));
            if (read == 0) break;
            sb.Append(buffer, 0, read);
        }
        return sb.ToString();
    }
}
