using System.Globalization;
using System.Text.Json;
using AgentHQ.Client;
using AgentHQ.Core.Plans;
using AgentHQ.Models;

namespace AgentHQ.Infrastructure.Services;

/// <summary>Snapshot of the fleet rows the hub-read overlay uses for one list/detail request.
/// Loaded once so list and detail apply the same scope/capability/matching/aging rules against
/// the same data; the clock is supplied by <see cref="FleetService.ProjectionNow"/>.</summary>
internal sealed class HubProjectionContext
{
    public IReadOnlyList<RepositoryRow> Repositories { get; }
    public IReadOnlyList<WorkerRow> Workers { get; }
    public IReadOnlyList<SpokeRepoClaim> Claims { get; }
    public IReadOnlyList<WorkerPlanRow> Projections { get; }
    public DateTimeOffset Now { get; }
    public IReadOnlyDictionary<string, RepositoryRow> RepositoriesById { get; }
    public IReadOnlyDictionary<string, WorkerRow> WorkersById { get; }

    public HubProjectionContext(
        IReadOnlyList<RepositoryRow> repositories,
        IReadOnlyList<WorkerRow> workers,
        IReadOnlyList<SpokeRepoClaim> claims,
        IReadOnlyList<WorkerPlanRow> projections,
        DateTimeOffset now)
    {
        Repositories = repositories;
        Workers = workers;
        Claims = claims;
        Projections = projections;
        Now = now;
        RepositoriesById = repositories.GroupBy(r => r.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        WorkersById = workers.GroupBy(w => w.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
    }
}

/// <summary>Hub-side projection overlay (§C.2/§D.3/§D.4/§E.5/§F). Pure read evaluation over
/// already-loaded fleet rows: capability/scope, unique matching, v1 envelope validation, host
/// aging/offline, and comparison. It never writes status/history and never changes filters.</summary>
internal static class HubProjectionRead
{
    private const int FreshTtlSeconds = 600;
    private const int AgedOutSeconds = 86400;
    private const int FutureSkewSeconds = 300;

    public static PlanDerivedView ForHubRow(PlanView row, HubProjectionContext ctx)
    {
        var hubRepo = ctx.RepositoriesById.GetValueOrDefault(row.RepositoryId)
            ?? ctx.Repositories.FirstOrDefault(r =>
                string.Equals(r.RootPath, row.RepositoryId, StringComparison.Ordinal));
        var repoId = hubRepo?.Id ?? row.RepositoryId;
        var matchingClaims = ctx.Claims.Where(c => ClaimMatchesRepository(c, row.RepositoryId, hubRepo))
            .ToList();
        var repoRoot = FirstNonEmpty(
            hubRepo?.RootPath,
            matchingClaims.Select(c => c.RootPath).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)));
        var repoName = FirstNonEmpty(
            RepoNameOfRoot(repoRoot),
            matchingClaims.Select(c => c.RepoName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)),
            InferRepoNameFromCapabilities(row.RepositoryId, ctx));
        var ownerWorkers = matchingClaims.Select(c => c.WorkerId).Distinct(StringComparer.Ordinal).ToList();

        var scope = EvaluateScope(ownerWorkers, row.RepositoryId, repoName, matchingClaims, ctx);
        if (scope.Failure is { } failure)
            return NotProjected(row.Status, failure);

        var candidates = ctx.Projections
            .Where(p => scope.EligibleWorkers.Contains(p.WorkerId, StringComparer.Ordinal))
            .Where(p => CandidateMatchesRepo(p, row.RepositoryId, repoName, matchingClaims, hubRepo))
            .Where(p => ProjectionV1Validator.Parse(p.DerivedProjection).Kind != ProjectionEnvelopeKind.Missing)
            .ToList();
        if (candidates.Count == 0)
            return NotProjected(row.Status, ProjectionAvailability.NoDerivedRow);

        var hubPath = NormalizeRepoRelative(row.FilePath, repoRoot);
        var match = MatchCandidate(row, hubPath, repoRoot, candidates);
        if (match.Ambiguous)
            return NotProjected(row.Status, ProjectionAvailability.AmbiguousMatch);
        if (match.Row is null)
            return NotProjected(row.Status, ProjectionAvailability.NoDerivedRow);

