using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;
using Serilog;

namespace AgentHQ.Infrastructure.Services;

/// <summary>
/// Phase 2b spoke projection runner (contract §E). Runs the configured engine one child at a
/// time, validates the v1 output, writes the SQLite cache-of-record atomically, and serves the
/// effective (startup/failure-downgraded) envelopes to the snapshot builder.
///
/// No run-skip cache exists in v1: each due refresh invokes the engine. The cache is last-good
/// storage, snapshot source, and failure fallback, never a fingerprint shortcut.
/// </summary>
public sealed class PlanProjectionService : IDisposable
{
    // Bounded capture: a runaway engine cannot grow the spoke process without limit. A
    // truncated stdout is a failed run (it cannot be valid JSON); truncated stderr is only
    // a warning — stderr is warning/error detail, never the contract payload.
    private const int MaxStdoutChars = 8 * 1024 * 1024;
    private const int MaxStderrChars = 512 * 1024;
    private const int MaxErrorChars = 500;
    private const int MaxRunStartHistory = 64;

    private static readonly TimeSpan UnresolvedRetry = TimeSpan.FromSeconds(5);

    private static readonly HashSet<string> StageValues = new(StringComparer.Ordinal)
    {
        "none", "started", "reviewed", "implemented", "verified", "landed", "deployed",
        "archived", "archived-incomplete", "abandoned", "ledger-invalid", "error"
    };

    private static readonly HashSet<string> DisplayValues = new(StringComparer.Ordinal)
    {
        "fixing", "blocked", "deferred", "verifying (repair)", "verifying", "implementing"
    };

    private static readonly HashSet<string> FreshnessValues = new(StringComparer.Ordinal)
    {
        "fresh", "stale", "unknown"
    };

    private static readonly HashSet<string> WaitKinds = new(StringComparer.Ordinal) { "blocked", "deferred" };

    private static readonly HashSet<string> WaitStates = new(StringComparer.Ordinal)
    {
        "waiting", "open", "closed", "terminal", "overdue", "missing", "repair", "hold",
        "proceed", "deferred"
    };

    private static readonly HashSet<string> WaitLinkTypes = new(StringComparer.Ordinal)
    {
        "decision", "outstanding", "dependsOn", "external", ""
    };

    private static readonly HashSet<string> FetchStates = new(StringComparer.Ordinal)
    {
        "ok", "no-fetch", "failed", "no-remote", "partial"
    };

    private static readonly HashSet<string> FetchMainStates = new(StringComparer.Ordinal)
    {
        "ok", "failed", "not-attempted"
    };

    private static readonly HashSet<string> FetchBranchStates = new(StringComparer.Ordinal)
    {
        "ok", "failed", "partial", "not-attempted"
    };

    private static readonly HashSet<string> DeployFactsStates = new(StringComparer.Ordinal)
    {
        "ok", "absent", "invalid"
    };

    private static readonly HashSet<string> DeployFactKinds = new(StringComparer.Ordinal)
    {
        "deploy-run", "deploy-no-run"
    };

    private static readonly HashSet<string> DeployFactStates = new(StringComparer.Ordinal)
    {
        "green", "undeployable-by-design", "partial", "red", "no-run"
    };

    private static readonly HashSet<string> DeploySources = new(StringComparer.Ordinal)
    {
        "deploy-workflow", "land"
    };

    private static readonly HashSet<string> DeployClassifications = new(StringComparer.Ordinal)
    {
        "deployable", "undeployable-by-design", "docs-only", ""
    };

    private static readonly HashSet<string> PlanIdSources = new(StringComparer.Ordinal)
    {
        "header", "stem", ""
    };

    private readonly PlanProjectionOptions _options;
    private readonly IRepositoryStore _repositories;
    private readonly IPlanProjectionStore _store;
    private readonly ILogger _log;
    private readonly IReadOnlyList<string> _optionErrors;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly List<DateTimeOffset> _runStarts = new();

    private RepositoryRow? _repo;
    private string _lastResolveFailure = "";
    private bool _firstRunPending = true;
    private bool _dirty;
    private DateTimeOffset _dirtyAt;
    private string _dirtyReason = "";
    private DateTimeOffset _lastRunStart;
    private bool _startupPending = true;
    private bool _lastRunOk;
    private string _lastRunError = "";
    private bool _wakePending;
    private bool _disposed;
    private CancellationTokenSource? _stop;
    private Task? _loop;

    public PlanProjectionService(PlanProjectionOptions options, IRepositoryStore repositories,
        IPlanProjectionStore store, ILogger? logger = null)
    {
        _options = options;
        _repositories = repositories;
        _store = store;
        _log = (logger ?? Serilog.Log.ForContext<PlanProjectionService>())
            .ForContext("Subsystem", "projection");
        _optionErrors = options.ValidationErrors();
    }

    public PlanProjectionOptions Options => _options;

    /// <summary>Explicit snapshot-change signal (§D.2/§E.2). Program wires this to
    /// <c>SpokeForwarder.MarkProjectionSnapshotDirty()</c>; no synthetic event is appended.
    /// Invoked after every completed or failed engine run.</summary>
    public Func<Task>? ProjectionChanged { get; set; }

    public bool IsEnabled => _options.Enabled;

    /// <summary>Enabled and configured well enough to resolve/run. Capability and cache reads
    /// stay withheld otherwise.</summary>
    public bool IsUsable => _options.Enabled && _optionErrors.Count == 0;

    public bool LastRunOk
    {
        get { lock (_gate) return _lastRunOk; }
    }

    public string LastRunError
    {
        get { lock (_gate) return _lastRunError; }
    }

    /// <summary>Service-side start timestamps of the most recent runs (oldest→newest, bounded
    /// to the last 64). Recorded in <see cref="ExecuteRunAsync"/> before the engine child is
    /// spawned; a diagnostic/test seam for scheduling checks, not wire data. The durable run
    /// evidence remains the cache's run metadata.</summary>
    public IReadOnlyList<DateTimeOffset> RunStartTimes
    {
        get { lock (_gate) return _runStarts.ToArray(); }
    }

