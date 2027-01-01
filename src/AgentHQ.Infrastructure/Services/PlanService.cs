using AgentHQ.Models;
using System.Collections.Concurrent;
using System.Diagnostics;
using AgentHQ.Core.Events;
using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure.Events;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Infrastructure.Watching;

namespace AgentHQ.Infrastructure.Services;

public sealed record TransitionOutcome(
    bool Ok,
    string? Error,
    IReadOnlyList<string> Warnings,
    PlanRow? Plan);

/// <summary>Who is acting: actor_type (session / openclaw / andy / ui), the session id, and
/// the server-resolved actor harness (dsh/cursor/glm/…; resolved from the authenticated caller
/// at the API boundary — never client-supplied; omitted defaults to <c>local</c> so new writes
/// never store <c>unknown</c>).</summary>
public sealed record TransitionActor(string Type, string? SessionId, string? Harness = null)
{
    public static TransitionActor Session(string sessionId, string? harness = null) => new("session", sessionId, harness);
    public static TransitionActor Human(string sessionId = "ui", string? harness = null) => new("andy", sessionId, harness);
    public string HarnessName => Core.Plans.PlanHarness.NormalizeOrDefault(Harness);
}

/// <summary>Result of resolving a &lt;file&gt; argument and applying a command.</summary>
public sealed record CommandOutcome(TransitionOutcome? Outcome, string? ResolveError);

/// <summary>
/// Central plan orchestration: submit/read/update with self-write suppression, lifecycle
/// transitions (command and manual paths share the same rules), blocked flag, dependencies,
/// priority, git-HEAD snapshots, and event emission.
/// </summary>
public sealed class PlanService
{
    private readonly IPlanStore _plans;
    private readonly IRepositoryStore _repositories;
    private readonly IEventStore _events;
    private readonly Serilog.ILogger _log;
    private readonly PlanProjectionService? _projection;
    private readonly Dictionary<string, PlanDirWatcher> _watchers = new();
    private readonly Dictionary<string, PlanStateWatcher> _stateWatchers = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _pathGates = new(StringComparer.Ordinal);
    private Func<string, Task<bool>>? _hasLinkedWriteup;

    /// <summary>Wires the completion-evidence lookup used by done-time gaps (report-evidence):
    /// a plan with a linked write-up never gets a <c>writeup-missing</c> gap. The hub wires
    /// FeatureWriteupService; a spoke uses its own store (the Status Log tokens cover the
    /// rest).</summary>
    public void UseWriteupLinkLookup(Func<string, Task<bool>> lookup) => _hasLinkedWriteup = lookup;

    /// <summary>How long a plan claim stays live before another session may take it over or
    /// release it (collision-guards R1; AGENTHQ_CLAIM_TTL_MINUTES, default 30).</summary>
    public TimeSpan ClaimTtl { get; }

    public PlanService(IPlanStore plans, IRepositoryStore repositories, IEventStore events,
        Serilog.ILogger? logger = null, TimeSpan? claimTtl = null,
        PlanProjectionService? projection = null)
    {
        _plans = plans;
        _repositories = repositories;
        _events = events;
        _projection = projection;
        _log = (logger ?? Serilog.Log.ForContext<PlanService>()).ForContext("Subsystem", "plans");
        ClaimTtl = claimTtl ?? TimeSpan.FromMinutes(Core.Plans.PlanClaim.DefaultTtlMinutes);
    }

    /// <summary>Every live filesystem watcher owned by PlanService (plan files and, when
    /// projection is wired, the receipt/deploy-fact .state watcher) so host disposal is
    /// complete. Idempotent disposal; both watcher types live in this repository's tables.</summary>
    public IEnumerable<IDisposable> Watchers =>
        _watchers.Values.Cast<IDisposable>().Concat(_stateWatchers.Values).ToList();

    public void StartWatcher(RepositoryRow repo)
    {
        if (_watchers.ContainsKey(repo.Id)) return;
        var watcher = new PlanDirWatcher(repo, _plans, async plan =>
        {
            // Plan-file changes are projection inputs (identity, archive shape); this includes
            // lessons.md because the engine reads the plans tree. Mark before the event append
            // so the debounced engine run observes the new file state.
            _projection?.MarkDirty(repo.Id, "plan-file");
            if (Path.GetFileName(plan.FilePath) == "lessons.md")
            {
                await IndexLessonsAsync(repo);
                return;
            }
            await _events.AppendAsync(EventTypes.PlanUpdated, new
            {
                planId = plan.Id, slug = plan.Slug, repositoryId = plan.RepositoryId,
                version = plan.Version, progress = new { checkedCount = plan.Checked, total = plan.Total },
                reason = "external-edit"
            });
        }, onMoved: (from, to) => HandleArchiveMoveAsync(repo, from, to),
           onUnregisteredFile: path => AdoptUnregisteredFileAsync(repo, path));
        watcher.Start();
        _watchers[repo.Id] = watcher;

        if (_projection is not null && _projection.MatchesConfiguredRepository(repo))
        {
            var stateWatcher = new PlanStateWatcher(repo,
                reason =>
                {
                    _projection.MarkDirty(repo.Id, reason);
                    return Task.CompletedTask;
                },
                TimeSpan.FromMilliseconds(_projection.Options.WatchDebounceMilliseconds), _log);
            stateWatcher.Start();
            _stateWatchers[repo.Id] = stateWatcher;
            // Registration/re-discovery is a trigger: a configured repo registered after
            // startup starts resolving now, and startup coalesces this with its first run.
            _projection.MarkDirty(repo.Id, "repo-registered");
        }
    }

    /// <summary>
    /// The watcher adoption backstop (registration-gap cluster B1/B2): a freshly written
    /// markdown file under the plans directory with no registered row is adopted — same
    /// rules as the adopt CLI, with one refinement the multi-file plan feature demands: a
    /// file inside an already-registered plan directory is skipped, because the directory's
    /// aggregator row already tracks it (adopting it would tear it out of the aggregate).
    /// An unregistered plan directory adopts its alphabetically-first markdown (the
    /// 00-OVERVIEW convention) no matter which file triggered — event order must not choose
    /// the umbrella. <c>lessons.md</c> is never adopted; a file under a <c>done/</c>
    /// directory registers and gets status <c>done</c> (no history row — adoption is a
    /// projection bootstrap, not a lifecycle actor); the row's timestamps are backdated to
    /// the file's mtime. Adoption is idempotent by path: the registration is re-checked
    /// immediately before inserting, so a lost race with a submit is a no-op. Anything
    /// outside the plans directory is left alone with a Debug line (watcher chatter level;
    /// the adopt CLI remains the visible escalation).
    /// </summary>
    internal async Task AdoptUnregisteredFileAsync(RepositoryRow repo, string path)
    {
        try
        {
            var plansDir = Path.GetFullPath(Path.Combine(repo.RootPath, repo.PlansDir)).TrimEnd('/');
            var target = Path.GetFullPath(path);
            if (!target.StartsWith(plansDir + "/", StringComparison.Ordinal))
            {
                _log.Debug("watcher adoption skipped: {Path} is outside the plans directory {PlansDir}",
                    target, plansDir);
                return;
            }
            if (!target.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(target) == "lessons.md")
            {
                _log.Debug("watcher adoption skipped for {Path}: not an adoptable markdown file", target);
                return;
            }
            var dir = Path.GetDirectoryName(target)!;
            var isPlanDir = string.Equals(Path.GetDirectoryName(dir), plansDir, StringComparison.Ordinal)
                && !string.Equals(Path.GetFileName(dir), "done", StringComparison.OrdinalIgnoreCase);
            var all = await _plans.ListAsync(repoId: repo.Id);
            if (isPlanDir && all.Any(p =>
                    string.Equals(Path.GetDirectoryName(p.FilePath), dir, StringComparison.Ordinal)))
            {
                _log.Debug("watcher adoption skipped for {Path}: sits in registered plan directory {Dir}; the aggregator covers it",
                    target, dir);
                return;
            }
            // An unregistered plan directory adopts its alphabetically-first markdown — the
            // file that becomes the umbrella — regardless of which file triggered the event.
            var file = isPlanDir
                ? Directory.GetFiles(dir, "*.md")
                    .Where(f => Path.GetFileName(f) != "lessons.md")
                    .OrderBy(f => f, StringComparer.Ordinal)
                    .FirstOrDefault() ?? target
                : target;
            if (await _plans.FindByFilePathAsync(repo.Id, file) is not null) return;
            // A live file whose canonical slug is already registered at this path is already
            // owned. Adopting it used to insert `{slug}-2` as a second holder of the same file.
            var liveSlug = PlanSlug.Normalize(Path.GetFileNameWithoutExtension(file));
            if (!string.IsNullOrWhiteSpace(liveSlug))
            {
                var liveCanonical = all.FirstOrDefault(p =>
                    string.Equals(p.Slug, liveSlug, StringComparison.Ordinal));
                if (liveCanonical is not null && PlanPathHolders.Same(liveCanonical.FilePath, file))
                {
                    _log.Information(
                        "watcher skipped adopting {File}: canonical plan {Slug} already owns that live path",
                        file, liveCanonical.Slug);
                    return;
                }
            }
            // An archive copy of a plan that is already registered (typically still pointing
            // at the live path, or already re-pointed) is a move, not a new plan. Adopting it
            // used to insert `{slug}-2` and then block close_archived_plan on the holder.
            if (await TryAbsorbArchivedCopyAsync(repo, file, all)) return;
            var name = Path.GetFileNameWithoutExtension(file);
            if (string.IsNullOrWhiteSpace(name)) return;
            var (plan, _, _) = await RegisterExistingAsync(repo, file, name);
            // The file may be months old; its timestamps are its file's (the adopt CLI's rule).
            var mtimeMs = new DateTimeOffset(File.GetLastWriteTimeUtc(file)).ToUnixTimeMilliseconds();
            await _plans.StampTimesAsync(plan.Id, mtimeMs);
            var relative = file[plansDir.Length..].Replace('\\', '/');
            if ($"/{relative}".Contains("/done/", StringComparison.OrdinalIgnoreCase)
                && plan.Status != "done")
            {
                await _plans.SetStatusAsync(plan.Id, "done");
                _log.Information("watcher adopted {Slug} from {File} with status done (lived under done/)",
                    plan.Slug, file);
                return;
            }
            _log.Information("watcher adopted new plan {Slug} from {File} (session: null)", plan.Slug, file);
        }
        catch (Exception ex)
        {
            // Watcher callbacks must never throw; a failed adoption is visible in the log and
            // retried on the file's next change (adoption is idempotent by path).
            _log.Warning(ex, "watcher adoption failed for {Path} in {Repo} — it will retry on the file's next change", path, repo.Id);
        }
    }

    /// <summary>The done/abandon archive move: re-point the registration at the archived copy
    /// through the same validated path the API uses, so the row never goes stale.</summary>
    private async Task HandleArchiveMoveAsync(RepositoryRow repo, string from, string to)
    {
        // A move between live/done/archive changes the engine's archive/identity inputs.
        _projection?.MarkDirty(repo.Id, "archive-move");
        var all = await _plans.ListAsync(repoId: repo.Id);
        var plan = all.FirstOrDefault(p => p.FilePath == from)
            ?? all.FirstOrDefault(p =>
                string.Equals(Path.GetFileName(p.FilePath), Path.GetFileName(from), StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.Slug, PlanSlug.Normalize(Path.GetFileNameWithoutExtension(from)),
                    StringComparison.Ordinal));
        if (plan is null) return;
        if (string.Equals(Path.GetFullPath(plan.FilePath), Path.GetFullPath(to), StringComparison.OrdinalIgnoreCase))
            return;
        var outcome = await RepointFileAsync(plan, to, "watcher");
        if (!outcome.Ok)
            _log.Warning("archive move of {Slug} from {From} to {To} could not be recorded: {Error}",
                plan.Slug, from, to, outcome.Error);
    }

    /// <summary>
    /// When an unregistered file sits under <c>done/</c> or <c>archive/</c> and a canonical
    /// row already exists for that basename, absorb the copy: re-point if the live file is
    /// gone, skip adoption if the live file is still present (copy-without-move). Returns
    /// true when the caller must not register a new row. A finished file with no canonical
    /// row is still adopted as <c>done</c> (the registration-gap bootstrap).
    /// </summary>
    private async Task<bool> TryAbsorbArchivedCopyAsync(RepositoryRow repo, string archivedFile,
        IReadOnlyList<PlanRow> all)
    {
        var plansDir = Path.GetFullPath(Path.Combine(repo.RootPath, repo.PlansDir)).TrimEnd('/');
        var target = Path.GetFullPath(archivedFile);
        if (!IsUnder(target, plansDir)) return false;
        var relative = Path.GetRelativePath(plansDir, target);
        if (!ArchivedPlanPath.IsArchivedRelativeToPlansDir(relative)) return false;

        var basename = Path.GetFileName(target);
        var derived = PlanSlug.Normalize(Path.GetFileNameWithoutExtension(target));
        if (string.IsNullOrWhiteSpace(derived) || string.IsNullOrWhiteSpace(basename)) return false;

        var livePath = Path.GetFullPath(Path.Combine(plansDir, basename));
        var canonical = all.FirstOrDefault(p => string.Equals(p.Slug, derived, StringComparison.Ordinal))
            ?? all.FirstOrDefault(p =>
                string.Equals(Path.GetFullPath(p.FilePath), livePath, StringComparison.OrdinalIgnoreCase));
        if (canonical is null) return false;

        if (string.Equals(Path.GetFullPath(canonical.FilePath), target, StringComparison.OrdinalIgnoreCase))
        {
            _log.Information(
                "watcher skipped adopting {File}: canonical plan {Slug} is already registered there",
                target, canonical.Slug);
            return true;
        }

        if (File.Exists(livePath) && !string.Equals(livePath, target, StringComparison.OrdinalIgnoreCase))
        {
            _log.Information(
                "watcher skipped adopting archive copy {File}: canonical plan {Slug} still has live file {Live}",
                target, canonical.Slug, livePath);
            return true;
        }

        var outcome = await RepointFileAsync(canonical, target, "watcher");
        if (!outcome.Ok)
            _log.Warning(
                "watcher could not re-point canonical plan {Slug} onto archive copy {File}: {Error}. " +
                "If another row holds the path, retire it with retire_duplicate_holder then retry close_archived_plan",
                canonical.Slug, target, outcome.Error);
        else
            _log.Information("watcher re-pointed canonical plan {Slug} onto archive copy {File}",
                canonical.Slug, target);
        return true;
    }

    public PlanDirWatcher? WatcherFor(string repositoryId) =>
        _watchers.TryGetValue(repositoryId, out var w) ? w : null;

    // ---- submit / read / update ----

