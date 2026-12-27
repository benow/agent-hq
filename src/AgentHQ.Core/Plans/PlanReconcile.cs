using System.Text;

namespace AgentHQ.Core.Plans;

/// <summary>
/// Ledger reconciliation (plan-ledger-reconcile): pure rules + deterministic planner. No file,
/// database or process access lives here — the Infrastructure service feeds it `origin/main`
/// tree paths and outstanding-work items and applies its ordered actions through PlanService.
/// </summary>
public sealed record OutstandingItem(string SourcePath, string Slug, long Priority, string Status);

public static class ReconcilePaths
{
    /// <summary>Separator normalization: '\' → '/', trim leading "./", trim trailing "/".</summary>
    public static string Normalize(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        var p = path.Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal)) p = p[2..];
        return p.TrimEnd('/');
    }

    public static string NormalizePlansDir(string? plansDir)
    {
        var p = Normalize(plansDir);
        return p.Length == 0 ? "docs/plans" : p;
    }

    public static bool IsUnderDir(string repoRelativePath, string dir)
    {
        var p = Normalize(repoRelativePath);
        var d = Normalize(dir);
        return p.StartsWith(d + "/", StringComparison.Ordinal);
    }

    public static string RelativeToDir(string repoRelativePath, string dir)
    {
        var p = Normalize(repoRelativePath);
        var d = Normalize(dir);
        return p.StartsWith(d + "/", StringComparison.Ordinal) ? p[(d.Length + 1)..] : p;
    }

    public static string Basename(string? path)
    {
        var p = Normalize(path);
        var slash = p.LastIndexOf('/');
        return slash < 0 ? p : p[(slash + 1)..];
    }

    /// <summary>Filename stem: basename without a trailing ".md" (case-insensitive).</summary>
    public static string Stem(string? path)
    {
        var name = Basename(path);
        return name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? name[..^3] : name;
    }

    public static bool IsLessonsFile(string? path) =>
        string.Equals(Basename(path), "lessons.md", StringComparison.OrdinalIgnoreCase);

    /// <summary>Finished = the resolved path sits in a directory segment `done` or `archive`
    /// directly below the plans directory (not the filename; case-insensitive).</summary>
    public static bool IsFinishedPath(string? repoRelativePath, string plansDir)
    {
        if (repoRelativePath is null || !IsUnderDir(repoRelativePath, plansDir)) return false;
        var rel = RelativeToDir(repoRelativePath, plansDir);
        var segments = rel.Split('/');
        if (segments.Length < 2) return false;
        return segments[0].Equals("done", StringComparison.OrdinalIgnoreCase)
               || segments[0].Equals("archive", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsDonePath(string? repoRelativePath, string plansDir)
    {
        if (repoRelativePath is null || !IsUnderDir(repoRelativePath, plansDir)) return false;
        var rel = RelativeToDir(repoRelativePath, plansDir);
        var segments = rel.Split('/');
        return segments.Length >= 2 && segments[0].Equals("done", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when <paramref name="slug"/> is another slug plus "-&lt;digits&gt;"
    /// (foo-2 is a suffixed duplicate of foo; foo is a base slug).</summary>
    public static bool IsSuffixedSlugOf(string slug, string other)
    {
        if (slug.Length <= other.Length + 1) return false;
        if (!slug.StartsWith(other + "-", StringComparison.Ordinal)) return false;
        for (var i = other.Length + 1; i < slug.Length; i++)
            if (!char.IsAsciiDigit(slug[i])) return false;
        return true;
    }
}

/// <summary>Strict front-matter parser for docs/outstanding-work items (Decision 6).</summary>
public static class OutstandingWorkParser
{
    public static bool PriorityValue(string? priority, out long value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(priority)) return false;
        switch (priority.Trim().ToUpperInvariant())
        {
            case "P0": value = 300; return true;
            case "P1": value = 200; return true;
            case "P2": value = 100; return true;
            default: return false;
        }
    }

    public static string? PriorityLabel(long value) => value switch
    {
        300 => "P0",
        200 => "P1",
        100 => "P2",
        _ => null
    };

    public static bool TryParse(string sourcePath, string markdown, out OutstandingItem? item,
        out string? warning)
    {
        item = null;
        warning = null;
        if (string.IsNullOrEmpty(markdown)) return false;
        if (markdown[0] == '\uFEFF') markdown = markdown[1..];
        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---") return false;
        var end = -1;
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].Trim() == "---") { end = i; break; }
        }
        if (end < 0)
        {
            warning = $"{sourcePath}: unterminated front matter";
            return false;
        }

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < end; i++)
        {
            var line = lines[i];
            var colon = line.IndexOf(':');
            if (colon < 0) continue;
            var key = line[..colon].Trim().ToLowerInvariant();
            if (key.Length == 0) continue;
            var value = StripInlineComment(line[(colon + 1)..]).Trim();
            value = StripOneQuotePair(value).Trim();
            if (!fields.ContainsKey(key)) fields[key] = value; // first occurrence wins
        }

        fields.TryGetValue("status", out var statusRaw);
        var statusText = (statusRaw ?? "").Trim();
        if (statusText.Length == 0 || statusText.Equals("open", StringComparison.OrdinalIgnoreCase))
        {
            // open
        }
        else if (statusText.Equals("closed", StringComparison.OrdinalIgnoreCase))
        {
            return false; // closed items are skipped silently
        }
        else
        {
            warning = $"{sourcePath}: unsupported status '{statusRaw}' (expected open or closed); item skipped";
            return false;
        }

        fields.TryGetValue("priority", out var priorityRaw);
        if (!PriorityValue(priorityRaw, out var priorityValue))
        {
            warning = $"{sourcePath}: unsupported priority '{priorityRaw ?? ""}' (expected P0, P1 or P2); item skipped";
            return false;
        }

        fields.TryGetValue("slug", out var slugRaw);
        var slug = (slugRaw ?? "").Trim().Replace('/', '-');
        if (slug.Length == 0) slug = ReconcilePaths.Stem(sourcePath);
        item = new OutstandingItem(sourcePath, slug.ToLowerInvariant(), priorityValue, "open");
        return true;
    }

    private static string StripInlineComment(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '#') continue;
            if (i == 0 || char.IsWhiteSpace(value[i - 1])) return value[..i];
        }
        return value;
    }

    private static string StripOneQuotePair(string value)
    {
        if (value.Length >= 2
            && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            return value[1..^1];
        return value;
    }
}