    /// <summary>Start the background loop. The first run (once the repo resolves) is immediate;
    /// later runs are coalesced and rate-limited. Does not block startup.</summary>
    public void Start(CancellationToken stopping)
    {
        if (!_options.Enabled)
        {
            _log.Information("plan projection: disabled (AGENTHQ_PLAN_PROJECTION_ENABLED is not true)");
            return;
        }
        if (_optionErrors.Count > 0)
        {
            _log.Error("plan projection: not started — invalid options: {Errors}",
                string.Join("; ", _optionErrors));
            return;
        }
        lock (_gate)
        {
            if (_disposed || _stop is not null) return;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            _loop = Task.Run(() => LoopAsync(_stop.Token));
        }
        _log.Information(
            "plan projection: starting — repository={Repository} engine={EnginePath} timeoutSeconds={Timeout} " +
            "fetch={Fetch} fetchBranches={FetchBranches} quietSeconds={Quiet} minRefreshSeconds={MinRefresh}",
            _options.Repository, _options.EnginePath, _options.TimeoutSeconds, _options.Fetch,
            _options.FetchBranches, _options.QuietSeconds, _options.MinRefreshIntervalSeconds);
    }

    /// <summary>Signal that projection inputs may have changed. Coalescing: any number of
    /// signals inside the quiet/min-refresh window produce at most one follow-up run. Watchers,
    /// registration, reconnect and optional test hooks call this; it never appends an event.</summary>
    public void MarkDirty(string repositoryId, string reason)
    {
        if (!IsUsable)
        {
            _log.Debug("plan projection: dirty ignored ({Reason}) — projection is not usable", reason);
            return;
        }
        var accepted = false;
        lock (_gate)
        {
            if (_disposed) return;
            // A resolved scope is authoritative: signals for another repository are out of
            // scope for Phase 2. Before resolution we cannot compare a name to an id, so any
            // signal is accepted and the next resolution decides.
            if (_repo is not null && !string.IsNullOrEmpty(repositoryId)
                && !string.Equals(_repo.Id, repositoryId, StringComparison.OrdinalIgnoreCase))
            {
                _log.Debug("plan projection: dirty ignored for out-of-scope repository {Repo} ({Reason})",
                    repositoryId, reason);
                return;
            }
            _dirty = true;
            _dirtyAt = DateTimeOffset.UtcNow;
            _dirtyReason = reason;
            accepted = true;
        }
        if (accepted)
        {
            _log.Debug("plan projection: dirty marked — repository={Repo} reason={Reason}",
                string.IsNullOrEmpty(repositoryId) ? "(scope)" : repositoryId, reason);
            Wake();
        }
    }

    /// <summary>Dirty the configured scope without knowing its resolved id (reconnect hook).</summary>
    public void MarkDirtyForScope(string reason)
    {
        string id;
        lock (_gate) id = _repo?.Id ?? _options.Repository;
        MarkDirty(id, reason);
    }