        return EvaluateEnvelope(row.Status, match.Row, match.MatchedBy, ctx);
    }

    public static PlanDerivedView ForSpokeRow(PlanView row, WorkerPlanRow own, HubProjectionContext ctx)
    {
        var hubRepo = ctx.RepositoriesById.GetValueOrDefault(row.RepositoryId);
        var workerClaims = ctx.Claims.Where(c => c.WorkerId == own.WorkerId).ToList();
        var matchingClaims = workerClaims.Where(c =>
                string.Equals(c.RepoId, row.RepositoryId, StringComparison.Ordinal)
                || string.Equals(c.RepoName, row.RepositoryId, StringComparison.Ordinal)
                || (!string.IsNullOrWhiteSpace(c.RepoName)
                    && row.RepositoryId.EndsWith("-" + c.RepoName, StringComparison.Ordinal))
                || (hubRepo is not null && ClaimMatchesRepository(c, row.RepositoryId, hubRepo)))
            .ToList();
        var repoRoot = FirstNonEmpty(
            matchingClaims.Select(c => c.RootPath).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)),
            hubRepo?.RootPath);
        var repoName = FirstNonEmpty(
            matchingClaims.Select(c => c.RepoName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)),
            RepoNameOfRoot(repoRoot),
            InferRepoNameFromCapabilities(row.RepositoryId, ctx));
        var scope = EvaluateScope(new[] { own.WorkerId }, row.RepositoryId, repoName,
            matchingClaims, ctx);
        if (scope.Failure is { } failure)
            return NotProjected(row.Status, failure);

        if (ProjectionV1Validator.Parse(own.DerivedProjection).Kind == ProjectionEnvelopeKind.Missing)
            return NotProjected(row.Status, ProjectionAvailability.NoDerivedRow);

        var matchedBy = MatchedByForOwnRow(row, own, repoRoot);
        return EvaluateEnvelope(row.Status, own, matchedBy, ctx);
    }

    // ---- capability/scope ----

    private sealed record ProjectionCapability(string? SchemaVersion, IReadOnlyList<string> Repositories);

    private sealed record ScopeResult(ProjectionAvailability? Failure, IReadOnlyList<string> EligibleWorkers)
    {
        public static ScopeResult FailureOf(ProjectionAvailability availability) => new(availability, Array.Empty<string>());
        public static ScopeResult InScope(IReadOnlyList<string> workers) => new(null, workers);
    }

    private static ScopeResult EvaluateScope(IReadOnlyList<string> ownerWorkers,
        string repositoryId, string? repoName, IReadOnlyList<SpokeRepoClaim> rowClaims,
        HubProjectionContext ctx)
    {
        if (ownerWorkers.Count > 0)
        {
            var anyCapability = false;
            var anyVersionOne = false;
            var eligible = new List<string>();
            foreach (var workerId in ownerWorkers)
            {
                if (!ctx.WorkersById.TryGetValue(workerId, out var worker)) continue;
                var caps = ProjectionCapabilities(worker);
                if (caps.Count == 0) continue;
                anyCapability = true;
                var versionOne = caps.Where(c => c.SchemaVersion == "1").ToList();
                if (versionOne.Count == 0) continue;
                anyVersionOne = true;
                var names = new List<string>();
                AddName(names, repoName);
                foreach (var c in rowClaims.Where(c => c.WorkerId == workerId)) AddName(names, c.RepoName);
                if (versionOne.Any(c => c.Repositories.Any(r => names.Contains(r, StringComparer.Ordinal))))
                    eligible.Add(workerId);
            }
            if (eligible.Count > 0) return ScopeResult.InScope(eligible);
            if (!anyCapability) return ScopeResult.FailureOf(ProjectionAvailability.CapabilityMissing);
            if (!anyVersionOne) return ScopeResult.FailureOf(ProjectionAvailability.CapabilityVersionMismatch);
            return ScopeResult.FailureOf(ProjectionAvailability.OutOfScope);
        }

        var globalWorkers = ctx.Workers
            .Select(w => (w.Id, Caps: ProjectionCapabilities(w)))
            .Where(x => x.Caps.Count > 0)
            .ToList();
        if (globalWorkers.Count == 0)
            return ScopeResult.FailureOf(ProjectionAvailability.CapabilityMissing);
        var globalAnyVersionOne = globalWorkers.Any(x => x.Caps.Any(c => c.SchemaVersion == "1"));
        if (string.IsNullOrWhiteSpace(repoName))
        {
            // No repository identity to compare against capability.repositories: never guess an
            // in-scope match.
            return globalAnyVersionOne
                ? ScopeResult.FailureOf(ProjectionAvailability.OutOfScope)
                : ScopeResult.FailureOf(ProjectionAvailability.CapabilityVersionMismatch);
        }
        var globalEligible = globalWorkers
            .Where(x => x.Caps.Any(c => c.SchemaVersion == "1"
                && c.Repositories.Contains(repoName, StringComparer.Ordinal)))
            .Select(x => x.Id)
            .ToList();
        if (globalEligible.Count > 0) return ScopeResult.InScope(globalEligible);
        if (globalAnyVersionOne) return ScopeResult.FailureOf(ProjectionAvailability.OutOfScope);
        return ScopeResult.FailureOf(ProjectionAvailability.CapabilityVersionMismatch);
    }

    private static IReadOnlyList<ProjectionCapability> ProjectionCapabilities(WorkerRow worker)
    {
        var result = new List<ProjectionCapability>();
        foreach (var (kind, fields) in WorkerService.ParseCapabilities(worker.Capabilities))
        {
            if (!string.Equals(kind, "plan-projection", StringComparison.Ordinal)) continue;
            string? schema = null;
            if (fields.TryGetProperty("schemaVersion", out var schemaValue)
                && schemaValue.ValueKind == JsonValueKind.String)
                schema = schemaValue.GetString();
            var repositories = new List<string>();
            if (fields.TryGetProperty("repositories", out var repos) && repos.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in repos.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } name)
                        repositories.Add(name);
                }
            }
            result.Add(new ProjectionCapability(schema, repositories));
        }
        return result;
    }

    // ---- identity/path matching ----

    private sealed record CandidateKeys(string Path, IReadOnlyList<string> PlanIds, IReadOnlyList<string> Stems);

    private sealed record CandidateMatch(WorkerPlanRow? Row, string MatchedBy, bool Ambiguous)
    {
        public static CandidateMatch None { get; } = new(null, "", false);
        public static CandidateMatch AmbiguousMatch { get; } = new(null, "", true);
    }

    private static CandidateMatch MatchCandidate(PlanView row, string hubPath, string? repoRoot,
        IReadOnlyList<WorkerPlanRow> candidates)
    {
        var keyed = candidates.Select(p => (Row: p, Keys: CandidateKeysFor(p, repoRoot))).ToList();
        if (!string.IsNullOrEmpty(hubPath))
        {
            var pathHits = keyed.Where(k => !string.IsNullOrEmpty(k.Keys.Path)
                && string.Equals(k.Keys.Path, hubPath, StringComparison.Ordinal)).ToList();
            if (pathHits.Count == 1) return new CandidateMatch(pathHits[0].Row, "path", false);
            if (pathHits.Count > 1) return CandidateMatch.AmbiguousMatch;
        }

        var identities = new HashSet<string>(StringComparer.Ordinal);
        AddName(identities, row.Id);
        AddName(identities, row.Slug);
        var planIdHits = keyed.Where(k => k.Keys.PlanIds.Any(identities.Contains)).ToList();
        if (planIdHits.Count == 1) return new CandidateMatch(planIdHits[0].Row, "plan-id", false);
        if (planIdHits.Count > 1) return CandidateMatch.AmbiguousMatch;

        if (!string.IsNullOrWhiteSpace(row.Slug))
        {
            var slugHits = keyed.Where(k => k.Keys.PlanIds.Contains(row.Slug, StringComparer.Ordinal)
                || k.Keys.Stems.Contains(row.Slug, StringComparer.Ordinal)).ToList();
            if (slugHits.Count == 1) return new CandidateMatch(slugHits[0].Row, "slug", false);
            if (slugHits.Count > 1) return CandidateMatch.AmbiguousMatch;
        }
        return CandidateMatch.None;
    }

    private static string MatchedByForOwnRow(PlanView row, WorkerPlanRow own, string? repoRoot)
    {
        var keys = CandidateKeysFor(own, repoRoot);
        var path = NormalizeRepoRelative(row.FilePath, repoRoot);
        if (!string.IsNullOrEmpty(path) && string.Equals(keys.Path, path, StringComparison.Ordinal))
            return "path";
        var identities = new HashSet<string>(StringComparer.Ordinal);
        AddName(identities, row.Id);
        AddName(identities, row.Slug);
        if (keys.PlanIds.Any(identities.Contains)) return "plan-id";
        if (!string.IsNullOrWhiteSpace(row.Slug)
            && (keys.PlanIds.Contains(row.Slug, StringComparer.Ordinal)
                || keys.Stems.Contains(row.Slug, StringComparer.Ordinal)))
            return "slug";
        return "";
    }

    private static CandidateKeys CandidateKeysFor(WorkerPlanRow row, string? repoRoot)
    {
        var pathSource = row.FilePath;
        var stemSource = row.FilePath;
        var planIds = new List<string>();
        var envelopeKeys = false;
        if (!string.IsNullOrWhiteSpace(row.DerivedProjection))
        {
            try
            {
                using var doc = JsonDocument.Parse(row.DerivedProjection);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("contractVersion", out var version)
                    && version.ValueKind == JsonValueKind.Number
                    && version.TryGetInt32(out var v) && v == 1
                    && root.TryGetProperty("projection", out var projection)
                    && projection.ValueKind == JsonValueKind.Object)
                {
                    envelopeKeys = true;
                    if (projection.TryGetProperty("plan_file", out var file)
                        && file.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(file.GetString()))
                        pathSource = stemSource = file.GetString()!;
                    if (projection.TryGetProperty("plan_id", out var id)
                        && id.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(id.GetString()))
                        planIds.Add(id.GetString()!);
                }
            }
            catch (JsonException ex)
            {
                // Candidate matching falls back to the spoke row's path/id/slug; the envelope
                // itself is classified unknown/projection-error after the unique match.
                Serilog.Log.Debug(ex,
                    "[projection-hub-read] Could not read candidate keys from derived projection for worker plan {PlanId}; falling back to the spoke row path/id/slug identity",
                    row.Id);
                envelopeKeys = false;
            }
        }
        if (!envelopeKeys || planIds.Count == 0)
        {
            AddName(planIds, row.Slug);
            AddName(planIds, row.Id);
        }
        if (string.IsNullOrWhiteSpace(stemSource)) stemSource = row.Slug;
        var path = NormalizeRepoRelative(pathSource, repoRoot);
        var stems = new List<string>();
        var stem = Path.GetFileNameWithoutExtension(path);
        AddName(stems, stem);
        return new CandidateKeys(path, planIds, stems);
    }

    private static bool CandidateMatchesRepo(WorkerPlanRow p, string rowRepoId, string? repoName,
        IReadOnlyList<SpokeRepoClaim> rowClaims, RepositoryRow? hubRepo)
    {
        if (string.Equals(p.RepositoryId, rowRepoId, StringComparison.Ordinal)) return true;
        foreach (var c in rowClaims.Where(c => c.WorkerId == p.WorkerId))
        {
            if (string.Equals(p.RepositoryId, c.RepoId, StringComparison.Ordinal)) return true;
            if (!string.IsNullOrWhiteSpace(c.RepoName)
                && p.RepositoryId.EndsWith("-" + c.RepoName, StringComparison.Ordinal)) return true;
        }
        if (!string.IsNullOrWhiteSpace(repoName)
            && (string.Equals(p.RepositoryId, repoName, StringComparison.Ordinal)
                || p.RepositoryId.EndsWith("-" + repoName, StringComparison.Ordinal)))
            return true;
        return hubRepo is not null
            && string.Equals(p.RepositoryId, hubRepo.Id, StringComparison.Ordinal);
    }

    private static bool ClaimMatchesRepository(SpokeRepoClaim claim, string repositoryId,
        RepositoryRow? hubRepo)
    {
        if (string.Equals(claim.RepoId, repositoryId, StringComparison.Ordinal)) return true;
        if (string.Equals(claim.RepoName, repositoryId, StringComparison.Ordinal)) return true;
        if (string.Equals(claim.RootPath, repositoryId, StringComparison.Ordinal)) return true;
        if (Path.IsPathRooted(repositoryId)
            && string.Equals(claim.RepoId, PlanSlug.ForRootPath(repositoryId), StringComparison.Ordinal))
            return true;
        if (hubRepo is null) return false;
        if (string.Equals(claim.RepoId, hubRepo.Id, StringComparison.Ordinal)) return true;
        if (string.Equals(claim.RepoName, RepoNameOfRoot(hubRepo.RootPath), StringComparison.Ordinal)) return true;
        return !string.IsNullOrWhiteSpace(claim.RootPath)
            && string.Equals(claim.RootPath, hubRepo.RootPath, StringComparison.Ordinal);
    }

    private static string? InferRepoNameFromCapabilities(string repositoryId, HubProjectionContext ctx)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var worker in ctx.Workers)
        foreach (var cap in ProjectionCapabilities(worker))
        foreach (var repo in cap.Repositories)
        {
            if (string.Equals(repositoryId, repo, StringComparison.Ordinal)
                || repositoryId.EndsWith("-" + repo, StringComparison.Ordinal))
                names.Add(repo);
        }
        return names.Count == 1 ? names.First() : null;
    }

    private static string NormalizeRepoRelative(string? path, string? repoRoot)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var value = path.Trim();
        if (Path.IsPathRooted(value))
        {
            if (string.IsNullOrWhiteSpace(repoRoot))
                return NormalizeSlashes(value);
            var root = Path.GetFullPath(repoRoot);
            var full = Path.GetFullPath(value);
            var relative = Path.GetRelativePath(root, full);
            if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || Path.IsPathRooted(relative))
                return NormalizeSlashes(value);
            value = relative;
        }
        return NormalizeSlashes(value);
    }

    private static string NormalizeSlashes(string value)
    {
        value = value.Replace('\\', '/');
        while (value.StartsWith("./", StringComparison.Ordinal)) value = value[2..];
        value = value.TrimStart('/');
        while (value.Contains("//", StringComparison.Ordinal))
            value = value.Replace("//", "/", StringComparison.Ordinal);
        return value;
    }

    private static string? RepoNameOfRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return null;
        var trimmed = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private static void AddName(List<string> names, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !names.Contains(value, StringComparer.Ordinal))
            names.Add(value);
    }

    private static void AddName(HashSet<string> names, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) names.Add(value);
    }

    // ---- envelope/aging/comparison ----

    private static PlanDerivedView EvaluateEnvelope(string storedStatus, WorkerPlanRow matched,
        string matchedBy, HubProjectionContext ctx)
    {
        var parsed = ProjectionV1Validator.Parse(matched.DerivedProjection);
        if (parsed.Kind == ProjectionEnvelopeKind.ContractMismatch)
            return NotProjected(storedStatus, ProjectionAvailability.ContractMismatch);
        if (parsed.Kind != ProjectionEnvelopeKind.Valid || parsed.Projection is null || parsed.RawProjection is null)
        {
            var result = PlanProjectionComparison.Compare(storedStatus, "unknown", null,
                ProjectionAvailability.InScope, "projection-error");
            return Build(storedStatus, "unknown", null, result, "", null);
        }

        var projection = parsed.Projection;
        var raw = parsed.RawProjection;
        if (!DateTimeOffset.TryParse(projection.At, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
        {
            var result = PlanProjectionComparison.Compare(storedStatus, "unknown", projection,
                ProjectionAvailability.InScope, "projection-unknown");
            return Build(storedStatus, "unknown", raw, result, matchedBy, null);
        }

        var skew = at - ctx.Now;
        if (skew > TimeSpan.FromSeconds(FutureSkewSeconds))
        {
            var result = PlanProjectionComparison.Compare(storedStatus, "unknown", projection,
                ProjectionAvailability.InScope, "projection-unknown");
            return Build(storedStatus, "unknown", raw, result, matchedBy, 0);
        }

        var ageSeconds = Math.Max(0, (long)Math.Floor((ctx.Now - at).TotalSeconds));
        var engineUnknown = PlanProjectionComparison.UnknownTrigger(projection);
        if (engineUnknown is not null)
        {
            var result = PlanProjectionComparison.Compare(storedStatus, "unknown", projection,
                ProjectionAvailability.InScope, engineUnknown);
            return Build(storedStatus, "unknown", raw, result, matchedBy, ageSeconds);
        }

        if (ageSeconds > AgedOutSeconds)
        {
            var result = PlanProjectionComparison.Compare(storedStatus, "unknown", projection,
                ProjectionAvailability.InScope, "aged-out");
            return Build(storedStatus, "unknown", raw, result, matchedBy, ageSeconds);
        }

        var worker = ctx.WorkersById.GetValueOrDefault(matched.WorkerId);
        if (!IsOnline(worker, ctx.Now))
        {
            var result = PlanProjectionComparison.Compare(storedStatus, "stale", projection,
                ProjectionAvailability.InScope, "worker-offline");
            return Build(storedStatus, "stale", raw, result, matchedBy, ageSeconds);
        }

        if (ageSeconds > FreshTtlSeconds)
        {
            var result = PlanProjectionComparison.Compare(storedStatus, "stale", projection,
                ProjectionAvailability.InScope, "fresh-ttl-expired");
            return Build(storedStatus, "stale", raw, result, matchedBy, ageSeconds);
        }

        if (string.Equals(projection.Freshness, "stale", StringComparison.Ordinal))
        {
            var reason = StaleReason(projection.Error);
            var result = PlanProjectionComparison.Compare(storedStatus, "stale", projection,
                ProjectionAvailability.InScope, reason);
            return Build(storedStatus, "stale", raw, result, matchedBy, ageSeconds);
        }

        var freshResult = PlanProjectionComparison.Compare(storedStatus, "fresh", projection,
            ProjectionAvailability.InScope);
        return Build(storedStatus, "fresh", raw, freshResult, matchedBy, ageSeconds);
    }

    private static bool IsOnline(WorkerRow? worker, DateTimeOffset now)
    {
        if (worker?.LastHeartbeatAt is not { } heartbeat) return false;
        return now - DateTimeOffset.FromUnixTimeMilliseconds(heartbeat) < AgentHqContract.OfflineAfter;
    }

    private static string StaleReason(string error)
    {
        if (string.Equals(error, "startup-refresh-pending", StringComparison.Ordinal))
            return "startup-refresh-pending";
        if (error.StartsWith("last-run-failed", StringComparison.Ordinal)) return "last-run-failed";
        if (error.StartsWith("branch-fetch-failed", StringComparison.Ordinal)) return "branch-fetch-failed";
        if (error.StartsWith("branch-fetch-not-enabled", StringComparison.Ordinal)) return "branch-fetch-not-enabled";
        if (string.Equals(error, "no-fetch", StringComparison.Ordinal)) return "no-fetch";
        if (error.StartsWith("fetch-failed", StringComparison.Ordinal)) return "fetch-failed";
        if (string.Equals(error, "fetch-no-remote", StringComparison.Ordinal)) return "fetch-no-remote";
        if (string.Equals(error, "engine-head-not-main", StringComparison.Ordinal)) return "engine-head-not-main";
        return "engine-stale";
    }

    private static PlanDerivedView NotProjected(string storedStatus, ProjectionAvailability availability)
    {
        var result = PlanProjectionComparison.Compare(storedStatus, "unknown", null,
            availability);
        return new PlanDerivedView
        {
            ContractVersion = 1,
            Freshness = "unknown",
            Projection = null,
            Comparison = result.Comparison,
            MatchesStored = null,
            Reason = result.Reason,
            StoredStatus = storedStatus,
            MappedStatus = null,
            MatchedBy = "",
            AgeSeconds = null
        };
    }

    private static PlanDerivedView Build(string storedStatus, string freshness, JsonElement? raw,
        PlanComparisonResult result, string matchedBy, long? ageSeconds) => new()
    {
        ContractVersion = 1,
        Freshness = freshness,
        Projection = raw,
        Comparison = result.Comparison,
        MatchesStored = result.MatchesStored,
        Reason = result.Reason,
        StoredStatus = storedStatus,
        MappedStatus = result.MappedStatus,
        MatchedBy = matchedBy,
        AgeSeconds = ageSeconds
    };
}
