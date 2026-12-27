using System.Text.RegularExpressions;

namespace AgentHQ.Core.Plans;

/// <summary>One plan candidate for write-up backfill matching.</summary>
public sealed record WriteupPlanCandidate(string Id, string Slug, string Name);

/// <summary>Outcome of matching one write-up's title/body to a single plan.</summary>
public sealed record WriteupPlanMatch(
    string? PlanId, string Status, IReadOnlyList<string> CandidatePlanIds);

public static class FeatureWriteupMatchStatus
{
    public const string Matched = "matched";
    public const string Ambiguous = "ambiguous";
    public const string Unmatched = "unmatched";
}

/// <summary>
/// Deterministic backfill matcher for completion evidence (dashboard-evidence-and-filters R2).
/// A write-up links to a plan only when its title/body clearly names exactly one plan: an exact
/// plan name/slug phrase (normalized, word-bounded) wins; otherwise a plan keyword unique among
/// the candidate plans. Two matching plans is ambiguous and never guessed.
/// </summary>
public static class FeatureWriteupMatcher
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "plan", "plans", "feature", "features", "work", "task", "tasks", "with", "from",
        "that", "this", "into", "onto", "page", "view", "api", "app",
        "add", "adds", "new", "update", "updates", "support", "tool", "tools", "test",
        "tests", "fix", "fixes", "for", "the", "and", "are", "was", "were", "has", "have",
        "not", "but", "all", "one", "two", "can", "now", "when", "what", "how", "its",
        "you", "your", "they", "them", "then", "than", "more", "most", "less", "only",
        "also", "does", "did", "use", "used", "using", "make", "made", "get", "set",
        "play", "plays", "playing", "stop", "stops", "cancel", "cancels", "file", "files",
        "list", "lists", "open", "opens", "show", "shows", "wait", "waits", "three",
        "characters", "character", "link", "links", "stay", "stays", "first", "account",
        "manage", "remove", "removes", "live", "works"
    };

    public static WriteupPlanMatch Match(string? title, string? body,
        IReadOnlyList<WriteupPlanCandidate> plans)
    {
        var text = Normalize((title ?? "") + " " + (body ?? ""));
        if (text.Length == 0 || plans.Count == 0)
            return new WriteupPlanMatch(null, FeatureWriteupMatchStatus.Unmatched, Array.Empty<string>());

        var padded = " " + text + " ";

        // 1. Exact plan slug/name phrase matches. More than one distinct plan named is ambiguous.
        var phraseIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var plan in plans)
        {
            var slug = Normalize(plan.Slug.Replace('-', ' '));
            var name = Normalize(plan.Name);
            // A phrase made only of generic stopwords (e.g. a plan literally named "plan")
            // must not match every write-up that uses the word.
            var matched = (IsMeaningfulPhrase(slug) && ContainsPhrase(padded, slug))
                || (IsMeaningfulPhrase(name) && ContainsPhrase(padded, name));
            if (matched) phraseIds.Add(plan.Id);
        }
        if (phraseIds.Count == 1)
            return new WriteupPlanMatch(phraseIds.First(), FeatureWriteupMatchStatus.Matched,
                phraseIds.OrderBy(x => x, StringComparer.Ordinal).ToList());
        if (phraseIds.Count > 1)
            return new WriteupPlanMatch(null, FeatureWriteupMatchStatus.Ambiguous,
                phraseIds.OrderBy(x => x, StringComparer.Ordinal).ToList());

        // 2. Keyword evidence, conservative against generic body words: a plan qualifies by
        // covering at least two of its distinctive slug/name tokens (at least half of them),
        // or by a single keyword token unique among ALL candidate plans that is either in the
        // title or long enough to be distinctive. More than one qualifying plan is ambiguous.
        var textTokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var titleTokens = Normalize(title).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.Ordinal);
        var planTokens = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var tokenPlans = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var plan in plans)
        {
            var tokens = Normalize(plan.Slug.Replace('-', ' ') + " " + plan.Name)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(t => t.Length >= 4 && !StopWords.Contains(t))
                .ToHashSet(StringComparer.Ordinal);
            planTokens[plan.Id] = tokens;
            foreach (var token in tokens)
            {
                if (!tokenPlans.TryGetValue(token, out var ids))
                    tokenPlans[token] = ids = new HashSet<string>(StringComparer.Ordinal);
                ids.Add(plan.Id);
            }
        }
        var uniqueToken = tokenPlans
            .Where(kv => kv.Value.Count == 1)
            .ToDictionary(kv => kv.Key, kv => kv.Value.First(), StringComparer.Ordinal);

        var qualified = new HashSet<string>(StringComparer.Ordinal);
        foreach (var plan in plans)
        {
            var distinct = planTokens[plan.Id];
            if (distinct.Count == 0) continue;
            var hits = distinct.Where(textTokens.Contains).ToList();
            var qualifiedByCoverage = hits.Count >= 2 && hits.Count * 2 >= distinct.Count;
            var qualifiedByKeyword = hits.Count == 1
                && uniqueToken.TryGetValue(hits[0], out var owner) && owner == plan.Id
                && (titleTokens.Contains(hits[0]) || hits[0].Length >= 8);
            if (qualifiedByCoverage || qualifiedByKeyword) qualified.Add(plan.Id);
        }
        if (qualified.Count == 1)
            return new WriteupPlanMatch(qualified.First(), FeatureWriteupMatchStatus.Matched,
                qualified.OrderBy(x => x, StringComparer.Ordinal).ToList());
        if (qualified.Count > 1)
            return new WriteupPlanMatch(null, FeatureWriteupMatchStatus.Ambiguous,
                qualified.OrderBy(x => x, StringComparer.Ordinal).ToList());

        // Weak evidence: several distinct unique tokens from the text point at different plans —
        // report ambiguous rather than pretending nothing matched; one weak token stays unmatched.
        var weak = textTokens
            .Where(t => uniqueToken.ContainsKey(t))
            .Select(t => uniqueToken[t])
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();
        if (weak.Count > 1)
            return new WriteupPlanMatch(null, FeatureWriteupMatchStatus.Ambiguous, weak);
        return new WriteupPlanMatch(null, FeatureWriteupMatchStatus.Unmatched, Array.Empty<string>());
    }

    private static bool IsMeaningfulPhrase(string phrase) =>
        phrase.Length >= 3 && phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(token => token.Length >= 3 && !StopWords.Contains(token));

    private static bool ContainsPhrase(string paddedText, string phrase) =>
        paddedText.Contains(" " + phrase + " ", StringComparison.Ordinal);

    private static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var lowered = text.ToLowerInvariant();
        return Regex.Replace(lowered, "[^a-z0-9]+", " ").Trim();
    }
}
