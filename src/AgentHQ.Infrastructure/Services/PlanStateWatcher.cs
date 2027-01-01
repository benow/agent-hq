using AgentHQ.Models;
using Serilog;

namespace AgentHQ.Infrastructure.Services;

/// <summary>
/// Watches <c>&lt;repoRoot&gt;/&lt;PlansDir&gt;/.state</c> for <c>*.jsonl</c> receipt/deploy-fact
/// changes (§E.2). Non-recursive, debounced, coalescing: any burst of create/change/rename/delete
/// events yields one callback. The directory may be absent at startup; the watcher waits for it
/// to appear and retries a failed watcher creation. Reserved <c>_kill-switch.jsonl</c> and
/// <c>_deploy-facts.jsonl</c> files are triggers only; this watcher never parses plan rows.
/// </summary>
public sealed class PlanStateWatcher : IDisposable
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(2);

    private readonly string _stateDir;
    private readonly Func<string, Task> _onChanged;
    private readonly TimeSpan _debounce;
    private readonly ILogger _log;
    private readonly object _gate = new();

    private FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;
    private Timer? _retryTimer;
    private DateTimeOffset _settleAt;
    private bool _firing;
    private bool _fireAgain;
    private bool _started;
    private bool _disposed;
    private bool _missingLogged;

    public PlanStateWatcher(RepositoryRow repo, Func<string, Task> onChanged,
        TimeSpan? debounce = null, ILogger? logger = null)
    {
        _stateDir = Path.Combine(repo.RootPath, repo.PlansDir ?? "docs/plans", ".state");
        _onChanged = onChanged;
        _debounce = debounce ?? TimeSpan.FromMilliseconds(500);
        if (_debounce < TimeSpan.Zero) _debounce = TimeSpan.Zero;
        _log = (logger ?? Serilog.Log.ForContext<PlanStateWatcher>())
            .ForContext("Subsystem", "projection");
    }

    public string StateDirectory => _stateDir;

    public bool IsWatching
    {
        get { lock (_gate) return _watcher is not null; }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_started || _disposed) return;
            _started = true;
        }
        _log.Debug("state watcher: starting for {Dir}", _stateDir);
        TryAttach();
    }

    private void TryAttach()
    {
        FileSystemWatcher? candidate = null;
        lock (_gate)
        {
            if (_disposed || !_started || _watcher is not null) return;
            if (!Directory.Exists(_stateDir))
            {
                if (!_missingLogged)
                {
                    _missingLogged = true;
                    _log.Information(
                        "state watcher: {Dir} does not exist yet — waiting for the receipt/deploy-fact directory to appear",
                        _stateDir);
                }
                EnsureRetryTimerLocked();
                return;
            }
            try
            {
                candidate = new FileSystemWatcher(_stateDir, "*.jsonl")
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite
                                   | NotifyFilters.CreationTime | NotifyFilters.Size,
                    EnableRaisingEvents = false
                };
                candidate.Created += OnFileEvent;
                candidate.Changed += OnFileEvent;
                candidate.Deleted += OnFileEvent;
                candidate.Renamed += OnRenamed;
                candidate.Error += OnWatcherError;
                candidate.EnableRaisingEvents = true;
                _watcher = candidate;
                candidate = null; // ownership transferred
                _missingLogged = false;
                StopRetryTimerLocked();
                _log.Information("state watcher: watching {Dir} for *.jsonl", _stateDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // The directory may vanish between Exists and construction, or be unwritable;
                // keep the retry timer alive and try again. The board is unaffected.
                _log.Warning(ex, "state watcher: could not watch {Dir} — retrying every {Seconds}s",
                    _stateDir, RetryInterval.TotalSeconds);
                EnsureRetryTimerLocked();
            }
            finally
            {
                candidate?.Dispose();
            }
        }
    }

    private void EnsureRetryTimerLocked()
    {
        if (_disposed || _retryTimer is not null) return;
        _retryTimer = new Timer(_ => TryAttach(), null, RetryInterval, RetryInterval);
    }

    private void StopRetryTimerLocked()
    {
        _retryTimer?.Dispose();
        _retryTimer = null;
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        _log.Debug("state watcher: {ChangeType} {Name} in {Dir}", e.ChangeType, e.Name, _stateDir);
        Schedule();
    }

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        _log.Debug("state watcher: renamed {OldName} -> {Name} in {Dir}", e.OldName, e.Name, _stateDir);
        Schedule();
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        var exception = e.GetException();
        lock (_gate)
        {
            if (_disposed) return;
            _log.Warning(exception,
                "state watcher: watcher error for {Dir} — reattaching", _stateDir);
            try { _watcher?.Dispose(); }
            catch (ObjectDisposedException) { /* already disposed */ }
            _watcher = null;
            EnsureRetryTimerLocked();
        }
        // Reattach immediately if the directory still exists; the retry timer covers absence.
        TryAttach();
    }

    private void Schedule()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _settleAt = DateTimeOffset.UtcNow + _debounce;
            _debounceTimer ??= new Timer(_ => OnDebounceTimer(), null, Timeout.Infinite, Timeout.Infinite);
            var dueMs = Math.Max(1L, (long)Math.Ceiling(_debounce.TotalMilliseconds));
            try
            {
                _debounceTimer.Change(dueMs, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
                // Disposal raced the event; there is nothing left to debounce.
            }
        }
    }

    private async void OnDebounceTimer()
    {
        lock (_gate)
        {
            if (_disposed) return;
            var remaining = _settleAt - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero)
            {
                var dueMs = Math.Max(1L, (long)Math.Ceiling(remaining.TotalMilliseconds));
                try { _debounceTimer?.Change(dueMs, Timeout.Infinite); }
                catch (ObjectDisposedException) { /* disposed */ }
                return;
            }
            if (_firing)
            {
                // A callback is already running; coalesce this settled burst into one more
                // callback once the current one finishes. No queue grows here.
                _fireAgain = true;
                return;
            }
            _firing = true;
        }

        try
        {
            _log.Debug("state watcher: change settled in {Dir} — notifying projection", _stateDir);
            await _onChanged("state-watcher");
        }
        catch (OperationCanceledException)
        {
            _log.Debug("state watcher: change callback cancelled for {Dir}", _stateDir);
        }
        catch (Exception ex)
        {
            // A callback failure must not tear down the watcher: the next change retries and
            // the exception is visible here with the directory and fallback.
            _log.Warning(ex,
                "state watcher: change callback failed for {Dir} — the watcher stays active and the next change retries",
                _stateDir);
        }
        finally
        {
            var again = false;
            lock (_gate)
            {
                _firing = false;
                if (_fireAgain && !_disposed)
                {
                    _fireAgain = false;
                    again = true;
                }
            }
            if (again) Schedule();
        }
    }

    public void Dispose()
    {
        FileSystemWatcher? watcher;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            watcher = _watcher;
            _watcher = null;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
            _retryTimer?.Dispose();
            _retryTimer = null;
        }
        if (watcher is not null)
        {
            try
            {
                watcher.Created -= OnFileEvent;
                watcher.Changed -= OnFileEvent;
                watcher.Deleted -= OnFileEvent;
                watcher.Renamed -= OnRenamed;
                watcher.Error -= OnWatcherError;
                watcher.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed; nothing left to release.
            }
        }
        _log.Debug("state watcher: disposed for {Dir}", _stateDir);
    }
}