public sealed record ReconcileRowInput(
    string Id,
    string Slug,
    string Name,
    string Status,
    long Priority,
    string RepoRelativePath,
    string ContentHash,
    long CreatedAt,
    string RegisteredStem);

public sealed record ReconcileRepoInput(
    string RepositoryId,
    bool RootExists,
    string? OriginMainSha,
    string PlansDir,
    IReadOnlyList<string> PlanTreePaths,
    IReadOnlyList<OutstandingItem> OutstandingItems,
    string? SkipReason,
    IReadOnlyList<ReconcileRowInput> Rows,
    /// <summary>Repo-relative paths under the plans directory that exist in the working tree.
    /// Null means "same as the origin/main tree" (planner-only convenience).</summary>
    IReadOnlyList<string>? LocalPlanPaths = null);

public enum ReconcileClassification
{
    Consistent,
    ShouldBeDone,
    Duplicate,
    StaleNoFile,
    RealOutstanding,
    NeedsReview,
    Skipped
}

public enum ReconcileActionKind
{
    None,
    Abandon,
    MarkDone,
    Repoint,
    SetPriority
}

public sealed record ReconcileAction(
    string RowId,
    string RepositoryId,
    ReconcileActionKind Kind,
    string? NewFilePath,
    long Priority,
    string Reason,
    string? MatchedOutstanding = null,
    // Duplicate abandons: the canonical successor the duplicate is superseded by (R3: an
    // abandon sweep marks the superseded plan with its successor). Null for stale-no-file
    // abandons, where no successor is identifiable.
    string? SuccessorRowId = null);

public sealed record ReconcileRowResult(
    string RowId,
    string RepositoryId,
    string Slug,
    string Status,
    ReconcileClassification Classification,
    ReconcileActionKind Action,
    string? Target,
    long Priority,
    string Reason,
    string ActionLabel,
    bool SetsPriority,
    string? PriorityReason = null)
{
    public static string ClassificationLabel(ReconcileClassification c) => c switch
    {
        ReconcileClassification.Consistent => "consistent",
        ReconcileClassification.ShouldBeDone => "should-be-done",
        ReconcileClassification.Duplicate => "duplicate",
        ReconcileClassification.StaleNoFile => "stale-no-file",
        ReconcileClassification.RealOutstanding => "real-outstanding",
        ReconcileClassification.NeedsReview => "needs-review",
        ReconcileClassification.Skipped => "skipped",
        _ => c.ToString()
    };
}

