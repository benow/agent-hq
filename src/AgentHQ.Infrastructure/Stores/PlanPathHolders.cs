using AgentHQ.Core.Plans;
using AgentHQ.Models;

namespace AgentHQ.Infrastructure.Stores;

/// <summary>
/// Path identity and canonical-holder selection for plan registrations. Two rows on one
/// path used to make <c>QuerySingleOrDefault</c> throw; a later read of that path must
/// return the canonical row instead.
/// </summary>
public static class PlanPathHolders
{
    public static string Normalize(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Trim();
        }
    }

    public static bool Same(string? left, string? right)
    {
        if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return false;
        return string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Prefer the row whose slug matches the file basename. Otherwise prefer a row that is
    /// not a numeric-suffix duplicate of another holder of the same path. Ties go to the
    /// oldest registration.
    /// </summary>
    public static PlanRow? Canonical(IReadOnlyList<PlanRow> holders)
    {
        if (holders.Count == 0) return null;
        if (holders.Count == 1) return holders[0];

        var derived = PlanSlug.Normalize(Path.GetFileNameWithoutExtension(holders[0].FilePath));
        var named = holders.FirstOrDefault(p =>
            string.Equals(p.Slug, derived, StringComparison.Ordinal));
        if (named is not null) return named;

        var nonSuffix = holders.Where(h =>
        {
            var stem = DuplicatePlanHolder.CanonicalSlugOf(h.Slug);
            return stem is null || holders.All(o =>
                !string.Equals(o.Slug, stem, StringComparison.Ordinal));
        }).ToList();
        var pool = nonSuffix.Count > 0 ? nonSuffix : holders;
        return pool
            .OrderBy(h => h.CreatedAt)
            .ThenBy(h => h.Slug, StringComparer.Ordinal)
            .First();
    }
}