    /// <summary>Resolve the configured repository unambiguously (§C.3). Missing, ambiguous, or
    /// a non-<c>docs/plans</c> plan directory yields null and a visible, de-duplicated log line;
    /// the service never guesses a path.</summary>
    public async Task<RepositoryRow?> ResolveRepositoryAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!_options.Enabled) return null;
        if (_optionErrors.Count > 0)
        {
            LogResolveFailure("invalid options: " + string.Join("; ", _optionErrors));
            return null;
        }
        RepositoryRow? resolved;
        lock (_gate) resolved = _repo;
        if (resolved is not null) return resolved;

        var reference = _options.Repository.Trim();
        if (reference.Length == 0)
        {
            LogResolveFailure("Repository is empty");
            return null;
        }
        var all = await _repositories.ListAsync();
        var matches = all.Where(r =>
                string.Equals(r.Id, reference, StringComparison.OrdinalIgnoreCase)
                || string.Equals(RepoName(r), reference, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matches.Count != 1)
        {
            LogResolveFailure(matches.Count == 0
                ? $"repository '{reference}' is not registered"
                : $"repository '{reference}' is ambiguous ({string.Join(", ", matches.Select(m => m.Id))})");
            return null;
        }
        var repo = matches[0];
        if (string.IsNullOrWhiteSpace(repo.RootPath) || !Path.IsPathRooted(repo.RootPath))
        {
            LogResolveFailure($"repository '{reference}' has no usable absolute root path");
            return null;
        }
        var plansDir = (repo.PlansDir ?? "").Replace('\\', '/').Trim('/');
        if (!string.Equals(plansDir, "docs/plans", StringComparison.Ordinal))
        {
            LogResolveFailure(
                $"repository '{reference}' plans dir is '{repo.PlansDir}', but Phase 2 requires docs/plans");
            return null;
        }
        lock (_gate)
        {
            _repo = repo;
            _lastResolveFailure = "";
        }
        _log.Information("plan projection: resolved repository {RepoId} root={Root} engine={Engine}",
            repo.Id, repo.RootPath, _options.EnginePath);
        return repo;
    }

    /// <summary>Whether this repository could be the configured Phase 2 scope (id or root
    /// basename match, case-insensitive). Used by PlanService to attach the .state watcher for
    /// the configured repo only; final resolution still happens against the registered rows.</summary>
    public bool MatchesConfiguredRepository(RepositoryRow repo)
    {
        if (!IsUsable) return false;
        var reference = _options.Repository.Trim();
        if (reference.Length == 0) return false;
        return string.Equals(repo.Id, reference, StringComparison.OrdinalIgnoreCase)
               || string.Equals(RepoName(repo), reference, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The repository name for the spoke's <c>plan-projection</c> capability, or null
    /// when projection is disabled/unresolved (§C.3/§E.1).</summary>
    public async Task<string?> GetCapabilityRepositoryNameAsync(CancellationToken ct = default)
    {
        var repo = await ResolveRepositoryAsync(ct);
        return repo is null ? null : RepoName(repo);
    }

    /// <summary>Effective envelopes for the snapshot builder (§D.2/§E.4). Loads only the
    /// configured repository's cache and applies the startup/failure downgrade to a copy; the
    /// stored rows are never modified. Malformed cached rows are skipped with a warning (the
    /// hub read path later treats a malformed envelope as unknown).</summary>
    public async Task<IReadOnlyList<PlanProjectionEffectiveRow>> GetEffectiveAsync(
        CancellationToken ct = default)
    {
        if (!IsUsable) return Array.Empty<PlanProjectionEffectiveRow>();
        var repo = await ResolveRepositoryAsync(ct);
        if (repo is null) return Array.Empty<PlanProjectionEffectiveRow>();

        IReadOnlyList<PlanProjectionCacheRow> rows;
        try
        {
            rows = await _store.LoadAsync(repo.Id, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Cache-read failure degrades the snapshot to "no derived data"; it must not
            // reject the whole snapshot or lose the board. The error is visible here and the
            // next run/snapshot retries.
            _log.Warning(ex,
                "plan projection: could not read cache for {RepoId} — serving no derived rows for this snapshot",
                repo.Id);
            return Array.Empty<PlanProjectionEffectiveRow>();
        }
        if (rows.Count == 0) return Array.Empty<PlanProjectionEffectiveRow>();

        bool startupPending, lastOk;
        string lastError;
        lock (_gate)
        {
            startupPending = _startupPending;
            lastOk = _lastRunOk;
            lastError = _lastRunError;
        }
        var effective = new List<PlanProjectionEffectiveRow>(rows.Count);
        foreach (var row in rows)
        {
            var json = ApplyEffectiveEnvelope(row.ProjectionJson, startupPending, lastOk, lastError, row.PlanId);
            if (json is null)
            {
                _log.Warning(
                    "plan projection: cached envelope for plan {PlanId} in {RepoId} is malformed or unsupported — skipped",
                    row.PlanId, repo.Id);
                continue;
            }
            effective.Add(new PlanProjectionEffectiveRow
            {
                RepositoryId = repo.Id,
                PlanId = row.PlanId,
                PlanFile = row.PlanFile,
                ProjectionJson = json
            });
        }
        return effective;
    }

    /// <summary>Run one refresh immediately (test/operations hook), bypassing quiet/min-interval
    /// but still single-flight with the background loop. Marks the startup state complete on
    /// completion/failure exactly like a scheduled run.</summary>
    public async Task<PlanProjectionRunResult> RefreshNowAsync(CancellationToken ct = default)
    {
        if (!IsUsable)
        {
            var error = _options.Enabled
                ? "invalid options: " + string.Join("; ", _optionErrors)
                : "projection is disabled";
            _log.Warning("plan projection: refresh refused — {Error}", error);
            return new PlanProjectionRunResult(false, error, -1, "", "", 0, false, 0);
        }
        var repo = await ResolveRepositoryAsync(ct);
        if (repo is null)
        {
            var error = _lastResolveFailure.Length > 0 ? _lastResolveFailure : "repository-unresolved";
            return new PlanProjectionRunResult(false, error, -1, "", "", 0, false, 0);
        }
        await _runGate.WaitAsync(ct);
        try
        {
            return await ExecuteRunAsync(repo, "manual", ct);
        }
        finally
        {
            _runGate.Release();
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                RepositoryRow? repo;
                lock (_gate) repo = _repo;
                if (repo is null)
                {
                    repo = await ResolveRepositoryAsync(ct);
                    if (repo is null)
                    {
                        // No periodic engine run: resolution is retried when a watcher or the
                        // forwarder signals (registration/reconnect), or after a bounded pause.
                        await WaitForSignalAsync(UnresolvedRetry, ct);
                        continue;
                    }
                }

                bool first;
                lock (_gate) first = _firstRunPending;
                if (first)
                {
                    lock (_gate)
                    {
                        _firstRunPending = false;
                        _dirty = false;
                        _dirtyAt = default;
                        _dirtyReason = "";
                    }
                    await RunSingleFlightAsync(repo, "startup", ct);
                    continue;
                }

                bool dirty;
                DateTimeOffset dirtyAt, lastStart;
                lock (_gate)
                {
                    dirty = _dirty;
                    dirtyAt = _dirtyAt;
                    lastStart = _lastRunStart;
                }
                if (!dirty)
                {
                    await WaitForSignalAsync(Timeout.InfiniteTimeSpan, ct);
                    continue;
                }
                var due = dirtyAt + TimeSpan.FromSeconds(_options.QuietSeconds);
                var minDue = lastStart + TimeSpan.FromSeconds(_options.MinRefreshIntervalSeconds);
                var runAt = due > minDue ? due : minDue;
                var wait = runAt - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero)
                {
                    await WaitForSignalAsync(wait, ct);
                    continue;
                }
                string reason;
                lock (_gate)
                {
                    // Clear before the run: a MarkDirty during the run must remain pending
                    // and coalesce into one follow-up.
                    reason = _dirtyReason;
                    _dirty = false;
                    _dirtyAt = default;
                    _dirtyReason = "";
                }
                await RunSingleFlightAsync(repo, string.IsNullOrEmpty(reason) ? "dirty" : reason, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Loop-level safety net: a resolution/DB failure must not kill the projection
                // loop. The failure is logged; the next signal/short retry tries again.
                _log.Error(ex, "plan projection: loop iteration failed — retrying in {Delay}", UnresolvedRetry);
                try { await WaitForSignalAsync(UnresolvedRetry, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            }
        }
    }

    private async Task RunSingleFlightAsync(RepositoryRow repo, string trigger, CancellationToken ct)
    {
        await _runGate.WaitAsync(ct);
        try
        {
            await ExecuteRunAsync(repo, trigger, ct);
        }
        finally
        {
            _runGate.Release();
        }
    }

    private async Task<PlanProjectionRunResult> ExecuteRunAsync(RepositoryRow repo, string trigger,
        CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var startedAt = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            _lastRunStart = startedAt;
            _runStarts.Add(startedAt);
            if (_runStarts.Count > MaxRunStartHistory) _runStarts.RemoveAt(0);
            _firstRunPending = false;
        }
        _log.Information(
            "plan projection: run start trigger={Trigger} repo={RepoId} fetch={Fetch} fetchBranches={FetchBranches} " +
            "timeoutSeconds={Timeout}",
            trigger, repo.Id, _options.Fetch, _options.FetchBranches, _options.TimeoutSeconds);

        PlanProjectionRunResult result;
        try
        {
            result = await RunAndApplyAsync(repo, stopwatch, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _log.Information("plan projection: run cancelled trigger={Trigger} repo={RepoId} durationMs={Ms}",
                trigger, repo.Id, stopwatch.ElapsedMilliseconds);
            throw;
        }
        catch (Exception ex)
        {
            var error = SanitizeError($"{ex.GetType().Name}: {ex.Message}");
            _log.Error(ex,
                "plan projection: run failed unexpectedly trigger={Trigger} repo={RepoId} — {Error}",
                trigger, repo.Id, error);
            result = await RecordFailureAsync(repo, error, -1, false, "", "", ct);
        }

        if (!result.Ok && result.DurationMilliseconds == 0)
            result = result with { DurationMilliseconds = stopwatch.ElapsedMilliseconds };
        await NotifyChangedAsync();
        _log.Information(
            "plan projection: run finish trigger={Trigger} repo={RepoId} ok={Ok} exit={ExitCode} " +
            "state={State} fetch={FetchState} engineHead={EngineHead} plans={PlanCount} durationMs={Ms} error={Error}",
            trigger, repo.Id, result.Ok, result.ExitCode, result.Ok ? "ok" : "failed",
            result.FetchState, result.EngineHead, result.PlanCount, result.DurationMilliseconds, result.Error);
        return result;
    }

    private async Task<PlanProjectionRunResult> RunAndApplyAsync(RepositoryRow repo, Stopwatch stopwatch,
        CancellationToken ct)
    {
        var enginePath = ResolveEnginePath(repo, out var engineError);
        if (enginePath is null)
            return await RecordFailureAsync(repo, engineError ?? "engine-not-found", -1, false, "", "", ct);

        var proc = await RunEngineProcessAsync(repo, enginePath, ct);
        if (proc.Cancelled)
        {
            // Caller cancellation is shutdown, not an engine failure: do not overwrite the
            // last-good cache or run metadata.
            ct.ThrowIfCancellationRequested();
            return await RecordFailureAsync(repo, "engine-cancelled", -1, false, "", "", CancellationToken.None);
        }
        if (proc.StartError is not null)
        {
            _log.Warning("plan projection: engine could not start for {RepoId}: {Error}",
                repo.Id, proc.StartError);
            return await RecordFailureAsync(repo, SanitizeError(proc.StartError), -1, false, "", "", ct);
        }
        if (proc.TimedOut)
        {
            var error = $"engine-timeout: exceeded {_options.TimeoutSeconds}s (process tree killed)";
            _log.Warning("plan projection: engine timed out for {RepoId} after {Seconds}s — last-good rows preserved",
                repo.Id, _options.TimeoutSeconds);
            return await RecordFailureAsync(repo, error, -1, true, "", "", ct);
        }
        if (proc.StdoutOverflow)
        {
            var error = $"engine-stdout-limit: exceeded {MaxStdoutChars} characters";
            _log.Warning("plan projection: engine stdout exceeded the capture bound for {RepoId} — {Error}",
                repo.Id, error);
            return await RecordFailureAsync(repo, error, proc.ExitCode, false, "", "", ct);
        }
        if (proc.StderrOverflow)
        {
            _log.Warning(
                "plan projection: engine stderr exceeded {Max} characters for {RepoId}; stderr is truncated but stdout validation continues",
                MaxStderrChars, repo.Id);
        }
        if (proc.ExitCode != 0)
        {
            var detail = Tail(proc.Stderr, 500);
            var error = detail.Length == 0
                ? $"engine-exit-{proc.ExitCode}"
                : $"engine-exit-{proc.ExitCode}: {SanitizeError(detail)}";
            _log.Warning("plan projection: engine exited {ExitCode} for {RepoId} — last-good rows preserved: {Error}",
                proc.ExitCode, repo.Id, error);
            return await RecordFailureAsync(repo, error, proc.ExitCode, false, "", "", ct);
        }
        if (string.IsNullOrWhiteSpace(proc.Stdout))
        {
            return await RecordFailureAsync(repo, "engine-output-empty", proc.ExitCode, false, "", "", ct);
        }

        if (!TryParseRun(proc.Stdout, repo.Id, out var validated, out var parseError))
        {
            _log.Warning("plan projection: engine output rejected for {RepoId} — {Error}",
                repo.Id, parseError);
            return await RecordFailureAsync(repo, parseError, proc.ExitCode, false, "", "", ct);
        }
        var parsed = validated!;

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var run = new PlanProjectionRunRow
        {
            RepositoryId = repo.Id,
            ContractVersion = 1,
            LastAttemptAt = parsed.At,
            LastSuccessAt = parsed.At,
            LastEngineHead = parsed.EngineHead,
            LastFetchState = parsed.FetchState,
            LastOk = 1,
            LastError = "",
            UpdatedAt = nowMs
        };
        try
        {
            await _store.ReplaceAsync(repo.Id, parsed.Rows, run, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error(ex,
                "plan projection: could not write cache for {RepoId} — last-good rows kept, run recorded failed",
                repo.Id);
            return await RecordFailureAsync(repo, SanitizeError($"cache-write-failed: {ex.Message}"),
                proc.ExitCode, false, parsed.EngineHead, parsed.FetchState, ct);
        }
        lock (_gate)
        {
            _startupPending = false;
            _lastRunOk = true;
            _lastRunError = "";
        }
        return new PlanProjectionRunResult(true, "", proc.ExitCode, parsed.FetchState, parsed.EngineHead,
            parsed.Rows.Count, false, stopwatch.ElapsedMilliseconds);
    }

    private async Task<PlanProjectionRunResult> RecordFailureAsync(RepositoryRow repo, string error,
        int exitCode, bool timedOut, string engineHead, string fetchState, CancellationToken ct)
    {
        error = SanitizeError(error);
        PlanProjectionRunRow? prior = null;
        try
        {
            prior = await _store.GetRunAsync(repo.Id, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Preserving last-success metadata is best-effort; the failure itself must still
            // be recorded and the last-good rows must still be served stale.
            _log.Warning(ex, "plan projection: could not read prior run metadata for {RepoId}", repo.Id);
        }
        var now = DateTimeOffset.UtcNow;
        var run = new PlanProjectionRunRow
        {
            RepositoryId = repo.Id,
            ContractVersion = 1,
            LastAttemptAt = FormatIso(now),
            LastSuccessAt = prior?.LastSuccessAt ?? "",
            LastEngineHead = prior?.LastEngineHead ?? "",
            LastFetchState = prior?.LastFetchState ?? "",
            LastOk = 0,
            LastError = error,
            UpdatedAt = now.ToUnixTimeMilliseconds()
        };
        try
        {
            await _store.SaveRunAsync(run, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A failed metadata write must not crash the projection loop; the in-memory state
            // still makes the last-good rows stale for this process and the next run retries.
            _log.Error(ex,
                "plan projection: could not record failed run metadata for {RepoId} — error={Error}",
                repo.Id, error);
        }
        lock (_gate)
        {
            _startupPending = false;
            _lastRunOk = false;
            _lastRunError = error;
        }
        return new PlanProjectionRunResult(false, error, exitCode, fetchState, engineHead, 0, timedOut, 0);
    }

    private async Task NotifyChangedAsync()
    {
        var callback = ProjectionChanged;
        if (callback is null) return;
        try
        {
            await callback();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The snapshot rebuild is the next scheduled step; a callback failure must not
            // turn a successful engine run into a failed one. The forwarder/snapshot retries
            // on its own loop.
            _log.Warning(ex, "plan projection: snapshot-change callback failed; the forwarder loop will retry its rebuild");
        }
    }

    // ---- engine process ----

    private string? ResolveEnginePath(RepositoryRow repo, out string? error)
    {
        error = null;
        var configured = _options.EnginePath;
        string full;
        try
        {
            full = Path.GetFullPath(Path.IsPathRooted(configured)
                ? configured
                : Path.Combine(repo.RootPath, configured));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = SanitizeError($"engine-path-invalid: {configured} ({ex.Message})");
            return null;
        }
        if (!File.Exists(full))
        {
            error = $"engine-not-found: {configured}";
            return null;
        }
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                var mode = File.GetUnixFileMode(full);
                var executeBits = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
                if ((mode & executeBits) == 0)
                {
                    error = $"engine-not-executable: {configured}";
                    return null;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = SanitizeError($"engine-unreadable: {configured} ({ex.Message})");
                return null;
            }
        }
        return full;
    }

    private async Task<EngineProcessOutcome> RunEngineProcessAsync(RepositoryRow repo, string enginePath,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = enginePath,
            WorkingDirectory = repo.RootPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        // No shell interpolation: values travel as argv entries only.
        psi.ArgumentList.Add("--repo");
        psi.ArgumentList.Add(repo.RootPath);
        if (_options.Fetch)
        {
            if (_options.FetchBranches) psi.ArgumentList.Add("--fetch-branches");
        }
        else
        {
            psi.ArgumentList.Add("--no-fetch");
        }
        psi.ArgumentList.Add("shadow");
        psi.ArgumentList.Add("--json");

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
                return new EngineProcessOutcome(-1, false, false, false, false, "", "", "engine start returned false");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return new EngineProcessOutcome(-1, false, false, false, false, "", "",
                SanitizeError($"engine start failed: {ex.GetType().Name}: {ex.Message}"));
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        using var killRegistration = timeoutCts.Token.Register(() => TryKillTree(process));

        var stdoutTask = ReadBoundedAsync(process.StandardOutput, MaxStdoutChars);
        var stderrTask = ReadBoundedAsync(process.StandardError, MaxStderrChars);
        var timedOut = false;
        var cancelled = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested)
            {
                cancelled = true;
            }
            else
            {
                timedOut = true;
            }
            TryKillTree(process);
        }

        var stdout = "";
        var stderr = "";
        var stdoutOverflow = false;
        var stderrOverflow = false;
        try
        {
            // The process tree is dead (or exited), so its pipes close; a bound guards against
            // an inherited descriptor held open by an unrelated child.
            var results = await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(10));
            (stdout, stdoutOverflow) = results[0];
            (stderr, stderrOverflow) = results[1];
        }
        catch (TimeoutException)
        {
            _log.Warning(
                "plan projection: engine output pipes did not close within 10s after exit/kill for {RepoId} — treating output as failed",
                repo.Id);
            return new EngineProcessOutcome(-1, timedOut, true, true, cancelled, stdout, stderr,
                "engine-output-pipes-timeout");
        }
        catch (IOException ex)
        {
            _log.Warning(ex, "plan projection: failed reading engine output for {RepoId}", repo.Id);
            return new EngineProcessOutcome(-1, timedOut, true, true, cancelled, stdout, stderr,
                SanitizeError($"engine-output-read-failed: {ex.Message}"));
        }
        catch (ObjectDisposedException ex)
        {
            _log.Warning(ex, "plan projection: engine output stream was disposed while reading for {RepoId}", repo.Id);
            return new EngineProcessOutcome(-1, timedOut, true, true, cancelled, stdout, stderr,
                SanitizeError($"engine-output-read-failed: {ex.Message}"));
        }

        var exitCode = -1;
        try
        {
            if (process.HasExited) exitCode = process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            // Process not started/never associated with a live handle; exit code unavailable.
            exitCode = -1;
        }
        return new EngineProcessOutcome(exitCode, timedOut, stdoutOverflow, stderrOverflow, cancelled,
            stdout, stderr, null);
    }

    private void TryKillTree(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            _log.Debug(ex, "plan projection: engine process was already gone when the timeout/cancel kill ran");
        }
    }

    private static async Task<(string Text, bool Overflow)> ReadBoundedAsync(StreamReader reader, int maxChars)
    {
        var builder = new StringBuilder();
        var buffer = new char[8192];
        var overflow = false;
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length));
            if (count <= 0) break;
            if (builder.Length < maxChars)
            {
                var take = Math.Min(count, maxChars - builder.Length);
                builder.Append(buffer, 0, take);
                if (take < count) overflow = true;
            }
            else
            {
                overflow = true;
            }
        }
        return (builder.ToString(), overflow);
    }

    // ---- validation ----

    private bool TryParseRun(string stdout, string repoId, out ValidatedRun? run, out string error)
    {
        run = null;
        error = "";
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(stdout);
        }
        catch (JsonException ex)
        {
            error = "engine-stdout-not-single-json: " + SanitizeError(ex.Message);
            return false;
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "engine-stdout-root-not-object";
                return false;
            }
            var shape = new Shape();
            var topRef = shape.String(root, "ref", "root");
            var topMain = shape.String(root, "main", "root");
            shape.Int(root, "total_files", "root");
            shape.Object(root, "counts", "root");
            shape.Array(root, "plans", "root");
            shape.Array(root, "ambiguous", "root");
            shape.Array(root, "out_of_scope", "root");
            shape.Array(root, "non_plans", "root");
            shape.Array(root, "identity_errors", "root");
            var projection = shape.Object(root, "projection", "root");
            if (!shape.Ok)
            {
                error = "invalid-engine-schema: " + shape.Error;
                return false;
            }

            var version = shape.Int(projection, "version", "projection");
            var at = shape.String(projection, "at", "projection");
            var main = shape.String(projection, "main", "projection");
            var projectionRef = shape.String(projection, "ref", "projection");
            var engineHead = shape.String(projection, "engine_head", "projection");
            var fetch = shape.Object(projection, "fetch", "projection");
            var fetchState = shape.String(fetch, "state", "projection.fetch");
            var fetchMain = shape.String(fetch, "main", "projection.fetch");
            var fetchBranches = shape.String(fetch, "branches", "projection.fetch");
            shape.String(fetch, "error", "projection.fetch");
            var deployFacts = shape.Object(projection, "deploy_facts", "projection");
            var deployFactsState = shape.String(deployFacts, "state", "projection.deploy_facts");
            var deployFactsCount = shape.Int(deployFacts, "count", "projection.deploy_facts");
            shape.String(deployFacts, "error", "projection.deploy_facts");
            var freshness = shape.String(projection, "freshness", "projection");
            if (!shape.Ok)
            {
                error = "invalid-engine-schema: " + shape.Error;
                return false;
            }

            if (version != 1)
            {
                error = $"unsupported-projection-version: {version}";
                return false;
            }
            if (string.IsNullOrEmpty(at) || !DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out _))
            {
                error = "invalid-engine-schema: projection.at is not a timestamp";
                return false;
            }
            if (!IsFullSha(main))
            {
                error = "invalid-engine-schema: projection.main is not a 40-hex sha";
                return false;
            }
            if (string.IsNullOrEmpty(projectionRef))
            {
                error = "invalid-engine-schema: projection.ref is empty";
                return false;
            }
            if (engineHead.Length > 0 && !IsFullSha(engineHead))
            {
                error = "invalid-engine-schema: projection.engine_head is not a 40-hex sha or empty";
                return false;
            }
            if (!string.Equals(topMain, main, StringComparison.Ordinal))
            {
                error = "invalid-engine-schema: top-level main differs from projection.main";
                return false;
            }
            if (!string.Equals(topRef, projectionRef, StringComparison.Ordinal))
            {
                error = "invalid-engine-schema: top-level ref differs from projection.ref";
                return false;
            }
            if (!FetchStates.Contains(fetchState) || !FetchMainStates.Contains(fetchMain)
                || !FetchBranchStates.Contains(fetchBranches))
            {
                error = "invalid-engine-schema: projection.fetch has an unsupported state";
                return false;
            }
            if (!DeployFactsStates.Contains(deployFactsState) || deployFactsCount < 0)
            {
                error = "invalid-engine-schema: projection.deploy_facts has an unsupported state/count";
                return false;
            }
            if (!FreshnessValues.Contains(freshness))
            {
                error = "invalid-engine-schema: projection.freshness is unsupported";
                return false;
            }

            var plans = root.GetProperty("plans");
            var rows = new List<PlanProjectionCacheRow>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            long totalBytes = 0;
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var index = 0;
            foreach (var plan in plans.EnumerateArray())
            {
                index++;
                var context = $"plans[{index}]";
                if (plan.ValueKind != JsonValueKind.Object)
                {
                    error = $"invalid-engine-schema: {context} is not an object";
                    return false;
                }
                var planShape = new Shape();
                var planName = planShape.String(plan, "plan", context);
                var path = planShape.String(plan, "path", context);
                var state = planShape.String(plan, "state", context);
                var planProjection = planShape.Object(plan, "projection", context);
                if (!planShape.Ok)
                {
                    error = $"invalid-engine-schema: {context}: {planShape.Error}";
                    return false;
                }

                var validatedPlan = ValidatePlanProjection(planProjection, context, out var planError);
                if (validatedPlan is null)
                {
                    error = $"invalid-engine-schema: {planError}";
                    return false;
                }
                if (!StageValues.Contains(state))
                {
                    error = $"invalid-engine-schema: {context}.state '{state}' is not a v1 stage";
                    return false;
                }
                if (!string.Equals(validatedPlan.Stage, state, StringComparison.Ordinal))
                {
                    error = $"invalid-engine-schema: {context} stage/state mismatch ('{validatedPlan.Stage}' vs '{state}')";
                    return false;
                }
                if (!string.Equals(validatedPlan.PlanId, planName, StringComparison.Ordinal))
                {
                    error = $"invalid-engine-schema: {context} projection.plan_id differs from plan";
                    return false;
                }
                if (!string.Equals(validatedPlan.PlanFile, path, StringComparison.Ordinal))
                {
                    error = $"invalid-engine-schema: {context} projection.plan_file differs from path";
                    return false;
                }
                if (!string.Equals(validatedPlan.At, at, StringComparison.Ordinal)
                    || !string.Equals(validatedPlan.Main, main, StringComparison.Ordinal))
                {
                    error = $"invalid-engine-schema: {context} at/main differ from the run identity";
                    return false;
                }
                if (!ids.Add(validatedPlan.PlanId))
                {
                    error = $"duplicate-plan-id: {validatedPlan.PlanId}";
                    return false;
                }

                // Preserve the engine's raw per-plan JSON exactly (snake_case, explicit nulls,
                // unknown additive keys) inside the Agent HQ envelope. Do not round-trip the
                // per-plan block through a camelCase model.
                var envelope = "{\"contractVersion\":1,\"projection\":" + planProjection.GetRawText() + "}";
                var bytes = Encoding.UTF8.GetByteCount(envelope);
                if (bytes > _options.MaxEnvelopeBytes)
                {
                    error = $"projection-envelope-too-large: {validatedPlan.PlanId} is {bytes} bytes " +
                            $"(cap {_options.MaxEnvelopeBytes})";
                    return false;
                }
                totalBytes += bytes;
                if (totalBytes > _options.MaxCacheBytes)
                {
                    error = $"projection-cache-too-large: {totalBytes} bytes exceeds cap {_options.MaxCacheBytes}";
                    return false;
                }
                rows.Add(new PlanProjectionCacheRow
                {
                    RepositoryId = repoId,
                    PlanId = validatedPlan.PlanId,
                    PlanFile = validatedPlan.PlanFile,
                    ProjectionJson = envelope,
                    UpdatedAt = nowMs
                });
            }

            rows.Sort((a, b) => string.CompareOrdinal(a.PlanId, b.PlanId));
            run = new ValidatedRun(at, main, projectionRef, engineHead, fetchState, rows);
            return true;
        }
    }

    private static ValidatedPlan? ValidatePlanProjection(JsonElement projection, string context,
        out string error)
    {
        error = "";
        var shape = new Shape();
        var stage = shape.String(projection, "stage", context);
        var display = shape.NullableString(projection, "display", context);
        shape.Bool(projection, "fixing", context);
        ValidateNullableWait(shape, projection, "waiting", context);
        ValidateWaitArray(shape, projection, "waits", context);
        ValidateWaitArray(shape, projection, "stale_waits", context);
        ValidateOverlays(shape, shape.Object(projection, "overlays", context), context + ".overlays");
        shape.Bool(projection, "terminal", context);
        shape.Bool(projection, "done", context);
        shape.Bool(projection, "abandoned", context);
        shape.Bool(projection, "legacy_terminal", context);
        var deployFact = shape.NullableObject(projection, "deploy_fact", context);
        if (deployFact is not null) ValidateDeployFact(shape, deployFact.Value, context + ".deploy_fact");
        shape.Bool(projection, "archived", context);
        var planId = shape.String(projection, "plan_id", context);
        var planFile = shape.String(projection, "plan_file", context);
        var planIdSource = shape.String(projection, "plan_id_source", context);
        ValidateLedgerErrors(shape, projection, context + ".ledger_errors");
        ValidateStringArray(shape, projection, "missing_metadata", context + ".missing_metadata");
        var freshness = shape.String(projection, "freshness", context);
        var at = shape.String(projection, "at", context);
        var main = shape.String(projection, "main", context);
        shape.String(projection, "error", context);
        if (!shape.Ok)
        {
            error = $"{context}: {shape.Error}";
            return null;
        }
        if (!StageValues.Contains(stage))
        {
            error = $"{context}.projection.stage '{stage}' is not a v1 stage";
            return null;
        }
        if (display is not null && !DisplayValues.Contains(display))
        {
            error = $"{context}.projection.display '{display}' is not a v1 display";
            return null;
        }
        if (!FreshnessValues.Contains(freshness))
        {
            error = $"{context}.projection.freshness '{freshness}' is not v1";
            return null;
        }
        if (!PlanIdSources.Contains(planIdSource))
        {
            error = $"{context}.projection.plan_id_source '{planIdSource}' is not v1";
            return null;
        }
        if (!IsFullSha(main))
        {
            error = $"{context}.projection.main is not a 40-hex sha";
            return null;
        }
        return new ValidatedPlan(stage, planId, planFile, freshness, at, main);
    }

    private static void ValidateNullableWait(Shape shape, JsonElement parent, string name, string context)
    {
        var wait = shape.NullableObject(parent, name, context);
        if (wait is not null) ValidateWait(shape, wait.Value, $"{context}.{name}");
    }

    private static void ValidateWaitArray(Shape shape, JsonElement parent, string name, string context)
    {
        var array = shape.Array(parent, name, context);
        if (!shape.Ok) return;
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            index++;
            ValidateWait(shape, item, $"{context}.{name}[{index}]");
            if (!shape.Ok) return;
        }
    }

    private static void ValidateWait(Shape shape, JsonElement wait, string context)
    {
        if (!shape.EnsureObject(wait, context)) return;
        var kind = shape.String(wait, "kind", context);
        var state = shape.String(wait, "state", context);
        var linkType = shape.String(wait, "link_type", context);
        shape.String(wait, "link", context);
        shape.String(wait, "reason", context);
        shape.String(wait, "owner", context);
        shape.String(wait, "deadline", context);
        shape.String(wait, "recheck", context);
        shape.Bool(wait, "overdue", context);
        shape.Bool(wait, "resolved", context);
        shape.Bool(wait, "repair_allowed", context);
        shape.String(wait, "detail", context);
        shape.String(wait, "resolver", context);
        if (!shape.Ok) return;
        if (!WaitKinds.Contains(kind))
            shape.Fail($"{context}.kind '{kind}' is not blocked/deferred");
        else if (!WaitStates.Contains(state))
            shape.Fail($"{context}.state '{state}' is not a v1 wait state");
        else if (!WaitLinkTypes.Contains(linkType))
            shape.Fail($"{context}.link_type '{linkType}' is not a v1 link type");
    }

    private static void ValidateOverlays(Shape shape, JsonElement overlays, string context)
    {
        shape.Bool(overlays, "implementing", context);
        shape.Bool(overlays, "verifying", context);
        shape.Bool(overlays, "repair", context);
        shape.Bool(overlays, "fixing", context);
        ValidateNullableWait(shape, overlays, "wait", context);
        var markers = shape.Object(overlays, "markers", context);
        shape.NullableString(markers, "implementation-started", context + ".markers");
        shape.NullableString(markers, "verification-started", context + ".markers");
    }

    private static void ValidateDeployFact(Shape shape, JsonElement fact, string context)
    {
        var kind = shape.String(fact, "kind", context);
        var state = shape.String(fact, "state", context);
        shape.String(fact, "head", context);
        shape.String(fact, "run", context);
        shape.String(fact, "base", context);
        var source = shape.String(fact, "source", context);
        shape.String(fact, "at", context);
        var classification = shape.String(fact, "classification", context);
        shape.String(fact, "verdict", context);
        if (!shape.Ok) return;
        if (!DeployFactKinds.Contains(kind))
            shape.Fail($"{context}.kind '{kind}' is not v1");
        else if (!DeployFactStates.Contains(state))
            shape.Fail($"{context}.state '{state}' is not v1");
        else if (!DeploySources.Contains(source))
            shape.Fail($"{context}.source '{source}' is not v1");
        else if (!DeployClassifications.Contains(classification))
            shape.Fail($"{context}.classification '{classification}' is not v1");
    }

    private static void ValidateLedgerErrors(Shape shape, JsonElement parent, string context)
    {
        var array = shape.Array(parent, "ledger_errors", context);
        if (!shape.Ok) return;
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            index++;
            var itemContext = $"{context}[{index}]";
            if (!shape.EnsureObject(item, itemContext)) return;
            shape.Int(item, "line", itemContext);
            shape.String(item, "message", itemContext);
            if (!shape.Ok) return;
        }
    }

    private static void ValidateStringArray(Shape shape, JsonElement parent, string name, string context)
    {
        var array = shape.Array(parent, name, context);
        if (!shape.Ok) return;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                shape.Fail($"{context} entries must be strings");
                return;
            }
        }
    }

    private static bool IsFullSha(string value)
    {
        if (value.Length != 40) return false;
        foreach (var c in value)
            if (!Uri.IsHexDigit(c)) return false;
        return true;
    }

    private sealed record ValidatedPlan(string Stage, string PlanId, string PlanFile, string Freshness,
        string At, string Main);

    private sealed record ValidatedRun(string At, string Main, string Ref, string EngineHead,
        string FetchState, List<PlanProjectionCacheRow> Rows);

    private sealed record EngineProcessOutcome(int ExitCode, bool TimedOut, bool StdoutOverflow,
        bool StderrOverflow, bool Cancelled, string Stdout, string Stderr, string? StartError);

    /// <summary>Small first-error JSON shape checker. Methods become no-ops once an error is
    /// recorded so callers can validate a run in one straight-line pass.</summary>
    private sealed class Shape
    {
        public string Error { get; private set; } = "";
        public bool Ok => Error.Length == 0;

        public void Fail(string message)
        {
            if (Error.Length == 0) Error = message;
        }

        public string String(JsonElement obj, string name, string context)
        {
            if (!Ok) return "";
            if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            {
                Fail($"{context}.{name}: missing or not a string");
                return "";
            }
            return value.GetString() ?? "";
        }

        public string? NullableString(JsonElement obj, string name, string context)
        {
            if (!Ok) return null;
            if (!obj.TryGetProperty(name, out var value))
            {
                Fail($"{context}.{name}: missing");
                return null;
            }
            if (value.ValueKind == JsonValueKind.Null) return null;
            if (value.ValueKind != JsonValueKind.String)
            {
                Fail($"{context}.{name}: not a string or null");
                return null;
            }
            return value.GetString() ?? "";
        }

        public bool Bool(JsonElement obj, string name, string context)
        {
            if (!Ok) return false;
            if (!obj.TryGetProperty(name, out var value)
                || (value.ValueKind != JsonValueKind.True && value.ValueKind != JsonValueKind.False))
            {
                Fail($"{context}.{name}: missing or not a boolean");
                return false;
            }
            return value.GetBoolean();
        }

        public long Int(JsonElement obj, string name, string context)
        {
            if (!Ok) return 0;
            if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number
                || !value.TryGetInt64(out var number))
            {
                Fail($"{context}.{name}: missing or not an integer");
                return 0;
            }
            return number;
        }

        public JsonElement Object(JsonElement obj, string name, string context)
        {
            if (!Ok) return default;
            if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Object)
            {
                Fail($"{context}.{name}: missing or not an object");
                return default;
            }
            return value;
        }

        public JsonElement? NullableObject(JsonElement obj, string name, string context)
        {
            if (!Ok) return null;
            if (!obj.TryGetProperty(name, out var value))
            {
                Fail($"{context}.{name}: missing");
                return null;
            }
            if (value.ValueKind == JsonValueKind.Null) return null;
            if (value.ValueKind != JsonValueKind.Object)
            {
                Fail($"{context}.{name}: not an object or null");
                return null;
            }
            return value;
        }

        public JsonElement Array(JsonElement obj, string name, string context)
        {
            if (!Ok) return default;
            if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            {
                Fail($"{context}.{name}: missing or not an array");
                return default;
            }
            return value;
        }

        public bool EnsureObject(JsonElement value, string context)
        {
            if (!Ok) return false;
            if (value.ValueKind != JsonValueKind.Object)
            {
                Fail($"{context}: not an object");
                return false;
            }
            return true;
        }
    }

    // ---- effective envelope ----

    private string? ApplyEffectiveEnvelope(string? json, bool startupPending, bool lastOk,
        string lastError, string planId)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        JsonObject? envelope;
        try
        {
            envelope = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException ex)
        {
            // Corrupt cache content is passed through unchanged so the hub read path can
            // classify it as unknown/projection-error rather than silently pretending no
            // derived row exists. A validated runner never writes this.
            _log.Warning(ex,
                "plan projection: cached envelope for {PlanId} is not valid JSON — passing it through for hub classification",
                planId);
            return json;
        }
        if (envelope is null || envelope["contractVersion"] is not JsonValue versionValue
            || !versionValue.TryGetValue<int>(out var contractVersion) || contractVersion != 1
            || envelope["projection"] is not JsonObject)
        {
            // Unsupported/malformed envelope shapes are the hub's contract-mismatch/unknown
            // decision; downgrading here could hide the evidence.
            return json;
        }
        var projection = (JsonObject)envelope["projection"]!;
        var freshness = GetString(projection["freshness"]);
        if (startupPending)
        {
            if (freshness == "fresh")
            {
                projection["freshness"] = "stale";
                projection["error"] = "startup-refresh-pending";
            }
            else if (freshness == "stale")
            {
                if (string.IsNullOrEmpty(GetString(projection["error"])))
                    projection["error"] = "startup-refresh-pending";
            }
            // unknown is preserved with its error (unknown never upgrades).
        }
        else if (!lastOk)
        {
            if (freshness == "fresh" || freshness == "stale")
            {
                projection["freshness"] = "stale";
                projection["error"] = SanitizeError(string.IsNullOrEmpty(lastError)
                    ? "last-run-failed"
                    : $"last-run-failed: {lastError}");
            }
            // unknown is preserved with its error.
        }
        // Last run succeeded: engine block as-is.
        return envelope.ToJsonString();
    }

    private static string GetString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    // ---- small helpers ----

    private void LogResolveFailure(string reason)
    {
        lock (_gate)
        {
            if (string.Equals(_lastResolveFailure, reason, StringComparison.Ordinal)) return;
            _lastResolveFailure = reason;
        }
        _log.Warning(
            "plan projection: disabled/unresolved — {Reason}. Configure AGENTHQ_PLAN_PROJECTION_REPOSITORY " +
            "with a registered repository id or name (root basename) whose plans dir is docs/plans",
            reason);
    }

    private void Wake()
    {
        bool release;
        lock (_gate)
        {
            release = !_wakePending;
            _wakePending = true;
        }
        if (release) _wake.Release();
    }

    private async Task WaitForSignalAsync(TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            await _wake.WaitAsync(timeout, ct);
        }
        finally
        {
            lock (_gate) _wakePending = false;
        }
    }

    private static string RepoName(RepositoryRow repo)
    {
        var trimmed = repo.RootPath.TrimEnd('/', '\\');
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? repo.Id : name;
    }

    private static string FormatIso(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static string Tail(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[^maxChars..];

    private static string SanitizeError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "";
        var builder = new StringBuilder(message.Length);
        var lastSpace = false;
        foreach (var c in message.Trim())
        {
            var ch = char.IsControl(c) ? ' ' : c;
            if (ch == ' ')
            {
                if (lastSpace) continue;
                lastSpace = true;
            }
            else
            {
                lastSpace = false;
            }
            builder.Append(ch);
        }
        var clean = builder.ToString().Trim();
        return clean.Length <= MaxErrorChars ? clean : clean[..(MaxErrorChars - 3)] + "...";
    }

    public void Dispose()
    {
        CancellationTokenSource? stop;
        lock (_gate)
        {
            _disposed = true;
            stop = _stop;
        }
        try { stop?.Cancel(); }
        catch (ObjectDisposedException) { /* already stopped/disposed */ }
        lock (_gate)
        {
            if (!_wakePending)
            {
                _wakePending = true;
                try { _wake.Release(); } catch (SemaphoreFullException) { /* already signalled */ }
            }
        }
    }

    /// <summary>Stop the loop and wait for it (tests/graceful shutdown). Idempotent.</summary>
    public async Task StopAsync()
    {
        Task? loop;
        CancellationTokenSource? stop;
        lock (_gate)
        {
            _disposed = true;
            loop = _loop;
            _loop = null;
            stop = _stop;
            _stop = null;
        }
        try { stop?.Cancel(); }
        catch (ObjectDisposedException) { /* already disposed */ }
        if (!_wakePending)
        {
            lock (_gate) _wakePending = true;
            try { _wake.Release(); } catch (SemaphoreFullException) { /* already signalled */ }
        }
        if (loop is not null)
        {
            try { await loop; }
            catch (OperationCanceledException) { /* expected on stop */ }
        }
        stop?.Dispose();
    }
}
