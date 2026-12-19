namespace AgentHQ.Core.Plans;

/// <summary>
/// Watcher-created duplicate rows take a numeric suffix of the canonical slug
/// (<c>actionable-items-2</c>, <c>metadata-plugin-3</c>). A genuine plan whose slug
/// merely looks similar is not a suffix holder unless the suffix is digits only.
/// </summary>
public static class DuplicatePlanHolder
{
    /// <summary>True when <paramref name="holderSlug"/> is
    /// <c>{canonicalSlug}-N</c> with N a positive integer and no leading zero.</summary>
    public static bool IsSuffixSlug(string? holderSlug, string? canonicalSlug)
    {
        if (string.IsNullOrEmpty(holderSlug) || string.IsNullOrEmpty(canonicalSlug)) return false;
        var prefix = canonicalSlug + "-";
        if (!holderSlug.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var suffix = holderSlug[prefix.Length..];
        if (suffix.Length == 0 || suffix[0] == '0') return false;
        foreach (var c in suffix)
            if (!char.IsAsciiDigit(c)) return false;
        return true;
    }

    /// <summary>Strip a trailing <c>-N</c> suffix so a holder slug can name its canonical
    /// row. Returns null when the slug has no numeric suffix.</summary>
    public static string? CanonicalSlugOf(string? holderSlug)
    {
        if (string.IsNullOrEmpty(holderSlug)) return null;
        var dash = holderSlug.LastIndexOf('-');
        if (dash <= 0 || dash == holderSlug.Length - 1) return null;
        var suffix = holderSlug[(dash + 1)..];
        if (suffix[0] == '0') return null;
        foreach (var c in suffix)
            if (!char.IsAsciiDigit(c)) return null;
        return holderSlug[..dash];
    }
}