public sealed record ReconcileRepoHeader(
    string RepositoryId,
    string? OriginMainSha,
    int RowCount,
    string? SkipReason);

public sealed record ReconcileCounts(
    int Total,
    int Consistent,
    int ShouldBeDone,
    int Duplicate,
    int StaleNoFile,
    int RealOutstanding,
    int NeedsReview,
    int Skipped,
    int Actions);

public sealed record ReconcilePlan(
    IReadOnlyList<ReconcileRowResult> Rows,
    IReadOnlyList<ReconcileAction> Actions,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<ReconcileRepoHeader> RepoHeaders,
    ReconcileCounts Counts);

public static class PlanReconcilePlanner
{
    private static readonly HashSet<string> ActiveStatuses = new(StringComparer.Ordinal)
    {
        PlanStatus.Implementing.Code(), PlanStatus.Implemented.Code(),
        PlanStatus.Verifying.Code(), PlanStatus.Fixing.Code(),
        PlanStatus.Verified.Code()
    };

    private static readonly HashSet<string> InactiveBeforeDone = new(StringComparer.Ordinal)
    {
        PlanStatus.Submitted.Code(), PlanStatus.Refining.Code(),
        PlanStatus.InReview.Code(), PlanStatus.Deferred.Code()
    };

    private static readonly HashSet<string> KnownCodes =
        new(PlanStatusCodes.AllCodes, StringComparer.Ordinal);

    private sealed record RowResolution(
        int KindRank, string? Target, string Reason, bool Outside)
    {
        public const int Exact = 3, Moved = 2, Ambiguous = 1, Missing = 0;
    }

    private sealed class WorkingRow
    {
        public required ReconcileRowInput Input { get; init; }
        public required RowResolution Resolution { get; init; }
        public ReconcileClassification Classification { get; set; }
        public ReconcileActionKind Action { get; set; }
        public string? NewFilePath { get; set; }
        public string? Target { get; set; }
        public long Priority { get; set; }
        public string Reason { get; set; } = "";
        public string? PriorityReason { get; set; }
        public string? MatchedOutstanding { get; set; }
        public string? SuccessorRowId { get; set; }
        public bool SetsPriority { get; set; }
        public bool IsCanonical { get; set; }
        public bool SkipPriority { get; set; }
    }

    public static ReconcilePlan Plan(IReadOnlyList<ReconcileRepoInput> repos)
    {
        var results = new List<ReconcileRowResult>();
        var actions = new List<ReconcileAction>();
        var warnings = new List<string>();
        var headers = new List<ReconcileRepoHeader>();

        foreach (var repo in repos.OrderBy(r => r.RepositoryId, StringComparer.Ordinal))
        {
            var rowCount = repo.Rows.Count;
            if (repo.SkipReason is not null || !repo.RootExists)
            {
                var skipReason = repo.SkipReason ?? "root missing";
                headers.Add(new ReconcileRepoHeader(repo.RepositoryId, null, rowCount, skipReason));
                warnings.Add($"repository {repo.RepositoryId} skipped: {skipReason}; rows left untouched");
                foreach (var row in repo.Rows)
                    results.Add(Row(row, repo, ReconcileClassification.Skipped,
                        ReconcileActionKind.None, null, row.Priority, skipReason, "none", false));
                continue;
            }

            headers.Add(new ReconcileRepoHeader(repo.RepositoryId, repo.OriginMainSha, rowCount, null));
            PlanRepository(repo, results, actions, warnings);
        }

        var sortedRows = results
            .OrderBy(r => r.RepositoryId, StringComparer.Ordinal)
            .ThenBy(r => r.Slug, StringComparer.Ordinal)
            .ThenBy(r => r.RowId, StringComparer.Ordinal)
            .ToList();

        var counts = new ReconcileCounts(
            Total: sortedRows.Count,
            Consistent: sortedRows.Count(r => r.Classification == ReconcileClassification.Consistent),
            ShouldBeDone: sortedRows.Count(r => r.Classification == ReconcileClassification.ShouldBeDone),
            Duplicate: sortedRows.Count(r => r.Classification == ReconcileClassification.Duplicate),
            StaleNoFile: sortedRows.Count(r => r.Classification == ReconcileClassification.StaleNoFile),
            RealOutstanding: sortedRows.Count(r => r.Classification == ReconcileClassification.RealOutstanding),
            NeedsReview: sortedRows.Count(r => r.Classification == ReconcileClassification.NeedsReview),
            Skipped: sortedRows.Count(r => r.Classification == ReconcileClassification.Skipped),
            Actions: actions.Count);

        return new ReconcilePlan(sortedRows, actions, warnings, headers, counts);
    }

