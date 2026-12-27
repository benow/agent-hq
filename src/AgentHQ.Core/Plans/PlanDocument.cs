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

    private static string? NonEmpty(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }
}
