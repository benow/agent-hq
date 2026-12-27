using System.Text.Json;

namespace AgentHQ.Core.Plans;

/// <summary>
/// Declared write scope (agent-hq-collision-guards R2): the repo-relative path prefixes a
/// plan declares it will touch. Pure rules, no I/O — validation, canonical serialization,
/// and the prefix-overlap rule live here so the REST layer, the MCP tools, the board and the
/// store all answer identically.
///
/// Rules:
/// - a scope entry is a repo-relative path prefix: trimmed, no leading <c>/</c> (absolute),
///   no <c>..</c> segment (traversal), no backslash or drive form, non-empty after normalizing.
/// - comparison is case-insensitive on the normalized form (Windows/macOS filesystems and
///   agents disagree about casing; a collision guard that misses on casing is worse than none).
/// - two scopes clash when any pair of entries is equal or one is a path-segment prefix of the
///   other (<c>a/b</c> vs <c>a/b/c</c> clash; <c>a/b</c> vs <c>a/bc</c> does NOT — a prefix by
///   characters is not a prefix by path segments).
/// - an empty or undeclared scope clashes with nothing (a plan that cannot say where it will
///   work stays unknown, never wrongly conflicting).
/// </summary>
public static class WriteScope
{
    /// <summary>Validates and normalizes the declared entries. Returns the canonical list
    /// (trimmed, forward slashes, no duplicates, declaration order kept) and the refusal
    /// messages for invalid entries — callers refuse the whole update when any error is
    /// present, so a typo never silently narrows a guard.</summary>
    public static (IReadOnlyList<string> Normalized, IReadOnlyList<string> Errors) Validate(
        IEnumerable<string>? entries)
    {
        var errors = new List<string>();
        var normalized = new List<string>();
        if (entries is null) return (normalized, errors);
        foreach (var raw in entries)
        {
            var entry = (raw ?? "").Trim().Replace('\\', '/');
            if (entry.Length == 0) continue; // empty tokens are noise, not errors
            if (entry.StartsWith('/') || (entry.Length >= 2 && char.IsAsciiLetter(entry[0]) && entry[1] == ':'))
            {
                errors.Add($"'{raw}' is not a repository-relative path (drop the leading '/' or drive prefix)");
                continue;
            }
            if (entry.Split('/', StringSplitOptions.RemoveEmptyEntries).Contains(".."))
            {
                errors.Add($"'{raw}' must not contain '..' (scope entries stay inside the repository)");
                continue;
            }
            var canonical = string.Join('/',
                entry.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            if (canonical.Length == 0)
            {
                errors.Add($"'{raw}' does not name any path");
                continue;
            }
            if (canonical.EndsWith('/')) canonical = canonical.TrimEnd('/');
            if (!normalized.Contains(canonical, StringComparer.Ordinal)) normalized.Add(canonical);
        }
        return (normalized, errors);
    }

    /// <summary>True when the two entries overlap: equal, or one is a path-segment prefix of
    /// the other. Both sides are normalized first (the case rule lives at the comparison, so
    /// a caller that forgot to normalize cannot silently miss a clash).</summary>
    public static bool Overlaps(string a, string b)
    {
        var left = Normalize(a);
        var right = Normalize(b);
        if (left.Length == 0 || right.Length == 0) return false;
        if (string.Equals(left, right, StringComparison.Ordinal)) return true;
        return left.StartsWith(right + "/", StringComparison.Ordinal)
            || right.StartsWith(left + "/", StringComparison.Ordinal);
    }

    /// <summary>The comparison form of an entry: trimmed, backslashes → forward slashes,
    /// lowercase (the case rule lives here so every comparison site gets it), no trailing or
    /// doubled slashes.</summary>
    public static string Normalize(string entry)
    {
        var canonical = string.Join('/',
            (entry ?? "").Trim().Replace('\\', '/')
                .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return canonical.ToLowerInvariant();
    }

    /// <summary>The stored/wire form: a JSON array of canonical entries, or null when the
    /// list is empty (undeclared — nulls are omitted on the wire and the column stays NULL).</summary>
    public static string? Serialize(IReadOnlyList<string> normalized) =>
        normalized.Count == 0
            ? null
            : JsonSerializer.Serialize(normalized, new JsonSerializerOptions { WriteIndented = false });

    /// <summary>Parses the stored JSON form. Tolerant of the null/empty column and of
    /// whitespace; a malformed payload yields an empty list (an unreadable scope must never
    /// fake a clash) with the parse error reported for the log.</summary>
    public static IReadOnlyList<string> Parse(string? stored, out string? error)
    {
        error = null;
        var text = (stored ?? "").Trim();
        if (text.Length == 0) return Array.Empty<string>();
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                error = "write_scope is not a JSON array";
                return Array.Empty<string>();
            }
            return doc.RootElement.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToList();
        }
        catch (JsonException ex)
        {
            error = $"write_scope is not valid JSON: {ex.Message}";
            return Array.Empty<string>();
        }
    }

    /// <summary>Convenience overload for callers that only need the entries.</summary>
    public static IReadOnlyList<string> Parse(string? stored) => Parse(stored, out _);

