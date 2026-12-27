using System.Text.RegularExpressions;

namespace AgentHQ.Core.Plans;

public sealed record PlanProgress(int Checked, int Total);

/// <summary>
/// Parsing rules for plan markdown, exactly as the plan doc specifies:
/// sections are <c>## &lt;Name&gt;</c> headings ending at the next <c>## </c> heading or EOF;
/// checkbox counting applies to the <c>## Steps</c> section only, lines matching
/// <c>^[ \t]*[-*] \[[ xX]\]</c> (indented sub-steps count).
/// </summary>
public static partial class PlanDocument
{
    [GeneratedRegex(@"^## (.+?)\s*$", RegexOptions.Multiline)]
    private static partial Regex SectionHeading();

    [GeneratedRegex(@"^[ \t]*[-*] \[[ xX]\]", RegexOptions.Multiline)]
    private static partial Regex CheckboxLine();

    public static (string Name, string Body)[] ParseSections(string markdown)
    {
        var matches = SectionHeading().Matches(markdown ?? "");
        var sections = new List<(string, string)>();
        for (var i = 0; i < matches.Count; i++)
        {
            var start = matches[i].Index + matches[i].Length;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : markdown.Length;
            sections.Add((matches[i].Groups[1].Value.Trim(), markdown[start..end].Trim()));
        }
        return sections.ToArray();
    }

    public static string? Section(string markdown, string name)
    {
        var match = ParseSections(markdown).FirstOrDefault(s =>
            string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        return match.Name is null ? null : match.Body;
    }

    public static PlanProgress Progress(string markdown)
    {
        var steps = Section(markdown ?? "", "Steps");
        if (steps is null) return new PlanProgress(0, 0);
        var lines = CheckboxLine().Matches(steps);
        var total = lines.Count;
        if (total == 0) return new PlanProgress(0, 0);
        // checked = checkbox lines containing [x] or [X]
        var checkedCount = Regex.Matches(steps, @"^[ \t]*[-*] \[[xX]\]", RegexOptions.Multiline).Count;
        return new PlanProgress(checkedCount, total);
    }

    /// <summary>Soft validation: names the convention sections missing from the document.</summary>
    public static IReadOnlyList<string> MissingSections(string markdown)
    {
        var missing = new List<string>();
        foreach (var required in new[] { "Steps", "Verification Criteria", "Documentation" })
            if (Section(markdown, required) is null)
                missing.Add(required);
        return missing;
    }

    /// <summary>
    /// The plan's Worktree/Branch header (agent-hq-collision-guards R1): the registry line a
    /// plan file carries so a claim can name where the work happens. Accepts both the one-line
    /// house form — <c>Worktree: name · Branch: zcode/name · Started: date</c> — and separate
    /// <c>Worktree:</c> / <c>Branch:</c> lines, anywhere in the first 10 lines (the header
    /// block above the first heading). Returns nulls when absent or empty; never throws.
    /// </summary>
    public static (string? Worktree, string? Branch) WorktreeHeader(string markdown)
    {
        string? worktree = null, branch = null;
        foreach (var raw in (markdown ?? "").Split('\n').Take(10))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (worktree is null && line.StartsWith("Worktree:", StringComparison.OrdinalIgnoreCase))
            {
                var rest = line["Worktree:".Length..].Trim();
                // One-line form: the worktree name ends at the '·' separator; a Branch token
                // inside the same line still wins.
                var parts = rest.Split('·');
                worktree = NonEmpty(parts[0]);
                if (branch is null)
                {
                    var branchPart = parts.Skip(1)
                        .Select(p => p.Trim()).FirstOrDefault(p =>
                            p.StartsWith("Branch:", StringComparison.OrdinalIgnoreCase));
                    if (branchPart is not null) branch = NonEmpty(branchPart["Branch:".Length..].Trim());
                }
                continue;
            }
            if (branch is null && line.StartsWith("Branch:", StringComparison.OrdinalIgnoreCase))
                branch = NonEmpty(line["Branch:".Length..].Trim());
        }
        return (worktree, branch);
    }


    [GeneratedRegex(@"^# (.+?)\s*$", RegexOptions.Multiline)]
    private static partial Regex TitleHeading();