    private static ReconcileRowResult Row(
        ReconcileRowInput row, ReconcileRepoInput repo, ReconcileClassification classification,
        ReconcileActionKind action, string? target, long priority, string reason,
        string actionLabel, bool setsPriority, string? priorityReason = null) =>
        new(row.Id, repo.RepositoryId, row.Slug, row.Status, classification, action, target,
            priority, reason, actionLabel, setsPriority, priorityReason);

    private static void PlanRepository(ReconcileRepoInput repo, List<ReconcileRowResult> results,
        List<ReconcileAction> actions, List<string> warnings)
    {
        var plansDir = ReconcilePaths.NormalizePlansDir(repo.PlansDir);
        var tree = repo.PlanTreePaths
            .Select(ReconcilePaths.Normalize)
            .Where(p => p.Length > 0 && !ReconcilePaths.IsLessonsFile(p))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
        var treeSet = new HashSet<string>(tree, StringComparer.Ordinal);
        var localSet = new HashSet<string>(
            (repo.LocalPlanPaths ?? repo.PlanTreePaths).Select(ReconcilePaths.Normalize),
            StringComparer.Ordinal);

        // Resolve every row against the origin/main tree.
        var working = repo.Rows.Select(r => new WorkingRow
        {
            Input = r,
            Resolution = Resolve(r, plansDir, tree, treeSet)
        }).ToList();

        var abandoned = working.Where(w => w.Input.Status == PlanStatus.Abandoned.Code()).ToList();
        foreach (var w in abandoned)
        {
            w.Classification = ReconcileClassification.Consistent;
            w.Action = ReconcileActionKind.None;
            w.Target = w.Resolution.Target;
            w.Priority = w.Input.Priority;
            w.Reason = "already abandoned";
            w.SkipPriority = true;
        }

        var live = working.Where(w => w.Input.Status != PlanStatus.Abandoned.Code()).ToList();
        // Rows outside the plans directory are never clustered: a possibly mis-registered
        // path is reported needs-review and left untouched rather than abandoned as a duplicate.
        var outsideRows = live.Where(w => w.Resolution.Outside).ToList();
        foreach (var w in outsideRows)
        {
            w.Classification = ReconcileClassification.NeedsReview;
            w.Action = ReconcileActionKind.None;
            w.Target = null;
            w.Priority = w.Input.Priority;
            w.Reason = "path outside plans dir";
            w.SkipPriority = true;
        }
        var clusters = Cluster(live.Where(w => !w.Resolution.Outside).ToList());
        var repoActions = new List<ReconcileAction>();

        foreach (var cluster in clusters.OrderBy(
                     c => c.Select(m => m.Input.Id).OrderBy(x => x, StringComparer.Ordinal).First(),
                     StringComparer.Ordinal))
        {
            var members = cluster.OrderBy(m => m.Input.Id, StringComparer.Ordinal).ToList();
            var canonical = ChooseCanonical(members);
            canonical.IsCanonical = true;
            var destination = Destination(members, canonical, plansDir);

            if (members.Count > 1 && members.Any(m => ActiveStatuses.Contains(m.Input.Status)))
            {
                foreach (var m in members)
                {
                    m.Classification = ReconcileClassification.NeedsReview;
                    m.Action = ReconcileActionKind.None;
                    m.Target = m.Resolution.Target;
                    m.Priority = m.Input.Priority;
                    m.Reason = "active row in duplicate cluster";
                }
            }
            else if (canonical.Resolution.KindRank == RowResolution.Ambiguous)
            {
                foreach (var m in members)
                {
                    m.Classification = ReconcileClassification.NeedsReview;
                    m.Action = ReconcileActionKind.None;
                    m.Target = m.Resolution.Target;
                    m.Priority = m.Input.Priority;
                    m.Reason = "ambiguous plan file on origin/main";
                }
            }
            else
            {
                ClassifyCanonical(repo, canonical, destination, plansDir, localSet, warnings);
                foreach (var m in members.Where(m => !ReferenceEquals(m, canonical)))
                {
                    m.Classification = ReconcileClassification.Duplicate;
                    m.Action = ReconcileActionKind.Abandon;
                    m.Target = m.Resolution.Target;
                    m.Priority = m.Input.Priority;
                    m.Reason = $"reconcile: duplicate of {canonical.Input.Slug}";
                    m.SuccessorRowId = canonical.Input.Id;
                    m.SkipPriority = true;
                }
            }

            // Priority applies to the canonical row of every cluster whose final status is not abandoned.
            ComputePriority(canonical, destination, repo.OutstandingItems, warnings);
            if (canonical.Classification == ReconcileClassification.NeedsReview &&
                canonical.Input.Status != PlanStatus.Abandoned.Code())
            {
                // needs-review canonical rows still receive priority (Decision 6), except when
                // the priority write was suppressed as part of an abandoned final status.
            }
        }

        // Row results + ordered actions per repository:
        // duplicate abandons → stale-no-file abandons → should-be-done → priority.
        var ordered = working.ToList();
        foreach (var w in ordered)
        {
            var label = ActionLabel(w);
            results.Add(Row(w.Input, repo, w.Classification, w.Action, w.Target, w.Priority,
                w.Reason, label, w.SetsPriority, w.PriorityReason));
        }

        var duplicates = ordered
            .Where(w => w.Classification == ReconcileClassification.Duplicate)
            .OrderBy(w => w.Input.Slug, StringComparer.Ordinal)
            .ThenBy(w => w.Input.Id, StringComparer.Ordinal);
        foreach (var w in duplicates)
            repoActions.Add(new ReconcileAction(w.Input.Id, repo.RepositoryId,
                ReconcileActionKind.Abandon, null, 0, w.Reason,
                SuccessorRowId: w.SuccessorRowId));

        var stale = ordered
            .Where(w => w.Classification == ReconcileClassification.StaleNoFile
                        && w.Action == ReconcileActionKind.Abandon)
            .OrderBy(w => w.Input.Slug, StringComparer.Ordinal)
            .ThenBy(w => w.Input.Id, StringComparer.Ordinal);
        foreach (var w in stale)
            repoActions.Add(new ReconcileAction(w.Input.Id, repo.RepositoryId,
                ReconcileActionKind.Abandon, null, 0, w.Reason));

        var corrections = ordered
            .Where(w => w.Classification == ReconcileClassification.ShouldBeDone
                        && w.Action is ReconcileActionKind.MarkDone or ReconcileActionKind.Repoint)
            .OrderBy(w => w.Input.Slug, StringComparer.Ordinal)
            .ThenBy(w => w.Input.Id, StringComparer.Ordinal);
        foreach (var w in corrections)
            repoActions.Add(new ReconcileAction(w.Input.Id, repo.RepositoryId, w.Action,
                w.NewFilePath, 0, w.Reason));

        var priorities = ordered
            .Where(w => w.SetsPriority)
            .OrderBy(w => w.Input.Slug, StringComparer.Ordinal)
            .ThenBy(w => w.Input.Id, StringComparer.Ordinal);
        foreach (var w in priorities)
            repoActions.Add(new ReconcileAction(w.Input.Id, repo.RepositoryId,
                ReconcileActionKind.SetPriority, null, w.Priority,
                w.PriorityReason ?? w.Reason, w.MatchedOutstanding));

        actions.AddRange(repoActions);
    }