    /// <summary>
    /// The clash computation for a plan set: every pair of plans that both carry a
    /// non-empty scope, are active work (not terminal, not parked in submitted/refining),
    /// and hold a live claim — one clash entry per overlapping pair, listing the overlapping
    /// paths. Advisory output only; nothing here blocks a caller.
    /// </summary>
    public static IReadOnlyList<ScopeClash> FindClashes(
        IEnumerable<(string PlanId, string Slug, string Status, string? ClaimedBy, long? ClaimedAt,
            IReadOnlyList<string> Scope)> plans,
        DateTimeOffset now, TimeSpan claimTtl)
    {
        var rows = plans
            .Select(p => (p.PlanId, p.Slug, p.Status, p.ClaimedBy, p.ClaimedAt,
                Scope: p.Scope.Select(Normalize).Where(s => s.Length > 0).ToList()))
            .Where(p => p.Scope.Count > 0
                && IsActiveWork(p.Status)
                && PlanClaim.IsLive(p.ClaimedBy, p.ClaimedAt, now, claimTtl))
            .OrderBy(p => p.PlanId, StringComparer.Ordinal)
            .ToList();
        var clashes = new List<ScopeClash>();
        for (var i = 0; i < rows.Count; i++)
        {
            for (var j = i + 1; j < rows.Count; j++)
            {
                var (a, b) = (rows[i], rows[j]);
                // Paths of A that overlap some path of B (one side is enough: the rule is
                // symmetric, and the display shows the overlapping prefixes).
                var shared = a.Scope.Where(x => b.Scope.Any(y => Overlaps(x, y)))
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(s => s, StringComparer.Ordinal)
                    .ToList();
                if (shared.Count == 0) continue;
                clashes.Add(new ScopeClash(a.PlanId, a.Slug, b.PlanId, b.Slug, shared));
            }
        }
        return clashes;
    }

    /// <summary>The statuses whose work a clash describes: active development, including the
    /// rework lane, and stopping before the terminal pair. A plan parked in
    /// submitted/refining/in_review/deferred has no live implementation to collide with.</summary>
    public static bool IsActiveWork(string status) =>
        status is "implementing" or "implemented" or "verifying" or "fixing";
}

/// <summary>One overlapping pair: the two plan ids/slugs and the paths they both declared.
/// Rendered on the board as a warning and on each card as a badge — advisory, never blocking.</summary>
public sealed record ScopeClash(string PlanId, string PlanSlug, string OtherPlanId, string OtherPlanSlug,
    IReadOnlyList<string> Paths);

/// <summary>A plan claim: who holds it and when it was taken. The freshness rule lives here
/// (one definition for the store filter, the refusal message and the clash matrix).</summary>
public static class PlanClaim
{
    /// <summary>Default stale window: a claim older than this can be taken over or released
    /// by anyone (configurable via AGENTHQ_CLAIM_TTL_MINUTES).</summary>
    public const int DefaultTtlMinutes = 30;

    /// <summary>A claim is live while its holder is set, its time is known, and the age is
    /// inside the TTL. An unknown time cannot be proven stale, so it counts live — the
    /// conservative side of the guard.</summary>
    public static bool IsLive(string? claimedBy, long? claimedAt, DateTimeOffset now, TimeSpan ttl) =>
        !string.IsNullOrWhiteSpace(claimedBy)
        && claimedAt is { } at
        && now - DateTimeOffset.FromUnixTimeMilliseconds(at) < ttl;

    /// <summary>Board-shape overload: BoardPlan/BoardItem carry the claim time as a
    /// DateTimeOffset — same rule, converted here so every caller shares one definition.</summary>
    public static bool IsLive(string? claimedBy, DateTimeOffset? claimedAt, DateTimeOffset now, TimeSpan ttl) =>
        claimedAt is { } at && IsLive(claimedBy, at.ToUnixTimeMilliseconds(), now, ttl);

    /// <summary>The refusal message for a foreign claim: names the holder, the claim time and
    /// how to get out of it, so an agent reading the error can act without opening the source.</summary>
    public static string Refusal(string holder, DateTimeOffset claimedAt, TimeSpan ttl, string releaseHint) =>
        $"plan is claimed by '{holder}' since {claimedAt:u} (live claims expire after {ttl.TotalMinutes:0} minutes); " +
        $"release it first ({releaseHint}) or wait for the claim to go stale";

    /// <summary>Release refusal for a live foreign claim: the same holder/time/release-path
    /// facts as <see cref="Refusal"/>, plus the release rule (holder now, anyone once stale).</summary>
    public static string ReleaseRefusal(string holder, DateTimeOffset claimedAt, TimeSpan ttl, string releaseHint) =>
        Refusal(holder, claimedAt, ttl, releaseHint) +
        $" — a live claim is released by its holder; a stale one (older than {ttl.TotalMinutes:0} minutes) " +
        "may be released by anyone with a note";

    /// <summary>Write-scope refusal for a live foreign claim: holder, claim time and release
    /// path stay in the message so a caller can act without reading the source.</summary>
    public static string WriteScopeRefusal(string holder, DateTimeOffset claimedAt, TimeSpan ttl, string releaseHint) =>
        $"plan is claimed by '{holder}' since {claimedAt:u} (live claims expire after {ttl.TotalMinutes:0} minutes); " +
        $"only the claimant may change its write scope — release it first ({releaseHint}) or wait for the claim to go stale";
}