    /// <summary>The plan's title: the first H1 (<c># …</c>) outside a fenced code block, trimmed
    /// and capped at <see cref="PlanMetadataLimits.TitleMax"/> characters (plan-report-metadata
    /// R1). Null when the document has no H1; the caller falls back to the plan name.</summary>
    public static string? Title(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return null;
        var inFence = false;
        foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence) continue;
            var match = TitleHeading().Match(line);
            if (!match.Success) continue;
            var title = match.Groups[1].Value.Trim();
            if (title.Length == 0) return null;
            return title.Length <= PlanMetadataLimits.TitleMax
                ? title
                : title[..PlanMetadataLimits.TitleMax].TrimEnd();
        }
        return null;
    }

    /// <summary>
    /// Author metadata declared in the plan document (plan-report-metadata R2/R3/R4). The
    /// documented header block (lines before the first <c>## </c> heading, above the sections)
    /// accepts <c>Summary:</c>, <c>User impact:</c>, <c>Origin:</c>, <c>Depends on:</c>,
    /// <c>Supersedes:</c>, <c>Superseded by:</c> and <c>Waiting on:</c> lines. When no
    /// <c>Depends on:</c> header line is present, a <c>## Dependencies</c> section with a bullet
    /// list of slugs/ids declares the dependency set. Fields the document does not declare stay
    /// unmarked (never nulled). Parsing is literal and deterministic; resolution/validation
    /// happens in the applier/service.
    /// </summary>
    public static PlanDocumentMetadata Metadata(string? markdown)
    {
        var text = (markdown ?? "").Replace("\r\n", "\n");
        var title = Title(text);

        bool declaresSummary = false, declaresUserImpact = false, declaresOrigin = false,
            declaresWaitingOn = false, declaresDependsOn = false, declaresSupersedes = false,
            declaresSupersededBy = false;
        string? summary = null, userImpact = null, origin = null, waitingOn = null;
        IReadOnlyList<string>? dependsOn = null, supersedes = null, supersededBy = null;

        var lines = text.Split('\n');
        var inFence = false;
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence) continue;
            if (line.StartsWith("## ", StringComparison.Ordinal)) break; // header block ends at the first section
            if (line.StartsWith("#", StringComparison.Ordinal)) continue; // H1 etc.
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = NormalizeKey(line[..colon]);
            var value = line[(colon + 1)..].Trim();
            switch (key)
            {
                case "summary" when !declaresSummary:
                    declaresSummary = true;
                    summary = value.Length == 0 ? null : value;
                    break;
                case "userimpact" when !declaresUserImpact:
                    declaresUserImpact = true;
                    userImpact = value.Length == 0 ? null : value;
                    break;
                case "origin" when !declaresOrigin:
                    declaresOrigin = true;
                    origin = value.Length == 0 ? null : value;
                    break;
                case "waitingon" when !declaresWaitingOn:
                    declaresWaitingOn = true;
                    waitingOn = value.Length == 0 ? null : value;
                    break;
                case "dependson" when !declaresDependsOn:
                    declaresDependsOn = true;
                    dependsOn = SplitList(value);
                    break;
                case "supersedes" when !declaresSupersedes:
                    declaresSupersedes = true;
                    supersedes = SplitList(value);
                    break;
                case "supersededby" when !declaresSupersededBy:
                    declaresSupersededBy = true;
                    supersededBy = SplitList(value);
                    break;
            }
        }

        if (!declaresDependsOn)
        {
            var section = Section(text, "Dependencies");
            if (section is not null)
            {
                var tokens = ParseDependencySection(section);
                if (tokens is not null)
                {
                    declaresDependsOn = true;
                    dependsOn = tokens;
                }
            }
        }

        return new PlanDocumentMetadata(
            title,
            declaresSummary, summary,
            declaresUserImpact, userImpact,
            declaresOrigin, origin,
            declaresWaitingOn, waitingOn,
            declaresDependsOn, dependsOn,
            declaresSupersedes, supersedes,
            declaresSupersededBy, supersededBy);
    }

    private static string NormalizeKey(string raw) =>
        new string(raw.Trim().ToLowerInvariant().Where(c => char.IsLetterOrDigit(c)).ToArray());

    private static IReadOnlyList<string> SplitList(string value)
    {
        var result = new List<string>();
        foreach (var part in value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var token = CleanToken(part);
            if (token.Length > 0) result.Add(token);
        }
        return result;
    }

    private static string CleanToken(string raw) =>
        raw.Trim().Trim('`', '"', '\'', '[', ']', '(', ')', '.', ';', ',').Trim();

    private static IReadOnlyList<string>? ParseDependencySection(string section)
    {
        var tokens = new List<string>();
        var sawBullet = false;
        foreach (var raw in section.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("###", StringComparison.Ordinal)) continue;
            var isBullet = line.StartsWith("- ", StringComparison.Ordinal)
                           || line.StartsWith("* ", StringComparison.Ordinal)
                           || Regex.IsMatch(line, @"^\d+[.)]\s+");
            if (!isBullet) continue;
            sawBullet = true;
            var body = Regex.Replace(line, @"^([-*]|\d+[.)])\s+", "");
            body = body.Trim();
            if (body.Equals("none", StringComparison.OrdinalIgnoreCase)
                || body.Equals("n/a", StringComparison.OrdinalIgnoreCase)
                || body.Equals("tbd", StringComparison.OrdinalIgnoreCase)
                || body == "—" || body == "-")
                continue;
            // A bullet is either a comma/semicolon list of slugs/ids or a single leading
            // token followed by an explanation ("- slug — why"). Prose after the first
            // whitespace is never mistaken for a second dependency.
            var parts = body.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 1)
            {
                var first = body.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                var token = CleanToken(first);
                if (token.Length > 0) tokens.Add(token);
            }
            else
            {
                foreach (var part in parts)
                {
                    var token = CleanToken(part);
                    if (token.Length > 0) tokens.Add(token);
                }
            }
        }
        return sawBullet ? tokens : null;
    }

    private static string? NonEmpty(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }
}