    private static RowResolution Resolve(ReconcileRowInput row, string plansDir,
        IReadOnlyList<string> tree, HashSet<string> treeSet)
    {
        var path = ReconcilePaths.Normalize(row.RepoRelativePath);
        if (!ReconcilePaths.IsUnderDir(path, plansDir))
            return new RowResolution(RowResolution.Missing, null, "path outside plans dir", Outside: true);
        if (treeSet.Contains(path))
            return new RowResolution(RowResolution.Exact, path, "", Outside: false);
        var basename = ReconcilePaths.Basename(path);
        var matches = tree.Where(t => string.Equals(ReconcilePaths.Basename(t), basename,
            StringComparison.Ordinal)).ToList();
        if (matches.Count == 1)
            return new RowResolution(RowResolution.Moved, matches[0], "", Outside: false);
        if (matches.Count > 1)
            return new RowResolution(RowResolution.Ambiguous, null, "", Outside: false);
        return new RowResolution(RowResolution.Missing, null, "", Outside: false);
    }

    private static List<List<WorkingRow>> Cluster(List<WorkingRow> rows)
    {
        var parent = Enumerable.Range(0, rows.Count).ToArray();
        int Find(int i)
        {
            while (parent[i] != i) { parent[i] = parent[parent[i]]; i = parent[i]; }
            return i;
        }
        void Union(int a, int b)
        {
            var ra = Find(a);
            var rb = Find(b);
            if (ra != rb) parent[rb] = ra;
        }

        var byPath = new Dictionary<string, int>(StringComparer.Ordinal);
        var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var byHash = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i].Input;
            var pathKey = ReconcilePaths.Normalize(r.RepoRelativePath);
            if (pathKey.Length > 0)
            {
                if (byPath.TryGetValue(pathKey, out var j)) Union(i, j);
                else byPath[pathKey] = i;
            }
            var nameKey = (r.Name ?? "").Trim();
            if (nameKey.Length > 0)
            {
                if (byName.TryGetValue(nameKey, out var j)) Union(i, j);
                else byName[nameKey] = i;
            }
            if (!string.IsNullOrEmpty(r.ContentHash))
            {
                if (byHash.TryGetValue(r.ContentHash, out var j)) Union(i, j);
                else byHash[r.ContentHash] = i;
            }
        }

        return rows.Select((r, i) => (row: r, root: Find(i)))
            .GroupBy(x => x.root)
            .Select(g => g.Select(x => x.row).ToList())
            .ToList();
    }

    private static int ProgressRank(string status) => status switch
    {
        "done" => 10,
        "verified" => 9,
        "verifying" => 8,
        "implemented" => 7,
        "implementing" => 6,
        "fixing" => 6,
        "in_review" => 5,
        "refining" => 4,
        "submitted" => 3,
        "deferred" => 2,
        "abandoned" => 1,
        _ => 0
    };

    private static bool IsBaseSlug(WorkingRow row, List<WorkingRow> members) =>
        !members.Any(o => !ReferenceEquals(o, row)
                          && ReconcilePaths.IsSuffixedSlugOf(row.Input.Slug, o.Input.Slug));

    /// <summary>Positive when <paramref name="a"/> ranks above <paramref name="b"/>.</summary>
    private static int CompareCanonical(WorkingRow a, WorkingRow b, List<WorkingRow> members)
    {
        var c = a.Resolution.KindRank.CompareTo(b.Resolution.KindRank);
        if (c != 0) return c;
        c = IsBaseSlug(a, members).CompareTo(IsBaseSlug(b, members));
        if (c != 0) return c;
        c = ProgressRank(a.Input.Status).CompareTo(ProgressRank(b.Input.Status));
        if (c != 0) return c;
        // earliest created_at wins
        c = b.Input.CreatedAt.CompareTo(a.Input.CreatedAt);
        if (c != 0) return c;
        // slug ordinal, then id (deterministic total order): smaller wins
        c = string.CompareOrdinal(b.Input.Slug, a.Input.Slug);
        if (c != 0) return c;
        return string.CompareOrdinal(b.Input.Id, a.Input.Id);
    }

    private static WorkingRow ChooseCanonical(List<WorkingRow> members)
    {
        var best = members[0];
        foreach (var m in members.Skip(1))
            if (CompareCanonical(m, best, members) > 0) best = m;
        return best;
    }

    private static string? Destination(List<WorkingRow> members, WorkingRow canonical, string plansDir)
    {
        var finished = members
            .Where(m => m.Resolution.Target is not null
                        && ReconcilePaths.IsFinishedPath(m.Resolution.Target, plansDir))
            .Select(m => (Target: m.Resolution.Target!, KindRank: m.Resolution.KindRank,
                Done: ReconcilePaths.IsDonePath(m.Resolution.Target, plansDir)))
            .OrderByDescending(x => x.KindRank)
            .ThenByDescending(x => x.Done)
            .ThenBy(x => x.Target, StringComparer.Ordinal)
            .ToList();
        return finished.Count > 0 ? finished[0].Target : canonical.Resolution.Target;
    }

    private static void ClassifyCanonical(ReconcileRepoInput repo, WorkingRow w, string? destination,
        string plansDir, HashSet<string> localSet, List<string> warnings)
    {
        w.Target = w.Resolution.Target;
        w.Priority = w.Input.Priority;

        if (!KnownCodes.Contains(w.Input.Status))
        {
            w.Classification = ReconcileClassification.NeedsReview;
            w.Action = ReconcileActionKind.None;
            w.Reason = $"unknown status '{w.Input.Status}'";
            warnings.Add($"plan {w.Input.Slug} ({w.Input.Id}): unknown plan status '{w.Input.Status}'; left unchanged");
            return;
        }

        if (w.Resolution.Outside)
        {
            w.Classification = ReconcileClassification.NeedsReview;
            w.Action = ReconcileActionKind.None;
            w.Reason = "path outside plans dir";
            return;
        }

        if (w.Resolution.KindRank == RowResolution.Ambiguous)
        {
            w.Classification = ReconcileClassification.NeedsReview;
            w.Action = ReconcileActionKind.None;
            w.Reason = "ambiguous plan file on origin/main";
            return;
        }

        if (destination is null)
        {
            w.Classification = ReconcileClassification.StaleNoFile;
            if (InactiveBeforeDone.Contains(w.Input.Status))
            {
                w.Action = ReconcileActionKind.Abandon;
                w.Reason = "reconcile: no file on origin/main";
                w.SkipPriority = true; // final status abandoned
            }
            else if (w.Input.Status == "done")
            {
                w.Action = ReconcileActionKind.None;
                w.Reason = "no file on origin/main (terminal; left unchanged)";
            }
            else
            {
                // Active row with no file: never auto-close live work.
                w.Classification = ReconcileClassification.NeedsReview;
                w.Action = ReconcileActionKind.None;
                w.Reason = "active row has no file on origin/main";
            }
            return;
        }

        var registeredPath = ReconcilePaths.Normalize(w.Input.RepoRelativePath);
        var finished = ReconcilePaths.IsFinishedPath(destination, plansDir);
        if (finished)
        {
            if (ActiveStatuses.Contains(w.Input.Status))
            {
                w.Classification = ReconcileClassification.NeedsReview;
                w.Action = ReconcileActionKind.None;
                w.Reason = "active row resolves to a finished path";
                return;
            }
            var location = ReconcilePaths.IsDonePath(destination, plansDir) ? "done" : "archive";
            var reason = $"file on origin/main is under {location}/";
            var needsRepoint = !string.Equals(registeredPath, destination, StringComparison.Ordinal);
            if (w.Input.Status == "done")
            {
                if (!needsRepoint)
                {
                    w.Classification = ReconcileClassification.Consistent;
                    w.Action = ReconcileActionKind.None;
                    w.Reason = "file is at its finished path";
                    return;
                }
                w.Classification = ReconcileClassification.ShouldBeDone;
                if (localSet.Contains(destination))
                {
                    w.Action = ReconcileActionKind.Repoint;
                    w.NewFilePath = destination;
                    w.Reason = $"file moved to {destination} on origin/main";
                }
                else
                {
                    w.Action = ReconcileActionKind.None;
                    w.Reason = "destination not present in working tree; path left unchanged";
                    warnings.Add($"plan {w.Input.Slug} ({w.Input.Id}): destination {destination} not present in working tree; path left unchanged");
                }
                return;
            }
            // inactive-before-done at a finished path
            w.Classification = ReconcileClassification.ShouldBeDone;
            if (needsRepoint && !localSet.Contains(destination))
            {
                w.Action = ReconcileActionKind.None;
                w.Reason = "destination not present in working tree; path left unchanged";
                warnings.Add($"plan {w.Input.Slug} ({w.Input.Id}): destination {destination} not present in working tree; path left unchanged");
                return;
            }
            w.Action = ReconcileActionKind.MarkDone;
            w.NewFilePath = needsRepoint ? destination : null;
            w.Reason = reason;
            return;
        }

        // destination is live
        if (w.Input.Status == "done")
        {
            w.Classification = ReconcileClassification.NeedsReview;
            w.Action = ReconcileActionKind.None;
            w.Reason = "done row resolves to a live path";
            return;
        }
        w.Classification = ReconcileClassification.RealOutstanding;
        w.Action = ReconcileActionKind.None;
        w.Reason = "plan file is live on origin/main";
    }

    private static void ComputePriority(WorkingRow canonical, string? destination,
        IReadOnlyList<OutstandingItem> items, List<string> warnings)
    {
        if (canonical.SkipPriority) return;
        var rowIds = new HashSet<string>(StringComparer.Ordinal)
        {
            canonical.Input.Slug.ToLowerInvariant(),
            (canonical.Input.RegisteredStem ?? "").ToLowerInvariant()
        };
        if (destination is not null)
            rowIds.Add(ReconcilePaths.Stem(destination).ToLowerInvariant());
        rowIds.Remove("");

        var matches = items.Where(item =>
        {
            var itemIds = new[]
            {
                item.Slug.ToLowerInvariant(),
                ReconcilePaths.Stem(item.SourcePath).ToLowerInvariant()
            };
            return itemIds.Any(id => id.Length > 0 && rowIds.Contains(id));
        }).ToList();

        if (matches.Count > 0)
        {
            var best = matches
                .OrderByDescending(i => i.Priority)
                .ThenBy(i => i.Slug, StringComparer.Ordinal)
                .First();
            canonical.Priority = best.Priority;
            canonical.MatchedOutstanding = best.SourcePath;
            canonical.PriorityReason = $"outstanding-work {OutstandingWorkParser.PriorityLabel(best.Priority)}={best.Priority}: {best.SourcePath}";
        }
        else
        {
            canonical.Priority = 0;
            canonical.PriorityReason = "no open outstanding-work match";
        }

        canonical.SetsPriority = canonical.Priority != canonical.Input.Priority;
    }

    private static string ActionLabel(WorkingRow w)
    {
        var primary = w.Action switch
        {
            ReconcileActionKind.None => "none",
            ReconcileActionKind.Abandon => "abandon",
            ReconcileActionKind.MarkDone => w.NewFilePath is null ? "mark-done" : "mark-done+repoint",
            ReconcileActionKind.Repoint => "repoint",
            _ => "none"
        };
        if (!w.SetsPriority) return primary;
        return w.Action == ReconcileActionKind.None ? "set-priority" : $"{primary}, set-priority";
    }

    public static string Render(ReconcilePlan plan)
    {
        var sb = new StringBuilder();
        foreach (var h in plan.RepoHeaders)
        {
            sb.Append(h.SkipReason is null
                ? $"repo {h.RepositoryId} origin/main={h.OriginMainSha} rows={h.RowCount}\n"
                : $"repo {h.RepositoryId} skipped: {h.SkipReason} rows={h.RowCount}\n");
        }
        sb.Append("repository | slug | status | classification | action | target | priority | reason\n");
        foreach (var r in plan.Rows)
        {
            sb.Append(r.RepositoryId).Append(" | ")
                .Append(r.Slug).Append(" | ")
                .Append(r.Status).Append(" | ")
                .Append(ReconcileRowResult.ClassificationLabel(r.Classification)).Append(" | ")
                .Append(r.ActionLabel).Append(" | ")
                .Append(r.Target ?? "—").Append(" | ")
                .Append(r.Priority).Append(" | ")
                .Append(r.Reason);
            if (r.SetsPriority && r.PriorityReason is not null)
                sb.Append("; ").Append(r.PriorityReason);
            sb.Append('\n');
        }
        foreach (var w in plan.Warnings)
            sb.Append("warning: ").Append(w).Append('\n');
        var c = plan.Counts;
        sb.Append($"summary: total={c.Total} consistent={c.Consistent} should-be-done={c.ShouldBeDone} ")
            .Append($"duplicate={c.Duplicate} stale-no-file={c.StaleNoFile} ")
            .Append($"real-outstanding={c.RealOutstanding} needs-review={c.NeedsReview} ")
            .Append($"skipped={c.Skipped} actions={c.Actions}\n");
        return sb.ToString();
    }
}