    public async Task<(PlanRow Plan, IReadOnlyList<string> Warnings)> SubmitAsync(
        RepositoryRow repo, string name, string markdown, string? slug = null,
        string? description = null, IReadOnlyList<string>? writeScope = null)
    {
        var explicitDescription = PlanDescription.ValidateExplicit(description);
        var planDescription = explicitDescription.Length > 0
            ? explicitDescription
            : PlanDescription.Derive(markdown);
        // Declared write scope (collision-guards R2) validates at the door: an invalid entry
        // refuses the submit rather than storing a scope the clash rule would silently ignore.
        var (scope, scopeErrors) = WriteScope.Validate(writeScope);
        if (scopeErrors.Count > 0)
            throw new ArgumentException(
                "writeScope refused: " + string.Join("; ", scopeErrors), nameof(writeScope));
        var (chosen, slugWarning) = await ChooseSlugAsync(repo, name, slug);
        var dir = Path.Combine(repo.RootPath, repo.PlansDir);
        Directory.CreateDirectory(dir);
        var filePath = Path.Combine(dir, $"{chosen}.md");
        var watcher = WatcherFor(repo.Id);
        watcher?.NoteSelfWrite();
        await File.WriteAllTextAsync(filePath, markdown);

        var progress = PlanDocument.Progress(markdown);
        var initial = PlanDocumentMetadataService.InitialScalars(name, markdown, planDescription);
        var plan = new PlanRow
        {
            Id = Guid.NewGuid().ToString(),
            Slug = chosen,
            Name = name,
            Title = initial.Title,
            Summary = initial.Summary,
            UserImpact = initial.UserImpact,
            Origin = initial.Origin,
            WaitingOn = initial.WaitingOn,
            Description = planDescription,
            RepositoryId = repo.Id,
            FilePath = filePath,
            Status = PlanStatus.Submitted.Code(),
            ContentHash = PlanDirWatcher.ContentHash(markdown),
            Checked = progress.Checked,
            Total = progress.Total,
            WriteScope = WriteScope.Serialize(scope),
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
        try
        {
            await _plans.InsertAsync(plan);
        }
        catch (Microsoft.Data.Sqlite.SqliteException) when (slug is not null)
        {
            // The uniqueness index is the final word on a race between two submitters of the same
            // chosen slug; report it as the same refusal rather than a raw store error.
            if (_plans.SlugTakenAsync(repo.Id, chosen).GetAwaiter().GetResult())
                throw new SlugTakenException(chosen);
            throw;
        }
        (plan, var metadataWarnings) = await PlanDocumentMetadataService.ApplyDocumentAsync(
            _plans, plan, markdown, fillFallbacks: true, _log);
        var warnings = PlanDocument.MissingSections(markdown)
            .Select(s => $"plan is missing the '{s}' section (soft validation)")
            .ToList();
        warnings.AddRange(metadataWarnings);
        var slugWarningFull = slugWarning is null ? null : $"{slugWarning} ({filePath})";
        if (slugWarningFull is not null) warnings.Add(slugWarningFull);
        await _events.AppendAsync(EventTypes.PlanCreated, new
        {
            planId = plan.Id, slug = chosen, name, repositoryId = repo.Id, status = plan.Status,
            title = plan.Title, summary = plan.Summary, userImpact = plan.UserImpact, origin = plan.Origin,
            progress = new { checkedCount = progress.Checked, total = progress.Total },
            slugWarning = slugWarningFull,
            warnings = warnings.Count == 0 ? null : warnings
        });
        // A new plan file is a projection input (identity/plan count/ledger shape). The
        // watcher sees the bridge's own write and hash-suppresses it, so this explicit
        // trigger is the only prompt refresh; no synthetic plan.projection_changed event.
        _projection?.MarkDirty(repo.Id, "plan-submitted");
        _log.Information("plan submitted {Slug} in {Repo}", chosen, repo.Id);
        return (plan, warnings);
    }

    /// <summary>
    /// D10: a chosen slug is used verbatim and refused when taken — it never gets a -2 suffix
    /// (the author asked for that name). The derived default keeps the suffix behaviour, and a
    /// suffix now comes back as a collision warning (A2): a renamed registration is visible,
    /// never silent.
    /// </summary>
    private async Task<(string Slug, string? CollisionWarning)> ChooseSlugAsync(
        RepositoryRow repo, string name, string? slug)
    {
        if (slug is not null)
        {
            if (!PlanSlug.IsValid(slug))
                throw new ArgumentException(
                    $"slug '{slug}' is not a valid plan slug (lowercase letters, digits and '-', starting with a letter or digit)",
                    nameof(slug));
            if (await _plans.SlugTakenAsync(repo.Id, slug))
                throw new SlugTakenException(slug);
            return (slug, null);
        }
        var chosen = PlanSlug.Derive(name, s => _plans.SlugTakenAsync(repo.Id, s).GetAwaiter().GetResult());
        var requested = PlanSlug.Normalize(name);
        if (requested.Length == 0) requested = "plan";
        return (chosen, requested != chosen
            ? $"slug collision: requested slug '{requested}' is already in use; registered as '{chosen}'"
            : null);
    }

    /// <summary>
    /// Registers a plan file that already exists on disk (adopt — nothing is written). This is
    /// how a drafted plan enters the lifecycle without submit rewriting it: a single drafted
    /// file, or a multi-file plan registered at its overview. The path rules are
    /// <see cref="RepointFileAsync"/>'s: an existing markdown file under the repository's plans
    /// directory (a repo-relative or plans-relative path). A file that is already registered is
    /// returned as-is — idempotent by path, the file is the identity. When the file sits in a
    /// direct subdirectory of the plans directory (not <c>done/</c>), the row is a directory
    /// plan: its progress and hash aggregate every sibling markdown file that is not itself
    /// registered, and sibling directory plans are refreshed (their exclusion set changed).
    /// </summary>
    public async Task<(PlanRow Plan, IReadOnlyList<string> Warnings, bool Existing)> RegisterExistingAsync(
        RepositoryRow repo, string path, string name, string? slug = null, string? description = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("name is required", nameof(name));
        var explicitDescription = PlanDescription.ValidateExplicit(description);
        var root = Path.GetFullPath(repo.RootPath).TrimEnd('/');
        var plansDir = Path.GetFullPath(Path.Combine(root, repo.PlansDir)).TrimEnd('/');
        string target;
        if (Path.IsPathRooted(path))
        {
            target = Path.GetFullPath(path);
        }
        else
        {
            // Accept both repo-relative ("docs/plans/x/00-OVERVIEW.md") and plans-relative
            // ("x/00-OVERVIEW.md"); prefer whichever lands inside the plans directory.
            var asRepo = Path.GetFullPath(Path.Combine(root, path));
            target = asRepo.StartsWith(plansDir + "/", StringComparison.Ordinal)
                ? asRepo
                : Path.GetFullPath(Path.Combine(plansDir, path));
        }
        if (!target.StartsWith(plansDir + "/", StringComparison.Ordinal))
            throw new ArgumentException(
                $"'{path}' does not resolve inside the plans directory {plansDir}; pass a repo-relative or plans-relative path",
                nameof(path));
        if (!target.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"'{target}' is not a markdown file", nameof(path));
        if (!File.Exists(target))
            throw new ArgumentException(
                $"no file at {target} — draft the plan file first, then register it (submit creates its own file; adopt does not)",
                nameof(path));

        var gate = GateFor(repo.Id, target);
        await gate.WaitAsync();
        try
        {
            var holder = await _plans.FindByFilePathAsync(repo.Id, target);
            if (holder is not null) return (holder, Array.Empty<string>(), true);

            var (chosen, slugWarning) = await ChooseSlugAsync(repo, name, slug);
            // A second adopt of a live file whose canonical slug is already taken used to
            // suffix `{slug}-2` and insert a second holder of the same path. Return the
            // existing owner instead.
            if (slugWarning is not null)
            {
                var requested = PlanSlug.Normalize(name);
                if (requested.Length == 0) requested = "plan";
                var canonical = await _plans.GetBySlugAsync(repo.Id, requested);
                if (canonical is not null && PlanPathHolders.Same(canonical.FilePath, target))
                {
                    _log.Information(
                        "register skipped for {File}: canonical plan {Slug} already owns that live path",
                        target, canonical.Slug);
                    return (canonical, Array.Empty<string>(), true);
                }
            }

            var markdown = await File.ReadAllTextAsync(target);
            var planDescription = explicitDescription.Length > 0
                ? explicitDescription
                : PlanDescription.Derive(markdown);
            var all = await _plans.ListAsync(repoId: repo.Id);
            var targetDir = Path.GetDirectoryName(target)!;
            // The aggregator rule, evaluated with this file virtually included: a file in a plan
            // directory aggregates the directory when it is alphabetically first there (the
            // 00-OVERVIEW.md convention); any other registered file tracks only itself.
            var isAggregator = PlanDirWatcher.AggregatorIn(
                all.Append(new PlanRow { Id = "new", FilePath = target }).ToList(), targetDir, plansDir)?.FilePath == target;
            string hash;
            PlanProgress progress;
            if (isAggregator)
            {
                var state = await PlanDirWatcher.DirectoryStateAsync(targetDir, all, target);
                hash = state.Hash;
                progress = state.Progress;
            }
            else
            {
                hash = PlanDirWatcher.ContentHash(markdown);
                progress = PlanDocument.Progress(markdown);
            }
            var initial = PlanDocumentMetadataService.InitialScalars(name, markdown, planDescription);
            var plan = new PlanRow
            {
                Id = Guid.NewGuid().ToString(),
                Slug = chosen,
                Name = name,
                Title = initial.Title,
                Summary = initial.Summary,
                UserImpact = initial.UserImpact,
                Origin = initial.Origin,
                WaitingOn = initial.WaitingOn,
                Description = planDescription,
                RepositoryId = repo.Id,
                FilePath = target,
                Status = PlanStatus.Submitted.Code(),
                ContentHash = hash,
                Checked = progress.Checked,
                Total = progress.Total,
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            try
            {
                await _plans.InsertAsync(plan);
            }
            catch (Exception ex) when (IsUniqueConstraint(ex))
            {
                // Unique (repository_id, slug): a concurrent adopt of the same file. The path
                // owner is the registration; a suffix insert is the duplicate this path refuses.
                var raced = await _plans.FindByFilePathAsync(repo.Id, target);
                if (raced is not null)
                {
                    _log.Warning(ex,
                        "register of {File} lost a unique-slug race; returning existing holder {Slug}",
                        target, raced.Slug);
                    return (raced, Array.Empty<string>(), true);
                }
                if (slug is not null && await _plans.SlugTakenAsync(repo.Id, chosen))
                    throw new SlugTakenException(chosen);
                throw;
            }
            var after = await _plans.FindByFilePathAsync(repo.Id, target);
            if (after is not null && after.Id != plan.Id)
            {
                await _plans.DeleteAsync(plan.Id);
                _log.Warning(
                    "register of {File} inserted {Slug} beside existing holder {Holder}; removed the extra row",
                    target, plan.Slug, after.Slug);
                return (after, Array.Empty<string>(), true);
            }
            (plan, var metadataWarnings) = await PlanDocumentMetadataService.ApplyDocumentAsync(
                _plans, plan, markdown, fillFallbacks: true, _log);
            var warnings = PlanDocument.MissingSections(markdown)
                .Select(s => $"plan is missing the '{s}' section (soft validation)")
                .ToList();
            warnings.AddRange(metadataWarnings);
            var slugWarningFull = slugWarning is null ? null : $"{slugWarning} ({target})";
            if (slugWarningFull is not null) warnings.Add(slugWarningFull);
            await _events.AppendAsync(EventTypes.PlanCreated, new
            {
                planId = plan.Id, slug = chosen, name, repositoryId = repo.Id, status = plan.Status,
                title = plan.Title, summary = plan.Summary, userImpact = plan.UserImpact, origin = plan.Origin,
                progress = new { checkedCount = progress.Checked, total = progress.Total }, registeredFrom = target,
                slugWarning = slugWarningFull,
                warnings = warnings.Count == 0 ? null : warnings
            });
            // Adoption/registration (watcher drop, adopt CLI, API filePath) is a new plan-file
            // input. The watcher's unregistered path returns after adoption and emits no
            // external-change callback, so this explicit trigger is the prompt refresh; no
            // synthetic plan.projection_changed event.
            _projection?.MarkDirty(repo.Id, "plan-registered");
            _log.Information("plan {Slug} registered from existing file {File} in {Repo}", chosen, target, repo.Id);
            await RefreshPlanDirectoryAsync(repo, targetDir, plan.Id);
            return (plan, warnings, false);
        }
        finally
        {
            gate.Release();
        }
    }

    private SemaphoreSlim GateFor(string repositoryId, string filePath) =>
        _pathGates.GetOrAdd(repositoryId + "\n" + PlanPathHolders.Normalize(filePath),
            _ => new SemaphoreSlim(1, 1));

    private static bool IsUniqueConstraint(Exception ex) =>
        ex is Microsoft.Data.Sqlite.SqliteException sqlite
            && sqlite.SqliteErrorCode == 19
            && sqlite.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase)
        || ex is Npgsql.PostgresException pg && pg.SqlState == "23505";

    /// <summary>
    /// A registration in a plan directory can change which row aggregates the directory (and
    /// every sibling's exclusion set). Recompute every other live registered row in that
    /// directory under the aggregator rule. A sibling whose recomputed progress (checked/total)
    /// is unchanged is only re-indexed — its content_hash may have drifted (stale alias hash,
    /// aggregator exclusion set) but nothing visible changed, so updated_at/version stay and
    /// no plan.updated is emitted. Only a progress change bumps the version and emits.
    /// Abandoned rows are never refreshed: their file is archive material, not live state.
    /// </summary>
    private async Task RefreshPlanDirectoryAsync(RepositoryRow repo, string planDir, string exceptPlanId)
    {
        var plansDir = Path.GetFullPath(Path.Combine(repo.RootPath, repo.PlansDir)).TrimEnd('/');
        var all = await _plans.ListAsync(repoId: repo.Id);
        var aggregator = PlanDirWatcher.AggregatorIn(all, planDir, plansDir);
        foreach (var sibling in all.Where(s => s.Id != exceptPlanId
                     && string.Equals(Path.GetDirectoryName(s.FilePath), planDir, StringComparison.Ordinal)))
        {
            if (string.Equals(sibling.Status, "abandoned", StringComparison.Ordinal))
            {
                _log.Debug("plan sibling {Slug} is abandoned — skipping refresh", sibling.Slug);
                continue;
            }
            string hash;
            PlanProgress progress;
            string? markdown = null;
            if (aggregator?.Id == sibling.Id)
            {
                var state = await PlanDirWatcher.DirectoryStateAsync(planDir, all, sibling.FilePath);
                hash = state.Hash;
                progress = state.Progress;
                if (File.Exists(sibling.FilePath)) markdown = await File.ReadAllTextAsync(sibling.FilePath);
            }
            else
            {
                if (!File.Exists(sibling.FilePath)) continue;
                markdown = await File.ReadAllTextAsync(sibling.FilePath);
                hash = PlanDirWatcher.ContentHash(markdown);
                progress = PlanDocument.Progress(markdown);
            }
            if (hash == sibling.ContentHash) continue;
            var progressUnchanged = progress.Checked == sibling.Checked && progress.Total == sibling.Total;
            if (progressUnchanged)
            {
                var reindexed = await _plans.ReindexContentAsync(sibling.Id, hash, progress);
                if (reindexed is not null)
                {
                    _log.Information(
                        "plan sibling reindex slug={Slug} hash={Hash} version={Version} reason=sibling-registered (progress unchanged: no updated_at bump, no plan.updated)",
                        reindexed.Slug, hash, reindexed.Version);
                    await FillDerivedDescriptionIfEmptyAsync(reindexed);
                    if (markdown is not null)
                        await PlanDocumentMetadataService.ApplyDocumentAsync(_plans, reindexed, markdown, false, _log);
                }
                continue;
            }
            var updated = await _plans.UpdateContentAsync(sibling.Id, hash, progress, externalEdit: true);
            if (updated is null) continue;
            await FillDerivedDescriptionIfEmptyAsync(updated);
            if (markdown is not null)
                updated = (await PlanDocumentMetadataService.ApplyDocumentAsync(_plans, updated, markdown, false, _log)).Plan;
            await _events.AppendAsync(EventTypes.PlanUpdated, new
            {
                planId = updated.Id, slug = updated.Slug, repositoryId = updated.RepositoryId,
                version = updated.Version,
                progress = new { checkedCount = updated.Checked, total = updated.Total },
                reason = "sibling-registered"
            });
        }
    }

    /// <summary>A chosen slug (D10) that a plan in the repository already uses.</summary>
    public sealed class SlugTakenException(string slug)
        : Exception($"slug '{slug}' is already used in this repository; choose another or omit the slug")
    {
        public string Slug { get; } = slug;
    }

    /// <summary>The plan a refused chosen slug collides with (for the error's message).</summary>
    public async Task<PlanRow?> FindBySlugAsync(string repositoryId, string slug) =>
        await _plans.GetBySlugAsync(repositoryId, slug);

    /// <summary>Metadata update addressed by slug — the spoke-side handler for a hub-routed
    /// update_plan (priority / implementing-session link). The next snapshot refreshes the
    /// hub's projection.</summary>
    public async Task UpdateMetaBySlugAsync(string repositoryId, string slug, long? priority,
        string? sessionExternalId)
    {
        var plan = await _plans.GetBySlugAsync(repositoryId, slug)
            ?? throw new InvalidOperationException($"plan '{slug}' not found in repository '{repositoryId}'");
        await UpdateMetaWithEventAsync(plan, priority, sessionExternalId, "update_plan");
    }

    /// <summary>
    /// Priority/session-link metadata write plus a plan.metadata_changed event. The event is
    /// load-bearing for a spoke: the hub's worker_plans ONLY refresh via snapshots, and the
    /// spoke marks the projections dirty on any plan.* event — without it an update_plan
    /// priority sat on the spoke until some unrelated plan event happened to fire (observed
    /// in the 2026-12-31 bulk triage: priority reached the hub only on the next snapshot).
    /// </summary>
    private async Task UpdateMetaWithEventAsync(PlanRow plan, long? priority, string? sessionExternalId,
        string command, string? actorType = null, string? actorSessionId = null, string? harness = null,
        string? note = null)
    {
        await _plans.UpdateMetaAsync(plan.Id, priority, sessionExternalId);
        var updated = (await _plans.GetAsync(plan.Id)) ?? plan;
        var changed = new List<string>();
        if (priority is not null) changed.Add("priority");
        if (!string.IsNullOrWhiteSpace(sessionExternalId)) changed.Add("implementedBySessionId");
        string actorHarness;
        try { actorHarness = HarnessOrDefault(harness); }
        catch (ArgumentException) { actorHarness = PlanHarness.Local; }
        await _events.AppendAsync(EventTypes.PlanMetadataChanged, new
        {
            planId = updated.Id, slug = updated.Slug, name = updated.Name,
            repositoryId = updated.RepositoryId, status = updated.Status, priority = updated.Priority,
            sessionExternalId = updated.SessionExternalId, changed, command,
            actor = actorSessionId ?? actorType ?? "openclaw", actorType, actorSessionId,
            actorHarness, note = OneLine(note)
        });
    }

    /// <summary>
    /// Bulk-triage reconciliation (triage_plan / bulk_triage_plans): walk a plan to a target
    /// lifecycle state through the legal edges in ONE operation, optionally applying metadata,
    /// priority and the blocked flag in the same call. Each hop is a real transition with its
    /// own history row (command <c>triage</c>), so the audit trail is the same as doing the
    /// steps one at a time — only the round trips disappear. The whole path is computed and
    /// validated before the first write; an unreachable target refuses with nothing changed.
    /// An inactive-before-done row whose file is already archived takes the close_archived_plan
    /// path, because submitted → done is not a lifecycle edge. Only legal edges are used:
    /// this is a reconciliation convenience, not a state-machine bypass.
    /// </summary>
    public async Task<TransitionOutcome> TriageAsync(PlanRow plan, PlanStatus target, long? priority,
        bool? blocked, string? blockedReason, string? waitingOn, PlanMetadataPatch? patch,
        string actorType, string? actorSessionId, string? note, string? harness = null)
    {
        if (string.IsNullOrWhiteSpace(actorType)) return Fail(plan, "triage requires an actor");
        if (string.IsNullOrWhiteSpace(note)) return Fail(plan, "triage requires a reason");
        if (!PlanStatusCodes.AllCodes.Contains(plan.Status))
            return Fail(plan, $"plan has unknown status '{plan.Status}'");
        if (target == PlanStatus.Submitted)
            return Fail(plan, "triage cannot target 'submitted' (progress is never erased)");

        var from = PlanStatusCodes.FromCode(plan.Status);
        var closeArchived = false;
        IReadOnlyList<(PlanStatus To, string Command)>? path = null;
        if (from == target)
        {
            path = Array.Empty<(PlanStatus, string)>();
        }
        else if (target == PlanStatus.Done
                 && from is PlanStatus.Submitted or PlanStatus.Refining or PlanStatus.InReview or PlanStatus.Deferred)
        {
            closeArchived = true;
        }
        else
        {
            path = PlanStateMachine.PathTo(from, target);
            if (path is null)
                return Fail(plan,
                    $"no legal lifecycle path from '{from.Code()}' to '{target.Code()}' (triage walks legal edges only; restore_plan revives an abandoned row)");
        }

        var warnings = new List<string>();
        // Metadata first: entering done requires userImpact + origin, and the close/done path
        // reads them from the stored row.
        if (patch is { HasAny: true })
        {
            var meta = await SetMetadataAsync(plan, patch, actorType, actorSessionId, harness, note);
            if (!meta.Ok) return meta;
            warnings.AddRange(meta.Warnings);
            plan = meta.Plan!;
        }
        if (priority is not null)
            await UpdateMetaWithEventAsync(plan, priority, null, "triage", actorType, actorSessionId,
                harness, note);
        if (blocked is not null)
        {
            var block = await SetBlockedAsync(plan, blocked.Value, blockedReason, waitingOn,
                actorType, actorSessionId, harness, note);
            if (!block.Ok) return block;
            warnings.AddRange(block.Warnings);
            plan = block.Plan!;
        }

        if (closeArchived)
        {
            var closed = await CloseArchivedAsync(plan, null, actorType, actorSessionId, note, null, harness);
            if (!closed.Ok) return closed;
            closed = closed with { Warnings = warnings.Concat(closed.Warnings).ToList() };
            _log.Information("plan triage {Slug} {From} -> done via close_archived_plan (actor={Actor})",
                plan.Slug, from.Code(), actorSessionId ?? actorType);
            return closed;
        }

        foreach (var hop in path!)
        {
            var outcome = await ApplyManualTransitionAsync(plan, hop.To, actorType, actorSessionId,
                "triage", note, harness: harness, bulk: true);
            if (!outcome.Ok) return outcome;
            warnings.AddRange(outcome.Warnings);
            plan = outcome.Plan!;
        }
        plan = (await _plans.GetAsync(plan.Id)) ?? plan;
        _log.Information("plan triage {Slug} {From} -> {To} ({Hops} hop(s), actor={Actor})",
            plan.Slug, from.Code(), target.Code(), path!.Count, actorSessionId ?? actorType);
        return new TransitionOutcome(true, null, warnings, plan);
    }

    /// <summary>Spoke-side triage handler addressed by slug (the hub routes the same operation
    /// downward for a spoke-owned plan).</summary>
    public async Task<TransitionOutcome> TriageBySlugAsync(string repositoryId, string slug,
        PlanStatus target, long? priority, bool? blocked, string? blockedReason, string? waitingOn,
        PlanMetadataPatch? patch, string actorType, string? actorSessionId, string? note,
        string? harness = null)
    {
        var plan = await _plans.GetBySlugAsync(repositoryId, slug)
            ?? throw new InvalidOperationException($"plan '{slug}' not found in repository '{repositoryId}'");
        return await TriageAsync(plan, target, priority, blocked, blockedReason, waitingOn, patch,
            actorType, actorSessionId, note, harness);
    }

    // ---- implement claim + write scope (agent-hq-collision-guards R1/R2) ----

    private const string ReleaseHint = "release_plan (MCP) or POST /plans/{id}/release";

    /// <summary>Explicit claim (MCP claim_plan / POST /plans/{id}/claim): first writer wins.
    /// A foreign live claim is refused naming the holder, the claim time and the release
    /// path; the holder's own re-claim refreshes it; a stale claim is taken over. The
    /// worktree/branch default to the plan file's Worktree/Branch header.</summary>
    public async Task<TransitionOutcome> ClaimPlanAsync(PlanRow plan, string holder,
        string? worktree, string? branch, string? note, string actorType, string? harness = null)
    {
        var actorHarness = HarnessOrDefault(harness);
        if (string.IsNullOrWhiteSpace(holder))
            return Fail(plan, "claim requires a session or agent id (the holder of record)");
        var now = DateTimeOffset.UtcNow;
        var current = await _plans.GetAsync(plan.Id) ?? plan;
        if (PlanClaim.IsLive(current.ClaimedBy, current.ClaimedAt, now, ClaimTtl)
            && !string.Equals(current.ClaimedBy, holder, StringComparison.Ordinal))
            return Fail(plan, PlanClaim.Refusal(current.ClaimedBy!, current.Claimed!.Value, ClaimTtl, ReleaseHint));

        var (resolvedWorktree, resolvedBranch) = await ResolveClaimLocationAsync(plan, worktree, branch);
        var taken = await _plans.ClaimAsync(plan.Id, holder.Trim(), now.ToUnixTimeMilliseconds(),
            resolvedWorktree, resolvedBranch, (now - ClaimTtl).ToUnixTimeMilliseconds());
        if (!taken)
        {
            // Lost a race: re-read and name the winner (the refusal must never guess).
            var winner = await _plans.GetAsync(plan.Id) ?? plan;
            if (winner.ClaimedBy is { } held && !string.Equals(held, holder, StringComparison.Ordinal))
                return Fail(plan, PlanClaim.Refusal(held, winner.Claimed ?? now, ClaimTtl, ReleaseHint));
            return Fail(plan, "claim was not written — the plan row changed during the claim; re-read and retry");
        }

        var updated = (await _plans.GetAsync(plan.Id))!;
        await _events.AppendAsync(EventTypes.PlanClaimed, new
        {
            planId = plan.Id, slug = plan.Slug, repositoryId = plan.RepositoryId,
            holder = holder.Trim(), worktree = resolvedWorktree, branch = resolvedBranch,
            note = OneLine(note), actor = holder.Trim(), actorType, actorSessionId = holder.Trim(),
            actorHarness = actorHarness
        });
        await _plans.AddHistoryAsync(new HistoryRow
        {
            PlanId = plan.Id,
            FromStatus = plan.Status,
            ToStatus = plan.Status,
            ActorType = actorType,
            ActorSessionId = holder.Trim(),
            ActorHarness = actorHarness,
            Command = "claim",
            Note = ClaimNote(resolvedWorktree, resolvedBranch, note)
        });
        _log.Information("plan claim {Slug} taken by {Holder} worktree={Worktree} branch={Branch}",
            plan.Slug, holder.Trim(), resolvedWorktree, resolvedBranch);
        return new TransitionOutcome(true, null, Array.Empty<string>(), updated);
    }

    /// <summary>Spoke-side claim addressed by slug — the hub routes the owning spoke the same
    /// verb; the spoke's row is the truth.</summary>
    public async Task<TransitionOutcome> ClaimBySlugAsync(string repositoryId, string slug,
        string holder, string? worktree, string? branch, string? note, string actorType, string? harness = null)
    {
        var plan = await _plans.GetBySlugAsync(repositoryId, slug)
            ?? throw new InvalidOperationException($"plan '{slug}' not found in repository '{repositoryId}'");
        return await ClaimPlanAsync(plan, holder, worktree, branch, note, actorType, harness);
    }

    /// <summary>Release: the holder always may; anyone may release a claim older than the
    /// TTL (stale); an unclaimed plan is a no-op reported as a warning.</summary>
    public async Task<TransitionOutcome> ReleasePlanAsync(PlanRow plan, string? sessionId,
        string? note, string actorType, string? harness = null)
    {
        var actorHarness = HarnessOrDefault(harness);
        var now = DateTimeOffset.UtcNow;
        var current = await _plans.GetAsync(plan.Id) ?? plan;
        if (string.IsNullOrWhiteSpace(current.ClaimedBy))
            return new TransitionOutcome(true, null,
                new[] { "no live claim to release; nothing changed" }, current);
        if (PlanClaim.IsLive(current.ClaimedBy, current.ClaimedAt, now, ClaimTtl)
            && sessionId is not null
            && !string.Equals(current.ClaimedBy, sessionId, StringComparison.Ordinal))
            return Fail(plan,
                PlanClaim.ReleaseRefusal(current.ClaimedBy!, current.Claimed!.Value, ClaimTtl, ReleaseHint));

        var released = await _plans.ReleaseClaimAsync(plan.Id, sessionId,
            (now - ClaimTtl).ToUnixTimeMilliseconds());
        if (!released)
        {
            var winner = await _plans.GetAsync(plan.Id) ?? plan;
            if (winner.ClaimedBy is { } held)
                return Fail(plan, PlanClaim.Refusal(held, winner.Claimed ?? now, ClaimTtl, ReleaseHint));
            return Fail(plan, "release was not written — the plan row changed during the release; re-read and retry");
        }

        var updated = (await _plans.GetAsync(plan.Id))!;
        var actor = string.IsNullOrWhiteSpace(sessionId) ? actorType : sessionId!;
        await _events.AppendAsync(EventTypes.PlanReleased, new
        {
            planId = plan.Id, slug = plan.Slug, repositoryId = plan.RepositoryId,
            holder = current.ClaimedBy, actor, actorType, actorSessionId = sessionId,
            actorHarness = actorHarness, note = OneLine(note),
            stale = !string.Equals(current.ClaimedBy, actor, StringComparison.Ordinal)
        });
        await _plans.AddHistoryAsync(new HistoryRow
        {
            PlanId = plan.Id,
            FromStatus = plan.Status,
            ToStatus = plan.Status,
            ActorType = actorType,
            ActorSessionId = sessionId,
            ActorHarness = actorHarness,
            Command = "release",
            Note = OneLine($"released from '{current.ClaimedBy}'" + (string.IsNullOrWhiteSpace(note) ? "" : $" — {note}"))
        });
        _log.Information("plan claim {Slug} released by {Actor} (was {Holder})",
            plan.Slug, actor, current.ClaimedBy);
        return new TransitionOutcome(true, null, Array.Empty<string>(), updated);
    }

    /// <summary>Spoke-side release addressed by slug.</summary>
    public async Task<TransitionOutcome> ReleaseBySlugAsync(string repositoryId, string slug,
        string? sessionId, string? note, string actorType, string? harness = null)
    {
        var plan = await _plans.GetBySlugAsync(repositoryId, slug)
            ?? throw new InvalidOperationException($"plan '{slug}' not found in repository '{repositoryId}'");
        return await ReleasePlanAsync(plan, sessionId, note, actorType, harness);
    }

    /// <summary>Sets the declared write scope (collision-guards R2): validated here, refused
    /// for a plan another session holds a live claim on (the claimant curates its own scope),
    /// stored canonically, and announced so the board's clash badge follows.</summary>
    public async Task<TransitionOutcome> SetWriteScopeAsync(PlanRow plan,
        IEnumerable<string>? writeScope, string? sessionId, string actorType, string? harness = null)
    {
        var actorHarness = HarnessOrDefault(harness);
        var (scope, errors) = WriteScope.Validate(writeScope);
        if (errors.Count > 0)
            return Fail(plan, "writeScope refused: " + string.Join("; ", errors));
        var now = DateTimeOffset.UtcNow;
        var current = await _plans.GetAsync(plan.Id) ?? plan;
        if (PlanClaim.IsLive(current.ClaimedBy, current.ClaimedAt, now, ClaimTtl)
            && (sessionId is null
                || !string.Equals(current.ClaimedBy, sessionId, StringComparison.Ordinal)))
            return Fail(plan,
                PlanClaim.WriteScopeRefusal(current.ClaimedBy!, current.Claimed!.Value, ClaimTtl, ReleaseHint));

        var updated = await _plans.SetWriteScopeAsync(plan.Id, WriteScope.Serialize(scope))
            ?? (await _plans.GetAsync(plan.Id))!;
        await _events.AppendAsync(EventTypes.PlanWriteScopeChanged, new
        {
            planId = plan.Id, slug = plan.Slug, repositoryId = plan.RepositoryId,
            writeScope = scope, actor = sessionId ?? actorType, actorType,
            actorSessionId = sessionId, actorHarness = actorHarness
        });
        _log.Information("plan {Slug} write scope set to [{Scope}] by {Actor}",
            plan.Slug, string.Join(", ", scope), sessionId ?? actorType);
        return new TransitionOutcome(true, null, Array.Empty<string>(), updated);
    }

    /// <summary>Spoke-side write-scope set addressed by slug.</summary>
    public async Task<TransitionOutcome> SetWriteScopeBySlugAsync(string repositoryId, string slug,
        IEnumerable<string>? writeScope, string? sessionId, string actorType, string? harness = null)
    {
        var plan = await _plans.GetBySlugAsync(repositoryId, slug)
            ?? throw new InvalidOperationException($"plan '{slug}' not found in repository '{repositoryId}'");
        return await SetWriteScopeAsync(plan, writeScope, sessionId, actorType, harness);
    }

    /// <summary>Explicit inputs win; otherwise the claim location comes from the plan file's
    /// Worktree/Branch header (the registry line the plan lifecycle stamps on every plan).</summary>
    private async Task<(string? Worktree, string? Branch)> ResolveClaimLocationAsync(
        PlanRow plan, string? worktree, string? branch)
    {
        if (!string.IsNullOrWhiteSpace(worktree) && !string.IsNullOrWhiteSpace(branch))
            return (worktree.Trim(), branch.Trim());
        var content = await TryReadContentAsync(plan);
        var (headerWorktree, headerBranch) = content.IsFound
            ? PlanDocument.WorktreeHeader(content.Markdown)
            : (null, null);
        return (
            string.IsNullOrWhiteSpace(worktree) ? headerWorktree : worktree.Trim(),
            string.IsNullOrWhiteSpace(branch) ? headerBranch : branch.Trim());
    }

    private static string ClaimNote(string? worktree, string? branch, string? note)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(worktree)) parts.Add($"worktree={worktree}");
        if (!string.IsNullOrWhiteSpace(branch)) parts.Add($"branch={branch}");
        if (!string.IsNullOrWhiteSpace(note)) parts.Add(note);
        return parts.Count == 0 ? "claim taken" : string.Join(" · ", parts);
    }

    /// <summary>
    /// The work-command claim gate (R1): a move into implementing is refused while another
    /// session holds a live claim, and the winner's claim is written BEFORE the transition so
    /// a refusal never leaves a half-moved plan. A claim the same session already holds
    /// proceeds silently (the explicit claim_plan call is the refresh path).
    /// </summary>
    private async Task<TransitionOutcome?> ClaimForWorkAsync(PlanRow plan, string? actorSessionId,
        string actorType, string? harness = null)
    {
        var actorHarness = HarnessOrDefault(harness);
        var holder = string.IsNullOrWhiteSpace(actorSessionId) ? actorType : actorSessionId!;
        var now = DateTimeOffset.UtcNow;
        var current = await _plans.GetAsync(plan.Id) ?? plan;
        if (string.Equals(current.ClaimedBy, holder, StringComparison.Ordinal)) return null;
        if (PlanClaim.IsLive(current.ClaimedBy, current.ClaimedAt, now, ClaimTtl))
            return Fail(plan, PlanClaim.Refusal(current.ClaimedBy!, current.Claimed!.Value, ClaimTtl, ReleaseHint));

        var (worktree, branch) = await ResolveClaimLocationAsync(plan, null, null);
        var taken = await _plans.ClaimAsync(plan.Id, holder, now.ToUnixTimeMilliseconds(),
            worktree, branch, (now - ClaimTtl).ToUnixTimeMilliseconds());
        if (!taken)
        {
            var winner = await _plans.GetAsync(plan.Id) ?? plan;
            if (winner.ClaimedBy is { } held && !string.Equals(held, holder, StringComparison.Ordinal))
                return Fail(plan, PlanClaim.Refusal(held, winner.Claimed ?? now, ClaimTtl, ReleaseHint));
            return Fail(plan, "claim was not written — the plan row changed during the claim; re-read and retry");
        }
        await _events.AppendAsync(EventTypes.PlanClaimed, new
        {
            planId = plan.Id, slug = plan.Slug, repositoryId = plan.RepositoryId,
            holder, worktree, branch, actor = holder, actorType, actorSessionId = holder,
            actorHarness = actorHarness
        });
        await _plans.AddHistoryAsync(new HistoryRow
        {
            PlanId = plan.Id,
            FromStatus = plan.Status,
            ToStatus = plan.Status,
            ActorType = actorType,
            ActorSessionId = holder,
            ActorHarness = actorHarness,
            Command = "claim",
            Note = ClaimNote(worktree, branch, null)
        });
        _log.Information("plan {Slug} claimed for {Holder} via the implement path worktree={Worktree} branch={Branch}",
            plan.Slug, holder, worktree, branch);
        return null;
    }


    /// <summary>
    /// Reads a plan's file, or answers that the registration outlived it (D12): a row whose file
    /// is gone is a <c>not_found</c> result naming the path, never a raw exception.
    /// </summary>
    public async Task<PlanContent> TryReadContentAsync(PlanRow plan)
    {
        if (!File.Exists(plan.FilePath))
            return PlanContent.Missing(plan.FilePath);
        try
        {
            return PlanContent.Ok(await File.ReadAllTextAsync(plan.FilePath));
        }
        catch (IOException ex)
        {
            return PlanContent.Missing(plan.FilePath, ex.Message);
        }
    }

    public Task<string> ReadContentAsync(PlanRow plan) => File.ReadAllTextAsync(plan.FilePath);

    /// <summary>
    /// D11: re-points a registration at another plan file. The path must be an existing file
    /// under the plan's own repository root and under that repository's plans directory. The
    /// registration, its history and its slug are kept; the event names the move.
    /// </summary>
    public async Task<TransitionOutcome> RepointFileAsync(PlanRow plan, string path, string actor)
    {
        if (string.IsNullOrWhiteSpace(path)) return Fail(plan, "path is required");
        var repo = await _repositories.GetAsync(plan.RepositoryId);
        if (repo is null) return Fail(plan, $"repository {plan.RepositoryId} is not registered");
        var root = Path.GetFullPath(repo.RootPath).TrimEnd('/');
        var plansDir = Path.GetFullPath(Path.Combine(root, repo.PlansDir)).TrimEnd('/');
        var target = Path.IsPathRooted(path)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(Path.Combine(root, path));
        if (!target.StartsWith(root + "/", StringComparison.Ordinal))
            return Fail(plan, $"'{target}' is outside the repository root {root}");
        if (!target.StartsWith(plansDir + "/", StringComparison.Ordinal))
            return Fail(plan, $"'{target}' is outside the repository's plans directory {plansDir}");
        if (!File.Exists(target)) return Fail(plan, $"no file at {target}");
        if (string.Equals(target, plan.FilePath, StringComparison.Ordinal))
            return Fail(plan, $"plan {plan.Slug} is already registered at {target}");
        var holder = await _plans.FindByFilePathAsync(repo.Id, target);
        if (holder is not null && holder.Id != plan.Id)
            return Fail(plan, $"'{target}' is already registered as plan '{holder.Slug}' ({holder.Id})");

        var from = plan.FilePath;
        var markdown = await File.ReadAllTextAsync(target);
        var updated = await _plans.RepointAsync(plan.Id, target, PlanDirWatcher.ContentHash(markdown),
            PlanDocument.Progress(markdown));
        await _events.AppendAsync(EventTypes.PlanFileChanged, new
        {
            planId = plan.Id, slug = plan.Slug, from, to = target, actor
        });
        _log.Information("plan {Slug} re-pointed {From} → {To} by {Actor}", plan.Slug, from, target, actor);
        return new TransitionOutcome(true, null, Array.Empty<string>(), updated);
    }

    /// <summary>
    /// Close a plan whose file is already archived. Marks <c>done</c> only when the plan file
    /// is under <c>docs/plans/done/</c> or <c>docs/plans/archive/</c>, and re-points the
    /// registration at that copy. Does not use the lifecycle state machine: submitted → done
    /// is illegal there, and this path exists for already-archived files. Refuses live files,
    /// active work, abandoned rows, missing archive copies, and a target path held by another
    /// row. Re-point runs before the transition so a re-run repairs an intermediate state.
    /// History: command <c>close_archived_plan</c>, gitHead null.
    /// </summary>
    public async Task<TransitionOutcome> CloseArchivedAsync(PlanRow plan, string? archivedPath,
        string actorType, string? actorSessionId, string? note,
        PlanOutcomeFacts? outcome = null, string? harness = null)
    {
        string? actorHarness;
        try { actorHarness = HarnessOrDefault(harness); }
        catch (ArgumentException ex) { return Fail(plan, ex.Message); }
        PlanOutcomeFacts? normalizedOutcome = null;
        if (outcome is { HasAny: true })
        {
            try { normalizedOutcome = NormalizeOutcome(outcome); }
            catch (ArgumentException ex) { return Fail(plan, ex.Message); }
            var outcomeError = ValidateOutcomeForStatus(normalizedOutcome, PlanStatus.Done.Code());
            if (outcomeError is not null) return Fail(plan, outcomeError);
        }
        if (!PlanStatusCodes.AllCodes.Contains(plan.Status))
            return Fail(plan, $"plan has unknown status '{plan.Status}'");
        var status = PlanStatusCodes.FromCode(plan.Status);
        if (status == PlanStatus.Abandoned)
            return Fail(plan, "plan is abandoned; close_archived_plan does not revive it");
        if (ArchivedPlanPath.IsActiveWork(status))
            return Fail(plan, $"plan is {plan.Status}; close_archived_plan never closes active work");
        if (!ArchivedPlanPath.CanMarkDone(status))
            return Fail(plan, $"plan is {plan.Status}; only inactive-before-done rows can be closed");

        var repo = await _repositories.GetAsync(plan.RepositoryId);
        if (repo is null) return Fail(plan, $"repository {plan.RepositoryId} is not registered");
        var root = Path.GetFullPath(repo.RootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var plansDir = Path.GetFullPath(Path.Combine(root, repo.PlansDir))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var resolved = ResolveArchivedCopy(plan, root, plansDir, archivedPath);
        if (resolved.Error is not null) return Fail(plan, resolved.Error);
        var target = resolved.Path!;

        if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !target.StartsWith(root + "/", StringComparison.Ordinal))
            return Fail(plan, $"'{target}' is outside the repository root {root}");
        if (!IsUnder(target, plansDir))
            return Fail(plan, $"'{target}' is outside the repository's plans directory {plansDir}");
        var relative = Path.GetRelativePath(plansDir, target);
        if (!ArchivedPlanPath.IsArchivedRelativeToPlansDir(relative))
            return Fail(plan, $"'{target}' is not under {repo.PlansDir}/done/ or {repo.PlansDir}/archive/");
        if (!File.Exists(target))
            return Fail(plan, $"no archived file at {target}");

        var registered = Path.GetFullPath(plan.FilePath);
        var registeredRelative = File.Exists(registered)
            ? Path.GetRelativePath(plansDir, registered)
            : null;
        if (registeredRelative is not null
            && !ArchivedPlanPath.IsArchivedRelativeToPlansDir(registeredRelative)
            && !string.Equals(registered, target, StringComparison.Ordinal))
            return Fail(plan,
                $"plan file is still at the live path {plan.FilePath}; archive it to {repo.PlansDir}/done/ or {repo.PlansDir}/archive/ first");

        var siblings = await _plans.ListAsync(repoId: repo.Id);
        var holder = siblings.FirstOrDefault(p =>
            p.Id != plan.Id && string.Equals(Path.GetFullPath(p.FilePath), target, StringComparison.Ordinal));
        if (holder is not null)
            return Fail(plan,
                $"'{target}' is already registered as plan '{holder.Slug}' ({holder.Id}); " +
                "retire that duplicate holder with retire_duplicate_holder, then retry close_archived_plan");

        var alreadyThere = string.Equals(registered, target, StringComparison.Ordinal);
        if (status != PlanStatus.Done)
        {
            // The archived copy's header is the authored metadata; apply it before the gate so
            // a freshly edited header counts, and refuse before re-pointing or writing status.
            (plan, var gateError) = await PrepareDoneAsync(plan, target);
            if (gateError is not null) return Fail(plan, gateError);
        }

        if (status == PlanStatus.Done && alreadyThere)
        {
            _log.Information("close_archived_plan: {Slug} already done at {Path}", plan.Slug, target);
            if (normalizedOutcome is { HasAny: true })
                return await RecordOutcomeAsync(plan, normalizedOutcome, actorType, actorSessionId, actorHarness, note);
            return new TransitionOutcome(true, null, Array.Empty<string>(), plan);
        }

        if (!alreadyThere)
        {
            var markdown = await File.ReadAllTextAsync(target);
            var updated = await _plans.RepointAsync(plan.Id, target, PlanDirWatcher.ContentHash(markdown),
                PlanDocument.Progress(markdown));
            if (updated is null)
                return Fail(plan, $"re-point of {plan.Slug} to {target} wrote nothing");
            await _events.AppendAsync(EventTypes.PlanFileChanged, new
            {
                planId = plan.Id, slug = plan.Slug, from = plan.FilePath, to = target, actor = actorType
            });
            _log.Information("close_archived_plan re-pointed {Slug} {From} → {To} by {Actor}",
                plan.Slug, plan.FilePath, target, actorSessionId ?? actorType);
            plan = updated;
        }

        if (status == PlanStatus.Done)
        {
            if (normalizedOutcome is { HasAny: true })
                return await RecordOutcomeAsync(plan, normalizedOutcome, actorType, actorSessionId, actorHarness, note);
            return new TransitionOutcome(true, null, Array.Empty<string>(), plan);
        }

        var from = PlanStatusCodes.FromCode(plan.Status);
        await RecordTransitionAsync(plan, from, PlanStatus.Done, actorType, actorSessionId,
            "close_archived_plan", gitHead: null, note, sodWarning: false,
            harness: actorHarness, eventType: EventTypes.PlanBulkStatusChanged, bulk: true,
            outcome: normalizedOutcome);
        plan = (await _plans.GetAsync(plan.Id))!;
        _log.Information("close_archived_plan marked {Slug} done at {Path} by {Actor}",
            plan.Slug, plan.FilePath, actorSessionId ?? actorType);
        return new TransitionOutcome(true, null, Array.Empty<string>(), plan);
    }

    /// <summary>Spoke-side close addressed by slug — the hub routes the owning spoke the same
    /// verb; the spoke owns the tree and the row.</summary>
    public async Task<TransitionOutcome> CloseArchivedBySlugAsync(string repositoryId, string slug,
        string? archivedPath, string actorType, string? actorSessionId, string? note,
        PlanOutcomeFacts? outcome = null, string? harness = null)
    {
        var plan = await _plans.GetBySlugAsync(repositoryId, slug)
            ?? throw new InvalidOperationException($"plan '{slug}' not found in repository '{repositoryId}'");
        return await CloseArchivedAsync(plan, archivedPath, actorType, actorSessionId, note, outcome, harness);
    }

    /// <summary>
    /// Deletes a watcher-created duplicate registration. The file on disk is never touched.
    /// The holder must be a numeric-suffix slug of a canonical row in the same repository
    /// and share that plan's basename. Archive-path holders keep the close_archived_plan
    /// path free. A live-path holder is retired only when the canonical row still owns
    /// that same path. A genuine second plan is refused.
    /// </summary>
    public async Task<TransitionOutcome> RetireDuplicateHolderAsync(PlanRow holder,
        string? canonicalPlanId, string actor)
    {
        var repo = await _repositories.GetAsync(holder.RepositoryId);
        if (repo is null) return Fail(holder, $"repository {holder.RepositoryId} is not registered");

        PlanRow? canonical = null;
        if (!string.IsNullOrWhiteSpace(canonicalPlanId))
        {
            canonical = await _plans.GetAsync(canonicalPlanId.Trim());
            if (canonical is null)
                return Fail(holder, $"canonical plan {canonicalPlanId} not found");
            if (canonical.RepositoryId != holder.RepositoryId)
                return Fail(holder, "canonical plan is in a different repository");
        }
        else
        {
            var derived = DuplicatePlanHolder.CanonicalSlugOf(holder.Slug);
            if (derived is null)
                return Fail(holder,
                    $"plan '{holder.Slug}' is not a numeric-suffix duplicate; pass canonicalPlanId");
            canonical = await _plans.GetBySlugAsync(holder.RepositoryId, derived);
            if (canonical is null)
                return Fail(holder, $"no canonical plan '{derived}' in this repository");
        }

        if (canonical.Id == holder.Id)
            return Fail(holder, "cannot retire the canonical plan as its own duplicate");
        if (!DuplicatePlanHolder.IsSuffixSlug(holder.Slug, canonical.Slug))
            return Fail(holder,
                $"plan '{holder.Slug}' is not a numeric-suffix duplicate of '{canonical.Slug}'");

        var holderName = Path.GetFileName(holder.FilePath);
        var canonicalName = Path.GetFileName(canonical.FilePath);
        var expectedName = canonical.Slug + ".md";
        if (!string.Equals(holderName, canonicalName, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(holderName, expectedName, StringComparison.OrdinalIgnoreCase))
            return Fail(holder,
                $"duplicate holder '{holder.Slug}' is registered at {holder.FilePath}, which is not the canonical file '{canonicalName}'");

        var plansDir = Path.GetFullPath(Path.Combine(repo.RootPath, repo.PlansDir))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var holderPath = Path.GetFullPath(holder.FilePath);
        var archived = IsUnder(holderPath, plansDir)
            && ArchivedPlanPath.IsArchivedRelativeToPlansDir(Path.GetRelativePath(plansDir, holderPath));
        var liveDuplicate = PlanPathHolders.Same(holder.FilePath, canonical.FilePath)
            && IsUnder(holderPath, plansDir)
            && !archived;
        if (!archived && !liveDuplicate)
            return Fail(holder,
                $"duplicate holder '{holder.Slug}' is not an archive-path holder and does not share the canonical live path {canonical.FilePath}");

        if (archived && ArchivedPlanPath.IsActiveWork(PlanStatusCodes.FromCode(holder.Status)))
            return Fail(holder, $"duplicate holder '{holder.Slug}' is {holder.Status}; retire never deletes active work");

        var deleted = await DeleteAsync(holder, actor);
        _log.Information(
            "retire_duplicate_holder removed {Holder} ({HolderId}) so canonical {Canonical} can take {File}; file kept",
            holder.Slug, holder.Id, canonical.Slug, holder.FilePath);
        return deleted;
    }

    /// <summary>Spoke-side retire addressed by the duplicate holder's slug.</summary>
    public async Task<TransitionOutcome> RetireDuplicateHolderBySlugAsync(string repositoryId,
        string holderSlug, string? canonicalSlug, string actor)
    {
        var holder = await _plans.GetBySlugAsync(repositoryId, holderSlug)
            ?? throw new InvalidOperationException($"plan '{holderSlug}' not found in repository '{repositoryId}'");
        string? canonicalId = null;
        if (!string.IsNullOrWhiteSpace(canonicalSlug))
        {
            var canonical = await _plans.GetBySlugAsync(repositoryId, canonicalSlug.Trim())
                ?? throw new InvalidOperationException(
                    $"canonical plan '{canonicalSlug}' not found in repository '{repositoryId}'");
            canonicalId = canonical.Id;
        }
        return await RetireDuplicateHolderAsync(holder, canonicalId, actor);
    }

    private sealed record ArchivedCopy(string? Path, string? Error);

    private static ArchivedCopy ResolveArchivedCopy(PlanRow plan, string root, string plansDir,
        string? archivedPath)
    {
        if (!string.IsNullOrWhiteSpace(archivedPath))
        {
            var trimmed = archivedPath.Trim();
            var supplied = Path.IsPathRooted(trimmed)
                ? Path.GetFullPath(trimmed)
                : Path.GetFullPath(Path.Combine(root, trimmed));
            // archivedPath may be repo-relative (docs/plans/done/x.md) or plans-relative (done/x.md).
            if (!File.Exists(supplied))
            {
                var underPlans = Path.GetFullPath(Path.Combine(plansDir, trimmed));
                if (File.Exists(underPlans)) supplied = underPlans;
            }
            return new ArchivedCopy(supplied, null);
        }

        var registered = Path.GetFullPath(plan.FilePath);
        if (File.Exists(registered))
        {
            var rel = Path.GetRelativePath(plansDir, registered);
            if (ArchivedPlanPath.IsArchivedRelativeToPlansDir(rel))
                return new ArchivedCopy(registered, null);
        }

        var basename = Path.GetFileName(plan.FilePath);
        if (string.IsNullOrWhiteSpace(basename) ||
            basename.Equals("lessons.md", StringComparison.OrdinalIgnoreCase))
            return new ArchivedCopy(null, "cannot close lessons.md");

        var doneCopy = Path.GetFullPath(Path.Combine(plansDir, "done", basename));
        var archiveMatches = new List<string>();
        var archiveRoot = Path.Combine(plansDir, "archive");
        if (Directory.Exists(archiveRoot))
        {
            foreach (var file in Directory.EnumerateFiles(archiveRoot, basename, SearchOption.AllDirectories))
                archiveMatches.Add(Path.GetFullPath(file));
        }

        var doneExists = File.Exists(doneCopy);
        if (doneExists && archiveMatches.Count == 0)
            return new ArchivedCopy(doneCopy, null);
        if (!doneExists && archiveMatches.Count == 1)
            return new ArchivedCopy(archiveMatches[0], null);
        if (doneExists && archiveMatches.Count > 0)
            return new ArchivedCopy(null,
                $"archived copy is ambiguous: {doneCopy} and {archiveMatches.Count} match(es) under archive/; pass archivedPath");
        if (archiveMatches.Count > 1)
            return new ArchivedCopy(null,
                $"archived copy is ambiguous: {archiveMatches.Count} files named {basename} under archive/; pass archivedPath");
        return new ArchivedCopy(null,
            $"no archived file named {basename} under done/ or archive/; move the plan file there first");
    }

    private static bool IsUnder(string path, string directory)
    {
        var prefix = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return path.StartsWith(prefix + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || path.StartsWith(prefix + "/", StringComparison.Ordinal);
    }

    /// <summary>
    /// Ledger reconciliation (Decision 5): the one narrow re-point/mark-done path used by
    /// `reconcile-plans`. It deliberately does not call <see cref="RepointFileAsync"/> /
    /// <c>FindByFilePathAsync</c> — those throw on duplicate-path clusters and refuse an
    /// abandoned holder, which is exactly the case a reconcile re-point repairs. Refuses
    /// abandoned rows, active statuses (never auto-closes live work) and `markDone` outside
    /// inactive-before-done (including already-done). The re-point runs before the transition
    /// so every intermediate state is repaired by re-running. No writes on refusal.
    /// </summary>
    public async Task<TransitionOutcome> ReconcileApplyAsync(PlanRow row, bool markDone,
        string? newFilePath, string note)
    {
        if (!PlanStatusCodes.AllCodes.Contains(row.Status))
            return Fail(row, $"plan has unknown status '{row.Status}'");
        var status = PlanStatusCodes.FromCode(row.Status);
        if (status == PlanStatus.Abandoned)
            return Fail(row, "plan is abandoned");
        if (status is PlanStatus.Implementing or PlanStatus.Implemented or PlanStatus.Verifying
            or PlanStatus.Fixing or PlanStatus.Verified)
            return Fail(row, $"plan is {row.Status}; reconcile never auto-closes active work");
        if (markDone && status is not (PlanStatus.Submitted or PlanStatus.Refining
                or PlanStatus.InReview or PlanStatus.Deferred))
            return Fail(row, status == PlanStatus.Done
                ? "plan is already done"
                : $"plan is {row.Status}; only inactive-before-done rows can be marked done");
        if (!markDone && string.IsNullOrWhiteSpace(newFilePath))
            return Fail(row, "nothing to apply");

        var repo = await _repositories.GetAsync(row.RepositoryId);
        if (repo is null) return Fail(row, $"repository {row.RepositoryId} is not registered");
        var root = Path.GetFullPath(repo.RootPath).TrimEnd('/');
        var plansDir = Path.GetFullPath(Path.Combine(root, repo.PlansDir)).TrimEnd('/');
        var current = Path.GetFullPath(row.FilePath);
        var updated = row;
        var gatePrepared = false;

        if (!string.IsNullOrWhiteSpace(newFilePath))
        {
            var target = Path.IsPathRooted(newFilePath)
                ? Path.GetFullPath(newFilePath)
                : Path.GetFullPath(Path.Combine(root, newFilePath));
            if (!target.StartsWith(root + "/", StringComparison.Ordinal))
                return Fail(row, $"'{target}' is outside the repository root {root}");
            if (!target.StartsWith(plansDir + "/", StringComparison.Ordinal))
                return Fail(row, $"'{target}' is outside the repository's plans directory {plansDir}");
            if (!string.Equals(target, current, StringComparison.Ordinal))
            {
                if (!File.Exists(target))
                    return Fail(row, $"destination not present in working tree: {target}");
                var all = await _plans.ListAsync(repoId: row.RepositoryId);
                var holder = all.FirstOrDefault(p => p.Id != row.Id && p.Status != "abandoned"
                    && string.Equals(Path.GetFullPath(p.FilePath), target, StringComparison.Ordinal));
                if (holder is not null)
                    return Fail(row, $"'{target}' is still registered to non-abandoned plan '{holder.Slug}' ({holder.Id})");
                // The done gate reads the destination's metadata BEFORE the re-point: a refusal
                // must leave the registration (and file_changed history) untouched.
                if (markDone)
                {
                    (updated, var destinationGateError) = await PrepareDoneAsync(row, target);
                    if (destinationGateError is not null) return Fail(updated, destinationGateError);
                    gatePrepared = true;
                }
                var from = row.FilePath;
                var markdown = await File.ReadAllTextAsync(target);
                await _plans.RepointAsync(row.Id, target, PlanDirWatcher.ContentHash(markdown),
                    PlanDocument.Progress(markdown));
                updated = (await _plans.GetAsync(row.Id))!;
                await _events.AppendAsync(EventTypes.PlanFileChanged, new
                {
                    planId = row.Id, slug = row.Slug, from, to = target, actor = "reconcile"
                });
                _log.Information("plan {Slug} re-pointed {From} → {To} by reconcile",
                    row.Slug, from, target);
            }
        }

        if (markDone)
        {
            if (!gatePrepared)
            {
                (updated, var gateError) = await PrepareDoneAsync(updated);
                if (gateError is not null) return Fail(updated, gateError);
            }
            var fromStatus = PlanStatusCodes.FromCode(updated.Status);
            await RecordTransitionAsync(updated, fromStatus, PlanStatus.Done, "reconcile", null,
                "reconcile", null, note, sodWarning: false, viaShortcut: false,
                eventType: EventTypes.PlanBulkStatusChanged, bulk: true);
            updated = (await _plans.GetAsync(row.Id))!;
        }

        return new TransitionOutcome(true, null, Array.Empty<string>(), updated);
    }

    /// <summary>
    /// D11: deletes the registration — row, history, dependencies and blocks, in one
    /// transaction. The file on disk is never touched. The event carries identity, not content.
    /// </summary>
    public async Task<TransitionOutcome> DeleteAsync(PlanRow plan, string actor)
    {
        var dependents = await _plans.DependentsAsync(plan.Id);
        await _plans.DeleteAsync(plan.Id);
        await _events.AppendAsync(EventTypes.PlanDeleted, new
        {
            planId = plan.Id, slug = plan.Slug, repositoryId = plan.RepositoryId, actor
        });
        _log.Information("plan {Slug} deleted by {Actor}; file kept at {File}", plan.Slug, actor, plan.FilePath);
        var warnings = dependents
            .Select(d => $"plan '{d.Slug}' ({d.Id}) depended on the deleted plan; that dependency no longer resolves")
            .ToList();
        return new TransitionOutcome(true, null, warnings, plan);
    }

    public async Task<PlanRow> WriteContentAsync(PlanRow plan, string markdown)
    {
        var watcher = WatcherFor(plan.RepositoryId);
        watcher?.NoteSelfWrite();
        await File.WriteAllTextAsync(plan.FilePath, markdown);
        // Self-write: hash + progress update in the same step, no version bump, no event. The
        // aggregator of a plan directory carries the directory's aggregate state; every other
        // registered row there is single-file.
        string hash;
        PlanProgress progress;
        var repo = await _repositories.GetAsync(plan.RepositoryId);
        var plansDir = repo is null
            ? watcher?.PlansDirAbsolute
            : Path.GetFullPath(Path.Combine(repo.RootPath, repo.PlansDir)).TrimEnd('/');
        var dir = Path.GetDirectoryName(plan.FilePath);
        var all = await _plans.ListAsync(repoId: plan.RepositoryId);
        var aggregator = dir is null || plansDir is null ? null : PlanDirWatcher.AggregatorIn(all, dir, plansDir);
        if (aggregator?.Id == plan.Id && dir is not null)
        {
            var state = await PlanDirWatcher.DirectoryStateAsync(dir, all, plan.FilePath);
            hash = state.Hash;
            progress = state.Progress;
        }
        else
        {
            hash = PlanDirWatcher.ContentHash(markdown);
            progress = PlanDocument.Progress(markdown);
        }
        var updated = await _plans.UpdateContentAsync(plan.Id, hash, progress, externalEdit: false)
               ?? (await _plans.GetAsync(plan.Id))!;
        if (string.IsNullOrEmpty(updated.Description))
        {
            var derived = PlanDescription.Derive(markdown);
            if (derived.Length > 0)
                updated = await _plans.SetDescriptionIfEmptyAsync(updated.Id, derived) ?? updated;
        }
        (updated, _) = await PlanDocumentMetadataService.ApplyDocumentAsync(
            _plans, updated, markdown, fillFallbacks: false, _log);
        return updated;
    }

    /// <summary>R1 fallback fill: derives a deterministic description from the plan file only
    /// when the row's description is still empty. An explicit description is never overwritten;
    /// a missing file is logged and skipped (not an error — the watcher/adopt path owns it).</summary>
    private async Task FillDerivedDescriptionIfEmptyAsync(PlanRow plan)
    {
        if (!string.IsNullOrEmpty(plan.Description)) return;
        if (!File.Exists(plan.FilePath)) return;
        string markdown;
        try
        {
            markdown = await File.ReadAllTextAsync(plan.FilePath);
        }
        catch (IOException ex)
        {
            _log.Warning(ex, "plan description fill skipped for {Slug}: could not read {File}", plan.Slug, plan.FilePath);
            return;
        }
        catch (UnauthorizedAccessException ex)
        {
            _log.Warning(ex, "plan description fill skipped for {Slug}: cannot read {File}", plan.Slug, plan.FilePath);
            return;
        }
        await FillDerivedDescriptionFromMarkdownAsync(plan, markdown);
    }

    private async Task FillDerivedDescriptionFromMarkdownAsync(PlanRow plan, string markdown)
    {
        if (!string.IsNullOrEmpty(plan.Description)) return;
        var derived = PlanDescription.Derive(markdown);
        if (derived.Length == 0) return;
        var filled = await _plans.SetDescriptionIfEmptyAsync(plan.Id, derived);
        if (filled is not null)
            _log.Information("plan description derived slug={Slug} description={Description}", filled.Slug, derived);
    }

    // ---- report metadata (plan-report-metadata R2-R5) ----

    /// <summary>Explicit metadata write (MCP set_plan_metadata / REST): validates every
    /// supplied scalar (length errors are refusals, never truncation), resolves relationship
    /// tokens with warnings for unresolved slugs, records who/when (history + event) and
    /// announces supersession housekeeping. Unsupplied fields are untouched.</summary>
    public async Task<TransitionOutcome> SetMetadataAsync(PlanRow plan, PlanMetadataPatch patch,
        string actorType, string? actorSessionId, string? harness = null, string? note = null)
    {
        if (!patch.HasAny) return Fail(plan, "no metadata fields supplied");
        string actorHarness;
        try
        {
            actorHarness = HarnessOrDefault(harness);
            if (patch.HasTitle) patch.Title = PlanMetadataValidation.ValidateTitle(patch.Title);
            if (patch.HasSummary) patch.Summary = PlanMetadataValidation.ValidateSummary(patch.Summary);
            if (patch.HasUserImpact) patch.UserImpact = PlanMetadataValidation.ValidateUserImpact(patch.UserImpact);
            if (patch.HasOrigin) patch.Origin = PlanMetadataValidation.ValidateOrigin(patch.Origin);
            if (patch.HasWaitingOn) patch.WaitingOn = PlanWaitingOn.Normalize(patch.WaitingOn);
        }
        catch (ArgumentException ex)
        {
            return Fail(plan, ex.Message);
        }

        var warnings = new List<string>();
        IReadOnlyList<string>? depIds = null, supIds = null, supByIds = null;
        if (patch.HasDependsOn)
        {
            (depIds, var depWarnings) = await PlanDocumentMetadataService.ResolveLinksAsync(
                _plans, plan.RepositoryId, plan.Id, patch.DependsOn ?? Array.Empty<string>(),
                "dependsOn", _log, skipSelf: true);
            warnings.AddRange(depWarnings);
        }
        if (patch.HasSupersedes)
        {
            (supIds, var supWarnings) = await PlanDocumentMetadataService.ResolveLinksAsync(
                _plans, plan.RepositoryId, plan.Id, patch.Supersedes ?? Array.Empty<string>(),
                "supersedes", _log, skipSelf: true);
            warnings.AddRange(supWarnings);
        }
        if (patch.HasSupersededBy)
        {
            (supByIds, var supByWarnings) = await PlanDocumentMetadataService.ResolveLinksAsync(
                _plans, plan.RepositoryId, plan.Id, patch.SupersededBy ?? Array.Empty<string>(),
                "supersededBy", _log, skipSelf: true);
            warnings.AddRange(supByWarnings);
        }

        var oldSupersedes = patch.HasSupersedes
            ? (await _plans.SupersessionsAsync(plan.Id)).Select(p => p.Id).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var oldSupersededBy = patch.HasSupersededBy
            ? (await _plans.SupersededByAsync(plan.Id)).Select(p => p.Id).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

        await _plans.UpdateMetadataAsync(plan.Id, patch);
        if (depIds is not null)
        {
            await _plans.ClearDependenciesAsync(plan.Id);
            foreach (var id in depIds)
            {
                if (!await _plans.AddDependencyAsync(plan.Id, id))
                {
                    warnings.Add($"dependsOn: edge to {id} refused (self-reference or cycle)");
                    _log.Warning("metadata dependsOn edge skipped slug={Slug} target={Target} reason=self-or-cycle",
                        plan.Slug, id);
                }
            }
        }
        if (supIds is not null) await _plans.ReplaceSupersessionsAsync(plan.Id, supIds);
        if (supByIds is not null) await _plans.ReplaceSupersededByAsync(plan.Id, supByIds);

        var updated = (await _plans.GetAsync(plan.Id))!;
        var actor = actorSessionId ?? actorType;
        var cleanNote = OneLine(note);
        var changed = ChangedFields(patch);

        await _plans.AddHistoryAsync(new HistoryRow
        {
            PlanId = plan.Id,
            FromStatus = plan.Status,
            ToStatus = plan.Status,
            ActorType = actorType,
            ActorSessionId = actorSessionId,
            ActorHarness = actorHarness,
            Command = "metadata",
            Note = cleanNote ?? "metadata: " + string.Join(", ", changed)
        });
        await _events.AppendAsync(EventTypes.PlanMetadataChanged, new
        {
            planId = plan.Id, slug = plan.Slug, name = plan.Name, repositoryId = plan.RepositoryId,
            status = updated.Status, title = updated.Title, summary = updated.Summary,
            userImpact = updated.UserImpact, origin = updated.Origin, waitingOn = updated.WaitingOn,
            changed, actor, actorType, actorSessionId, actorHarness, note = cleanNote,
            warnings = warnings.Count == 0 ? null : warnings
        });

        if (supIds is not null)
        {
            foreach (var id in supIds.Where(id => !oldSupersedes.Contains(id)))
            {
                var target = await _plans.GetAsync(id);
                if (target is null) continue;
                await _events.AppendAsync(EventTypes.PlanSuperseded, new
                {
                    planId = target.Id, slug = target.Slug, repositoryId = target.RepositoryId,
                    supersededBy = new { id = plan.Id, slug = plan.Slug },
                    actor, actorType, actorSessionId, actorHarness, note = cleanNote, bulk = true
                });
            }
        }
        if (supByIds is not null)
        {
            foreach (var id in supByIds.Where(id => !oldSupersededBy.Contains(id)))
            {
                var other = await _plans.GetAsync(id);
                if (other is null) continue;
                await _events.AppendAsync(EventTypes.PlanSuperseded, new
                {
                    planId = plan.Id, slug = plan.Slug, repositoryId = plan.RepositoryId,
                    supersededBy = new { id = other.Id, slug = other.Slug },
                    actor, actorType, actorSessionId, actorHarness, note = cleanNote, bulk = true
                });
            }
        }
        _log.Information("plan metadata updated {Slug} changed=[{Changed}] by {Actor} harness={Harness}",
            plan.Slug, string.Join(",", changed), actor, actorHarness);
        return new TransitionOutcome(true, null, warnings, updated);
    }

    public async Task<TransitionOutcome> SetMetadataBySlugAsync(string repositoryId, string slug,
        PlanMetadataPatch patch, string actorType, string? actorSessionId, string? harness = null,
        string? note = null)
    {
        var plan = await _plans.GetBySlugAsync(repositoryId, slug)
            ?? throw new InvalidOperationException($"plan '{slug}' not found in repository '{repositoryId}'");
        return await SetMetadataAsync(plan, patch, actorType, actorSessionId, harness, note);
    }

    private static List<string> ChangedFields(PlanMetadataPatch patch)
    {
        var fields = new List<string>();
        if (patch.HasTitle) fields.Add("title");
        if (patch.HasSummary) fields.Add("summary");
        if (patch.HasUserImpact) fields.Add("userImpact");
        if (patch.HasOrigin) fields.Add("origin");
        if (patch.HasWaitingOn) fields.Add("waitingOn");
        if (patch.HasDependsOn) fields.Add("dependsOn");
        if (patch.HasSupersedes) fields.Add("supersedes");
        if (patch.HasSupersededBy) fields.Add("supersededBy");
        return fields;
    }

    /// <summary>Blocked-set path (MCP set_plan_blocked / REST PATCH): reason required to block
    /// (also recorded as blockedReason), optional waitingOn (andy|agent|external). Unblocking
    /// clears blockedReason and waitingOn — documented behaviour. Records history + event with
    /// the explicit harness and one-line note.</summary>
    public Task<TransitionOutcome> SetBlockedAsync(PlanRow plan, bool blocked, string? reason,
        string? waitingOn, string actorType, string? actorSessionId, string? harness = null,
        string? note = null) =>
        ApplyBlockAsync(plan, blocked, reason, new TransitionActor(actorType, actorSessionId, harness),
            waitingOn, note);

    public async Task<TransitionOutcome> SetBlockedBySlugAsync(string repositoryId, string slug,
        bool blocked, string? reason, string? waitingOn, string actorType, string? actorSessionId,
        string? harness = null, string? note = null)
    {
        var plan = await _plans.GetBySlugAsync(repositoryId, slug)
            ?? throw new InvalidOperationException($"plan '{slug}' not found in repository '{repositoryId}'");
        return await SetBlockedAsync(plan, blocked, reason, waitingOn, actorType, actorSessionId, harness, note);
    }

    /// <summary>Records done-state facts on a plan already verified/done without moving the
    /// lifecycle (record_plan_outcome with no target status). Facts are only ever supplied —
    /// never inferred. verified accepts verifiedBy/verifiedAt; done accepts doneAt and the
    /// landed/deployed facts (plus verifiedBy/verifiedAt).</summary>
    public async Task<TransitionOutcome> RecordOutcomeAsync(PlanRow plan, PlanOutcomeFacts facts,
        string actorType, string? actorSessionId, string? harness = null, string? note = null)
    {
        if (plan.Status is not ("verified" or "done"))
            return Fail(plan, $"plan is {plan.Status}; outcome facts apply only to verified/done plans " +
                              "(pass a target status to transition first)");
        string actorHarness;
        try
        {
            actorHarness = HarnessOrDefault(harness);
            facts = NormalizeOutcome(facts);
        }
        catch (ArgumentException ex)
        {
            return Fail(plan, ex.Message);
        }
        var error = ValidateOutcomeForStatus(facts, plan.Status);
        if (error is not null) return Fail(plan, error);

        // Post-done facts are the flagged exception path (report-evidence): recording facts on
        // an already-done plan is a backfill, marked on the event and on the plan. Facts passed
        // with the transition entering done (or on a verified plan) are native. The doneAt
        // default is itself a written fact, so it must be counted before deciding backfill.
        if (plan.Status == "done" && facts.DoneAt is null && plan.DoneAt is null)
            facts.DoneAt = DateTimeOffset.UtcNow; // doneAt defaults to now when a done plan has none
        var backfill = plan.Status == "done" && facts.HasAny;
        var ms = OutcomeToMs(facts, plan.Status);
        await _plans.SetOutcomeAsync(plan.Id, ms.VerifiedBy, ms.VerifiedAt, ms.LandedSha,
            ms.DeployedSha, ms.DeployRunId, ms.DoneAt);
        if (backfill) await _plans.SetFactsBackfilledAsync(plan.Id, true);
        var updated = (await _plans.GetAsync(plan.Id))!;
        var actor = actorSessionId ?? actorType;
        var cleanNote = OneLine(note);
        await _plans.AddHistoryAsync(new HistoryRow
        {
            PlanId = plan.Id,
            FromStatus = plan.Status,
            ToStatus = plan.Status,
            ActorType = actorType,
            ActorSessionId = actorSessionId,
            ActorHarness = actorHarness,
            Command = "outcome",
            Note = cleanNote ?? "outcome facts recorded"
        });
        await _events.AppendAsync(EventTypes.PlanOutcomeRecorded, new
        {
            planId = plan.Id, slug = plan.Slug, name = plan.Name, repositoryId = plan.RepositoryId,
            status = updated.Status, fromStatus = updated.Status, toStatus = updated.Status,
            actor, actorType, actorSessionId, actorHarness, note = cleanNote,
            verifiedBy = updated.VerifiedBy, verifiedAt = updated.VerifiedAt,
            landedSha = updated.LandedSha, deployedSha = updated.DeployedSha,
            deployRunId = updated.DeployRunId, doneAt = updated.DoneAt,
            backfill = backfill ? true : (bool?)null,
            factsBackfilled = updated.FactsBackfilledBool ? true : (bool?)null
        });
        _log.Information("plan outcome recorded {Slug} status={Status} verifiedBy={VerifiedBy} landed={Landed} deployed={Deployed} backfill={Backfill} by {Actor} harness={Harness}",
            plan.Slug, updated.Status, updated.VerifiedBy, updated.LandedSha, updated.DeployedSha,
            backfill, actor, actorHarness);
        return new TransitionOutcome(true, null, Array.Empty<string>(), updated);
    }

    public async Task<TransitionOutcome> RecordOutcomeBySlugAsync(string repositoryId, string slug,
        PlanOutcomeFacts facts, string actorType, string? actorSessionId, string? harness = null,
        string? note = null)
    {
        var plan = await _plans.GetBySlugAsync(repositoryId, slug)
            ?? throw new InvalidOperationException($"plan '{slug}' not found in repository '{repositoryId}'");
        return await RecordOutcomeAsync(plan, facts, actorType, actorSessionId, harness, note);
    }

    private static PlanOutcomeFacts NormalizeOutcome(PlanOutcomeFacts? facts)
    {
        facts ??= new PlanOutcomeFacts();
        return new PlanOutcomeFacts
        {
            VerifiedBy = PlanMetadataValidation.ValidateLength(facts.VerifiedBy, 200, "verifiedBy"),
            VerifiedAt = facts.VerifiedAt,
            LandedSha = PlanMetadataValidation.ValidateSha(facts.LandedSha, "landedSha"),
            DeployedSha = PlanMetadataValidation.ValidateSha(facts.DeployedSha, "deployedSha"),
            DeployRunId = PlanMetadataValidation.ValidateSha(facts.DeployRunId, "deployRunId"),
            DoneAt = facts.DoneAt
        };
    }

    private static string? ValidateOutcomeForStatus(PlanOutcomeFacts facts, string status)
    {
        var doneOnly = facts.LandedSha is not null || facts.DeployedSha is not null
                       || facts.DeployRunId is not null || facts.DoneAt is not null;
        if (doneOnly && status != "done")
            return "landedSha/deployedSha/deployRunId/doneAt apply only to a done plan";
        return null;
    }

    private readonly record struct OutcomeMs(string? VerifiedBy, long? VerifiedAt, string? LandedSha,
        string? DeployedSha, string? DeployRunId, long? DoneAt);

    private static OutcomeMs OutcomeToMs(PlanOutcomeFacts facts, string status)
    {
        var doneFields = status == "done";
        return new OutcomeMs(
            facts.VerifiedBy,
            facts.VerifiedAt?.ToUnixTimeMilliseconds(),
            doneFields ? facts.LandedSha : null,
            doneFields ? facts.DeployedSha : null,
            doneFields ? facts.DeployRunId : null,
            doneFields ? facts.DoneAt?.ToUnixTimeMilliseconds() : null);
    }

    /// <summary>Idempotent startup backfill for the report metadata (plan-report-metadata):
    /// fills empty title from H1 (fallback Name) and empty summary from the authored Summary
    /// header / description / deterministic description fallback. Explicit values stay; no
    /// events/version bumps. userImpact/origin/relationships stay author-supplied.</summary>
    public async Task<int> BackfillMetadataAsync(CancellationToken ct = default)
    {
        var rows = await _plans.ListAsync();
        var filled = 0;
        foreach (var plan in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(plan.Title) && !string.IsNullOrWhiteSpace(plan.Summary)) continue;
            string? markdown = null;
            if (File.Exists(plan.FilePath))
            {
                try
                {
                    markdown = await File.ReadAllTextAsync(plan.FilePath, ct);
                }
                catch (IOException ex)
                {
                    _log.Warning(ex, "plan metadata backfill skipped slug={Slug}: could not read {File}",
                        plan.Slug, plan.FilePath);
                    continue;
                }
                catch (UnauthorizedAccessException ex)
                {
                    _log.Warning(ex, "plan metadata backfill skipped slug={Slug}: cannot read {File}",
                        plan.Slug, plan.FilePath);
                    continue;
                }
            }
            var parsed = markdown is null ? null : PlanDocument.Metadata(markdown);
            var patch = new PlanMetadataPatch();
            if (string.IsNullOrWhiteSpace(plan.Title))
            {
                patch.HasTitle = true;
                patch.Title = parsed?.Title ?? plan.Name;
            }
            if (string.IsNullOrWhiteSpace(plan.Summary))
            {
                string? summary = parsed is { DeclaresSummary: true } ? parsed.Summary : null;
                if (string.IsNullOrWhiteSpace(summary))
                    summary = !string.IsNullOrWhiteSpace(plan.Description)
                        ? plan.Description
                        : (markdown is null ? "" : PlanDescription.Derive(markdown));
                if (!string.IsNullOrWhiteSpace(summary))
                {
                    patch.HasSummary = true;
                    var trimmed = summary!.Trim();
                    patch.Summary = trimmed.Length <= PlanMetadataLimits.SummaryMax
                        ? trimmed
                        : trimmed[..PlanMetadataLimits.SummaryMax];
                }
            }
            if (!patch.HasAny) continue;
            await _plans.UpdateMetadataAsync(plan.Id, patch);
            filled++;
        }
        _log.Information("plan metadata backfill complete filled={Filled} scanned={Scanned}", filled, rows.Count);
        return filled;
    }

    /// <summary>Idempotent startup backfill for rows created before the description column
    /// existed: fills only empty descriptions from the plan file; explicit values stay.</summary>
    public async Task<int> BackfillDescriptionsAsync(CancellationToken ct = default)
    {
        var rows = await _plans.ListAsync();
        var filled = 0;
        foreach (var plan in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrEmpty(plan.Description)) continue;
            if (!File.Exists(plan.FilePath))
            {
                _log.Debug("plan description backfill skipped slug={Slug}: file missing at {File}",
                    plan.Slug, plan.FilePath);
                continue;
            }
            string markdown;
            try
            {
                markdown = await File.ReadAllTextAsync(plan.FilePath, ct);
            }
            catch (IOException ex)
            {
                _log.Warning(ex, "plan description backfill skipped slug={Slug}: could not read {File}",
                    plan.Slug, plan.FilePath);
                continue;
            }
            catch (UnauthorizedAccessException ex)
            {
                _log.Warning(ex, "plan description backfill skipped slug={Slug}: cannot read {File}",
                    plan.Slug, plan.FilePath);
                continue;
            }
            var derived = PlanDescription.Derive(markdown);
            if (derived.Length == 0) continue;
            if (await _plans.SetDescriptionIfEmptyAsync(plan.Id, derived) is not null) filled++;
        }
        _log.Information("plan description backfill complete filled={Filled} scanned={Scanned}", filled, rows.Count);
        return filled;
    }

    // ---- transitions ----

    /// <summary>
    /// Resolves the &lt;file&gt; argument against a repository (slug, then repo-relative path, then
    /// absolute path) and applies the command with attribution. This is the one path the hook
    /// feed and the web UI share: both resolve, attribute, and transition identically.
    /// When the argument resolves to no registered plan but names a real markdown file (or a
    /// direct subdirectory of the plans directory, whose alphabetically-first markdown is the
    /// 00-OVERVIEW convention), the file is adopted first — the registration-gap close: a
    /// drafted plan reaches the lifecycle without a manual registration step. A path that
    /// does not exist, sits outside the plans directory, or is <c>lessons.md</c> still
    /// resolves to nothing.
    /// </summary>
    public async Task<CommandOutcome> ApplyCommandByFileAsync(RepositoryRow repo, PlanCommand command,
        TransitionActor actor, string? note = null)
    {
        // Work commands claim the plan for the calling session, so resolve against that
        // session's repository (the one it is working in) before falling back to the plan's.
        var candidates = await _plans.ResolveFileArgAsync(repo, command.Argument);
        if (candidates.Count == 1)
            return new CommandOutcome(await ApplyCommandAsync(candidates[0], command, actor, note: note), null);
        if (candidates.Count > 1)
            return new CommandOutcome(null,
                $"'{command.Argument}' resolves to {candidates.Count} plans: {string.Join(", ", candidates.Select(c => c.Slug))}");
        if (PlanStateMachine.IsWorkCommand(command.Subcommand) && !string.IsNullOrEmpty(actor.SessionId))
        {
            var sessionRow = await _sessionsOf(actor.SessionId);
            var sessionRepo = sessionRow?.RepositoryId is { } rid ? await _repositories.GetAsync(rid) : null;
            if (sessionRepo is not null && sessionRepo.Id != repo.Id)
            {
                var inSessionRepo = await _plans.ResolveFileArgAsync(sessionRepo, command.Argument);
                if (inSessionRepo.Count == 1)
                    return new CommandOutcome(await ApplyCommandAsync(inSessionRepo[0], command, actor, note: note), null);
                if (inSessionRepo.Count > 1)
                    return new CommandOutcome(null,
                        $"'{command.Argument}' resolves to {inSessionRepo.Count} plans in {sessionRepo.Id}: " +
                        string.Join(", ", inSessionRepo.Select(c => c.Slug)));
            }
        }
        var adopted = await TryAdoptFromFileSystemAsync(repo, command.Argument);
        if (adopted is not null)
        {
            var (plan, adoptionWarnings) = adopted.Value;
            // Adoption carries the adopting session: a work command links it itself inside
            // ApplyCommandAsync; a non-work command links it here so the registration is not
            // left orphaned when a session clearly owns it.
            if (!PlanStateMachine.IsWorkCommand(command.Subcommand)
                && !string.IsNullOrEmpty(actor.SessionId) && plan.SessionExternalId is null)
            {
                await _plans.UpdateMetaAsync(plan.Id, sessionExternalId: actor.SessionId);
                await _events.AppendAsync(EventTypes.PlanSessionLinked,
                    new { planId = plan.Id, slug = plan.Slug, sessionId = actor.SessionId });
            }
            var outcome = await ApplyCommandAsync(plan, command, actor, note: note);
            if (outcome.Ok)
                outcome = outcome with { Warnings = adoptionWarnings.Concat(outcome.Warnings).ToList() };
            return new CommandOutcome(outcome, null);
        }
        return new CommandOutcome(null, $"'{command.Argument}' resolves to no plan in {repo.Id}");
    }

    /// <summary>
    /// The adoption half of the shared resolver: resolve the argument as a file or directory
    /// on disk under the repository's plans directory. An existing markdown file is
    /// registered; an existing direct subdirectory of the plans directory registers its
    /// alphabetically-first markdown (the 00-OVERVIEW convention). <c>lessons.md</c> is never
    /// adopted and anything outside the plans directory or not on disk is left for the
    /// caller's rejection (which records <c>hook.rejected</c> — the visible no-op).
    /// </summary>
    private async Task<(PlanRow Plan, IReadOnlyList<string> Warnings)?> TryAdoptFromFileSystemAsync(
        RepositoryRow repo, string arg)
    {
        if (string.IsNullOrWhiteSpace(arg)) return null;
        var root = Path.GetFullPath(repo.RootPath).TrimEnd('/');
        var plansDir = Path.GetFullPath(Path.Combine(root, repo.PlansDir)).TrimEnd('/');
        string target;
        if (Path.IsPathRooted(arg))
            target = Path.GetFullPath(arg);
        else
        {
            var asRepo = Path.GetFullPath(Path.Combine(root, arg));
            target = asRepo.StartsWith(plansDir + "/", StringComparison.Ordinal)
                ? asRepo
                : Path.GetFullPath(Path.Combine(plansDir, arg));
        }
        if (!target.StartsWith(plansDir + "/", StringComparison.Ordinal)) return null;
        string? file = null;
        if (File.Exists(target) && target.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            file = Path.GetFileName(target) == "lessons.md" ? null : target;
        }
        else if (File.Exists(target + ".md"))
        {
            // The argument names the file stem (the slug convention): "cold-draft" adopts
            // cold-draft.md, the same name the watcher path and the adopt CLI would use.
            file = Path.GetFileName(target + ".md") == "lessons.md" ? null : target + ".md";
        }
        else if (Directory.Exists(target)
                 && string.Equals(Path.GetDirectoryName(target), plansDir, StringComparison.Ordinal))
        {
            // Direct subdirectory of the plans directory: the alphabetically-first markdown
            // that is not lessons.md is the file the aggregator convention would track.
            file = Directory.GetFiles(target, "*.md")
                .Where(f => Path.GetFileName(f) != "lessons.md")
                .OrderBy(f => f, StringComparer.Ordinal)
                .FirstOrDefault();
        }
        if (file is null) return null;
        var name = Path.GetFileNameWithoutExtension(file);
        if (string.IsNullOrWhiteSpace(name)) return null;
        var (plan, warnings, _) = await RegisterExistingAsync(repo, file, name);
        return (plan, warnings);
    }

    private Func<string, Task<AgentHQ.Models.SessionRow?>> _sessionsOf = _ => Task.FromResult<AgentHQ.Models.SessionRow?>(null);

    /// <summary>Wires session lookup for attribution-aware file resolution (set by the host).</summary>
    public void UseSessions(Func<string, Task<AgentHQ.Models.SessionRow?>> lookup) => _sessionsOf = lookup;

    /// <summary>Applies a parsed /plan command to a resolved plan with session attribution.
    /// <paramref name="note"/> is an explicit actor-supplied note (routed commands carry it in
    /// the payload); a command's own reason tail always wins when the command takes a reason.</summary>
    public async Task<TransitionOutcome> ApplyCommandAsync(PlanRow plan, PlanCommand command,
        TransitionActor actor, bool bulk = false, string? note = null)
    {
        var actorSessionId = actor.SessionId;
        var from = PlanStatusCodes.FromCode(plan.Status);
        var sub = command.Subcommand;
        var effectiveNote = command.ReasonTail ?? note;

        if (sub is "block" or "unblock")
            return await ApplyBlockAsync(plan, sub == "block", effectiveNote, actor);

        if (!PlanStateMachine.CanTransition(from, sub))
            return Fail(plan, $"'{sub}' is not a valid command for a plan in '{plan.Status}'.");

        var warnings = new List<string>();
        var repo = (await _repositories.GetAsync(plan.RepositoryId))!;
        string? gitHead = null;
        PlanStatus target = PlanStateMachine.Target(from, sub);

        // Done gate (report-evidence): every transition into done requires non-empty
        // userImpact and origin, evaluated after applying the plan file's declared metadata
        // so a freshly edited header counts even before the watcher observes it.
        if (target == PlanStatus.Done)
        {
            (plan, var gateError) = await PrepareDoneAsync(plan);
            if (gateError is not null) return Fail(plan, gateError);
        }

        // Short-cut entry: verify on implementing/fixing first records → implemented,
        // attributed to the verifying session.
        if (PlanStateMachine.IsShortCutEntry(sub, from))
        {
            // Phase 7 / D2: keep the intermediate row attributed to the verifier, mark it
            // via_shortcut so "the verifier recorded this, not an implementer" is legible from
            // data, and do NOT set implemented_by — the verifier does not become the implementer.
            await RecordTransitionAsync(plan, from, PlanStatus.Implemented, actor.Type, actorSessionId,
                $"verify (short-cut from {from.Code()})", gitHead ??= GitHead(repo), effectiveNote, sodWarning: false,
                viaShortcut: true, harness: actor.Harness, eventType: bulk ? EventTypes.PlanBulkStatusChanged : null,
                bulk: bulk);
            plan = (await _plans.GetAsync(plan.Id))!;
            from = PlanStatus.Implemented;
            target = PlanStatus.Verifying;
            warnings.Add($"short-cut entry: recorded → implemented attributed to verifying session {actorSessionId}");
        }

        // Work commands link the session of record.
        if (PlanStateMachine.IsWorkCommand(sub) && plan.SessionExternalId is null)
        {
            await _plans.UpdateMetaAsync(plan.Id, sessionExternalId: actorSessionId);
            await _events.AppendAsync(EventTypes.PlanSessionLinked, new
            {
                planId = plan.Id, slug = plan.Slug, sessionId = actorSessionId
            });
        }

        // The implement claim gate (collision-guards R1): entering implementing records the
        // implementer's claim (first writer wins) BEFORE the transition, so a refusal never
        // leaves a half-moved plan.
        if (target is PlanStatus.Implementing)
        {
            var gate = await ClaimForWorkAsync(plan, actorSessionId, actor.Type, actor.Harness);
            if (gate is not null) return gate;
        }

        if (sub == "implement")
        {
            var unmet = (await _plans.DependenciesAsync(plan.Id))
                .Where(d => d.Status is not ("verified" or "done"))
                .Select(d => d.Slug).ToList();
            if (unmet.Count > 0)
                warnings.Add("unmet dependencies (soft): " + string.Join(", ", unmet));
        }

        if (sub == "implemented")
        {
            await _plans.SetImplementedByAsync(plan.Id, actorSessionId);
        }

        bool sodWarning = false;
        if (sub == "pass")
        {
            // Separation of duties: the session that claimed implemented may not verify.
            var implementedBy = plan.ImplementedBySessionId;
            if (implementedBy is not null && implementedBy == actorSessionId)
            {
                sodWarning = true;
                warnings.Add($"separation-of-duties: plan was implemented by the same session ({actorSessionId}) claiming verification");
            }
        }

        if (target is PlanStatus.Implementing or PlanStatus.Implemented or PlanStatus.Verified)
            gitHead = GitHead(repo);

        await RecordTransitionAsync(plan, from, target, actor.Type, actorSessionId,
            $"/plan {sub}", gitHead, effectiveNote, sodWarning,
            harness: actor.Harness, eventType: bulk ? EventTypes.PlanBulkStatusChanged : null,
            bulk: bulk);
        plan = (await _plans.GetAsync(plan.Id))!;
        return new TransitionOutcome(true, null, warnings, plan);
    }

    /// <summary>
    /// Manual / fallback path (PATCH /plans/{id}/status). &lt;paramref name="blocked"/&gt; toggles the
    /// orthogonal blocked flag instead of moving the lifecycle; otherwise the same state
    /// machine rules and history rows as commands apply.
    /// </summary>
    public async Task<TransitionOutcome> ApplyManualTransitionAsync(PlanRow plan, PlanStatus? to,
        string actorType, string? actorSessionId, string? command, string? note, bool? blocked = null,
        string? harness = null, string? waitingOn = null, PlanOutcomeFacts? outcome = null,
        bool bulk = false)
    {
        string actorHarness;
        try { actorHarness = HarnessOrDefault(harness); }
        catch (ArgumentException ex) { return Fail(plan, ex.Message); }
        if (blocked is not null)
            return await ApplyBlockAsync(plan, blocked.Value, note,
                new TransitionActor(actorType, actorSessionId, actorHarness), waitingOn);
        if (to is null)
            return Fail(plan, "either status or blocked is required");
        var from = PlanStatusCodes.FromCode(plan.Status);
        var target = to.Value;
        var result = PlanStateMachine.Validate(from, target);
        if (!result.IsAllowed)
            return Fail(plan, result.Error!);
        PlanOutcomeFacts? normalizedOutcome = null;
        if (outcome is { HasAny: true })
        {
            try { normalizedOutcome = NormalizeOutcome(outcome); }
            catch (ArgumentException ex) { return Fail(plan, ex.Message); }
            if (target is not (PlanStatus.Verified or PlanStatus.Done))
                return Fail(plan, "outcome facts only apply when entering verified or done");
            var outcomeError = ValidateOutcomeForStatus(normalizedOutcome, target.Code());
            if (outcomeError is not null) return Fail(plan, outcomeError);
        }
        if (target == PlanStatus.Done)
        {
            (plan, var gateError) = await PrepareDoneAsync(plan);
            if (gateError is not null) return Fail(plan, gateError);
        }

        var repo = (await _repositories.GetAsync(plan.RepositoryId))!;
        string? gitHead = null;
        if (target is PlanStatus.Implementing or PlanStatus.Implemented or PlanStatus.Verified)
            gitHead = GitHead(repo);

        // The manual path enforces the same implement-claim gate as the command path — both
        // arrive here through PlanService, and neither may bypass first-writer-wins.
        if (target is PlanStatus.Implementing)
        {
            var gate = await ClaimForWorkAsync(plan, actorSessionId, actorType, actorHarness);
            if (gate is not null) return gate;
        }

        bool sodWarning = false;
        var warnings = result.Warnings.ToList();
        if (target == PlanStatus.Verified && actorSessionId is not null &&
            actorSessionId == plan.ImplementedBySessionId)
        {
            sodWarning = true;
            warnings.Add("separation-of-duties: verifier is the implementing session");
        }

        var resolvedCommand = command is not null
            ? command
            : PlanStateMachine.CommandFor(from, target) is { } cmd ? $"PATCH:/{cmd}" : "PATCH";
        await RecordTransitionAsync(plan, from, target, actorType, actorSessionId,
            resolvedCommand, gitHead, note, sodWarning, harness: actorHarness, outcome: normalizedOutcome,
            bulk: bulk);
        plan = (await _plans.GetAsync(plan.Id))!;
        return new TransitionOutcome(true, null, warnings, plan);
    }

    /// <summary>Spoke-side manual transition/outcome addressed by slug — the hub routes the
    /// same state-machine path downward for a spoke-owned plan.</summary>
    public async Task<TransitionOutcome> ApplyManualTransitionBySlugAsync(string repositoryId,
        string slug, PlanStatus? to, string actorType, string? actorSessionId, string? command,
        string? note, bool? blocked = null, string? harness = null, string? waitingOn = null,
        PlanOutcomeFacts? outcome = null, bool bulk = false)
    {
        var plan = await _plans.GetBySlugAsync(repositoryId, slug)
            ?? throw new InvalidOperationException($"plan '{slug}' not found in repository '{repositoryId}'");
        return await ApplyManualTransitionAsync(plan, to, actorType, actorSessionId, command, note,
            blocked, harness, waitingOn, outcome, bulk);
    }

    /// <summary>
    /// Audited repair path for an accidentally abandoned row: revives ONLY a row currently in
    /// <c>abandoned</c> to an explicitly allowed lifecycle target. It is not a state-machine
    /// edge — /plan commands, update_plan_status and the browser action table cannot reach
    /// it — and it refuses done/submitted. Actor and a non-empty reason are required; the
    /// move is recorded as history/event command <c>restore_plan</c>.
    /// </summary>
    public async Task<TransitionOutcome> RestoreAbandonedAsync(PlanRow plan, PlanStatus target,
        string actorType, string? actorSessionId, string? note, string? harness = null)
    {
        string actorHarness;
        try { actorHarness = HarnessOrDefault(harness); }
        catch (ArgumentException ex) { return Fail(plan, ex.Message); }
        if (string.IsNullOrWhiteSpace(actorType))
            return Fail(plan, "restore_plan requires an actor");
        if (string.IsNullOrWhiteSpace(note))
            return Fail(plan, "restore_plan requires a reason");
        if (!PlanStatusCodes.AllCodes.Contains(plan.Status))
            return Fail(plan, $"plan has unknown status '{plan.Status}'");
        var from = PlanStatusCodes.FromCode(plan.Status);
        if (from != PlanStatus.Abandoned)
            return Fail(plan, $"plan is {plan.Status}; restore_plan only revives an abandoned plan");
        if (!PlanStateMachine.IsRestorableTarget(target))
            return Fail(plan, $"restore_plan cannot restore to '{target.Code()}'; allowed targets: " +
                string.Join(", ", PlanStateMachine.RestorableTargets.Select(t => t.Code())));

        var repo = await _repositories.GetAsync(plan.RepositoryId);
        if (repo is null) return Fail(plan, $"repository {plan.RepositoryId} is not registered");
        var gitHead = target is PlanStatus.Implementing or PlanStatus.Implemented or PlanStatus.Verified
            ? GitHead(repo) : null;
        await RecordTransitionAsync(plan, from, target, actorType, actorSessionId,
            "restore_plan", gitHead, note, sodWarning: false, harness: actorHarness);
        plan = (await _plans.GetAsync(plan.Id))!;
        _log.Information("restore_plan revived {Slug} {From} → {To} by {Actor} reason={Reason}",
            plan.Slug, from.Code(), target.Code(), actorSessionId ?? actorType, OneLine(note));
        return new TransitionOutcome(true, null, Array.Empty<string>(), plan);
    }

    /// <summary>Spoke-side restore addressed by slug (the hub routes the agent-restore path down).</summary>
    public async Task<TransitionOutcome> RestoreAbandonedBySlugAsync(string repositoryId,
        string slug, PlanStatus target, string actorType, string? actorSessionId, string? note,
        string? harness = null)
    {
        var plan = await _plans.GetBySlugAsync(repositoryId, slug)
            ?? throw new InvalidOperationException($"plan '{slug}' not found in repository '{repositoryId}'");
        return await RestoreAbandonedAsync(plan, target, actorType, actorSessionId, note, harness);
    }

    private async Task<TransitionOutcome> ApplyBlockAsync(PlanRow plan, bool block, string? reason,
        TransitionActor actor, string? waitingOnRaw = null, string? blockNote = null)
    {
        if (block && string.IsNullOrWhiteSpace(reason))
            return Fail(plan, "'block' requires a reason.");
        // Validate waitingOn on BLOCK and UNBLOCK alike: an invalid value is a clear error
        // (it used to be silently ignored on unblock). Unblocking still clears the fields.
        string? waitingOn;
        try { waitingOn = PlanWaitingOn.Normalize(waitingOnRaw); }
        catch (ArgumentException ex) { return Fail(plan, ex.Message); }
        if (!block) waitingOn = null;
        string actorHarness;
        try { actorHarness = actor.HarnessName; }
        catch (ArgumentException ex) { return Fail(plan, ex.Message); }
        if (block == plan.IsBlockedBool)
            return Fail(plan, block ? "Plan is already blocked." : "Plan is not blocked.");
        var cleanReason = OneLine(reason);
        var cleanNote = OneLine(blockNote) ?? cleanReason;
        await _plans.SetBlockedAsync(plan.Id, block, block ? cleanReason : null, waitingOn);
        var actorLabel = actor.SessionId ?? actor.Type;
        if (block)
            await _plans.AddBlockAsync(plan.Id, cleanReason!, actorLabel);
        else
            await _plans.ResolveOpenBlockAsync(plan.Id, cleanReason);
        await _plans.AddHistoryAsync(new HistoryRow
        {
            PlanId = plan.Id,
            FromStatus = plan.Status,
            ToStatus = plan.Status,
            ActorType = actor.Type,
            ActorSessionId = actor.SessionId,
            ActorHarness = actorHarness,
            Command = block ? "block" : "unblock",
            Note = cleanNote,
            At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
        var type = block ? EventTypes.PlanBlocked : EventTypes.PlanUnblocked;
        var updated = (await _plans.GetAsync(plan.Id))!;
        await _events.AppendAsync(type, new
        {
            planId = plan.Id, slug = plan.Slug, name = plan.Name, repositoryId = plan.RepositoryId,
            status = updated.Status, fromStatus = updated.Status, toStatus = updated.Status,
            actor = actorLabel, actorType = actor.Type, actorSessionId = actor.SessionId,
            actorHarness, note = cleanNote, reason = cleanReason,
            blockedReason = updated.BlockedReason, waitingOn = updated.WaitingOn
        });
        _log.Information("plan {Action} {Slug} by {Actor} harness={Harness} note={Note}",
            block ? "blocked" : "unblocked", plan.Slug, actorLabel, actorHarness, cleanReason);
        return new TransitionOutcome(true, null, Array.Empty<string>(), updated);
    }

    private static TransitionOutcome Fail(PlanRow plan, string error) =>
        new(false, error, Array.Empty<string>(), plan);

    /// <summary>Resolves the markdown the done gate and gap detection should read. An explicit
    /// path wins; otherwise the registered file, or — when the registered live path is gone
    /// because the file was moved into <c>done/</c>/<c>archive/</c> before the watcher re-pointed
    /// — the archived copy (<c>done/&lt;basename&gt;</c> then <c>archive/&lt;basename&gt;</c> under
    /// the repository's plans dir). Returns null when none is readable.</summary>
    private async Task<string?> ResolvePlanMarkdownPathAsync(PlanRow plan, string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return File.Exists(explicitPath) ? explicitPath : null;
        if (!string.IsNullOrWhiteSpace(plan.FilePath) && File.Exists(plan.FilePath))
            return plan.FilePath;
        if (string.IsNullOrWhiteSpace(plan.FilePath)) return null;
        var repo = await _repositories.GetAsync(plan.RepositoryId);
        if (repo is null) return null;
        var basename = Path.GetFileName(plan.FilePath);
        if (string.IsNullOrEmpty(basename)) return null;
        var plansDir = Path.Combine(repo.RootPath, repo.PlansDir);
        foreach (var sub in new[] { "done", "archive" })
        {
            var candidate = Path.Combine(plansDir, sub, basename);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>Reports-evidence done preparation: applies the plan document's declared
    /// metadata (header User impact:/Origin:, so a freshly edited header counts before the
    /// watcher runs) and runs the done gate. Returns the refreshed row and null error when
    /// ready; a refusal names the missing field(s). Declared document metadata may already be
    /// persisted; no status move is written. When the file cannot be resolved/read the stored
    /// metadata is used (logged warning).</summary>
    private async Task<(PlanRow Plan, string? Error)> PrepareDoneAsync(PlanRow plan, string? markdownPath = null)
    {
        var updated = plan;
        var path = await ResolvePlanMarkdownPathAsync(plan, markdownPath);
        if (path is null)
        {
            _log.Warning("done gate could not find plan file {File} for slug={Slug} (no archived copy); using stored metadata",
                plan.FilePath, plan.Slug);
        }
        else
        {
            try
            {
                var markdown = await File.ReadAllTextAsync(path);
                (updated, _) = await PlanDocumentMetadataService.ApplyDocumentAsync(
                    _plans, plan, markdown, fillFallbacks: false, _log);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Warning(ex, "done gate could not read plan file {File} for slug={Slug}; using stored metadata",
                    path, plan.Slug);
            }
        }
        return (updated, PlanDoneGate.Validate(updated.UserImpact, updated.Origin));
    }

    /// <summary>Deterministic evidence-gap detection at done time (report-evidence): reads the
    /// plan file's Status Log write-up tokens and the linked-write-up lookup, then records one
    /// idempotent row per gap kind. A genuinely missing/unreadable file skips classification
    /// (logged warning) rather than recording a false writeup-missing gap.</summary>
    private async Task RecordDoneEvidenceGapsAsync(PlanRow plan, string actorType,
        string? actorSessionId, string actorHarness)
    {
        var path = await ResolvePlanMarkdownPathAsync(plan);
        if (path is null)
        {
            _log.Warning("evidence-gap detection skipped for slug={Slug}: plan file {File} and archived copies are missing",
                plan.Slug, plan.FilePath);
            return;
        }
        string markdown;
        try
        {
            markdown = await File.ReadAllTextAsync(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warning(ex, "evidence-gap detection skipped for slug={Slug}: could not read plan file {File}",
                plan.Slug, path);
            return;
        }
        var hasLinked = _hasLinkedWriteup is not null && await _hasLinkedWriteup(plan.Id);
        var gaps = PlanEvidenceGapDetector.Detect(markdown, hasLinked);
        if (gaps.Count == 0) return;
        await _plans.RecordEvidenceGapsAsync(plan.Id, gaps, actorSessionId ?? actorType, actorHarness);
        _log.Information("plan {Slug} recorded evidence gaps at done: {Gaps}",
            plan.Slug, string.Join(", ", gaps.Select(g => g.Kind)));
    }

    internal async Task RecordTransitionAsync(PlanRow plan, PlanStatus from, PlanStatus to,
        string actorType, string? actorSessionId, string? command, string? gitHead,
        string? note, bool sodWarning, bool viaShortcut = false, string? harness = null,
        string? eventType = null, bool bulk = false, PlanOutcomeFacts? outcome = null)
    {
        string actorHarness;
        try { actorHarness = HarnessOrDefault(harness); }
        catch (ArgumentException) { actorHarness = PlanHarness.Local; }
        if (to == PlanStatus.Done)
        {
            // Defense in depth: every path into done runs PrepareDoneAsync first; a path that
            // skips the gate must never write done rather than silently store invalid metadata.
            var gateError = PlanDoneGate.Validate(plan.UserImpact, plan.Origin);
            if (gateError is not null)
                throw new InvalidOperationException($"done gate bypassed: {gateError}");
        }
        var cleanNote = OneLine(note);
        await _plans.SetStatusAsync(plan.Id, to.Code());
        if (to == PlanStatus.Done)
            await _plans.SetFactsBackfilledAsync(plan.Id, false); // native done transition, not a backfill
        if (to is PlanStatus.Verified or PlanStatus.Done)
        {
            var normalized = outcome is { HasAny: true } ? NormalizeOutcome(outcome) : new PlanOutcomeFacts();
            if (to is PlanStatus.Done && normalized.DoneAt is null)
                normalized.DoneAt = DateTimeOffset.UtcNow; // doneAt defaults to now on entering done
            if (normalized.HasAny)
            {
                var ms = OutcomeToMs(normalized, to.Code());
                await _plans.SetOutcomeAsync(plan.Id, ms.VerifiedBy, ms.VerifiedAt, ms.LandedSha,
                    ms.DeployedSha, ms.DeployRunId, ms.DoneAt);
            }
        }
        if (to == PlanStatus.Done)
        {
            // Fresh done transition (including a reopened plan's second done): re-detect gaps
            // rather than carrying stale rows from an earlier done state.
            await _plans.ClearEvidenceGapsAsync(plan.Id);
            await RecordDoneEvidenceGapsAsync(plan, actorType, actorSessionId, actorHarness);
        }
        else if (from == PlanStatus.Done)
        {
            // Reopened: gaps describe the current done state, so leaving done clears them.
            await _plans.ClearEvidenceGapsAsync(plan.Id);
        }
        await _plans.AddHistoryAsync(new HistoryRow
        {
            PlanId = plan.Id,
            FromStatus = from.Code(),
            ToStatus = to.Code(),
            ActorType = actorType,
            ActorSessionId = actorSessionId,
            ActorHarness = actorHarness,
            Command = command,
            GitHead = gitHead,
            Note = cleanNote,
            SeparationOfDutiesWarning = sodWarning ? 1 : 0,
            ViaShortcut = viaShortcut ? 1 : 0,
            At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
        var resolvedEventType = eventType ?? (bulk ? EventTypes.PlanBulkStatusChanged : EventTypes.PlanStatusChanged);
        await _events.AppendAsync(resolvedEventType, new
        {
            planId = plan.Id, slug = plan.Slug, name = plan.Name, repositoryId = plan.RepositoryId,
            fromStatus = from.Code(), toStatus = to.Code(),
            from = from.Code(), to = to.Code(),
            actor = actorSessionId ?? actorType, actorType, actorSessionId, actorHarness, command,
            gitHead, note = cleanNote,
            separationOfDutiesWarning = sodWarning,
            viaShortcut = viaShortcut ? true : (bool?)null,
            bulk = bulk ? true : (bool?)null
        });
        _log.Information("plan transition {Slug} {From} → {To} by {Actor} ({Command}) harness={Harness} bulk={Bulk}",
            plan.Slug, from.Code(), to.Code(), actorSessionId ?? actorType, command, actorHarness, bulk);
    }

    private static string HarnessOrDefault(string? raw) => PlanHarness.NormalizeOrDefault(raw);

    private static string? OneLine(string? note)
    {
        if (string.IsNullOrWhiteSpace(note)) return null;
        var collapsed = System.Text.RegularExpressions.Regex.Replace(note.Trim(), @"\s+", " ");
        return collapsed.Length == 0 ? null : collapsed;
    }

    public static string? GitHead(RepositoryRow repo)
    {
        try
        {
            var psi = new ProcessStartInfo("git", "rev-parse HEAD")
            {
                WorkingDirectory = repo.RootPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi)!;
            var head = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(5000);
            return p.ExitCode == 0 && head.Length == 40 ? head : null;
        }
        catch { return null; }
    }

    public async Task IndexLessonsAsync(RepositoryRow repo)
    {
        var path = Path.Combine(repo.RootPath, repo.PlansDir, "lessons.md");
        if (!File.Exists(path)) return;
        var content = await File.ReadAllTextAsync(path);
        var entries = LessonsParser.Parse(content);
        await _plans.UpsertLessonsAsync(repo.Id, entries, PlanDirWatcher.ContentHash(content));
        _log.Information("lessons indexed: {Count} entries in {Repo}", entries.Count, repo.Id);
    }
}
