using System.Text.RegularExpressions;

namespace AgentHQ.Core.Plans;

/// <summary>
/// Deterministic terse plan descriptions (dashboard-evidence-and-filters R1). No I/O and no
/// model summarisation: an explicit description is validated and trimmed; an omitted/empty one
/// is derived from the plan's own Summary / Decision ("What this changes" paragraph) / Goal
/// section, with a whole-body fallback. The extraction strips markdown emphasis/code ticks and
/// takes the first sentence, capped at <see cref="MaxLength"/> characters.
/// </summary>
public static partial class PlanDescription
{
    public const int MaxLength = 240;

    [GeneratedRegex(@"(?<=[.!?])\s+", RegexOptions.Multiline)]
    private static partial Regex SentenceBreak();

    [GeneratedRegex(@"(?i)\bwhat this changes\b\s*\.?\s*:?\s*", RegexOptions.Multiline)]
    private static partial Regex WhatThisChanges();

    [GeneratedRegex(@"[ \t]+", RegexOptions.Multiline)]
    private static partial Regex HorizontalSpace();

    /// <summary>Validates an explicit caller-supplied description: trimmed, ≤ 240 chars.
    /// Throws <see cref="ArgumentException"/> with a clear message rather than truncating.</summary>
    public static string ValidateExplicit(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length > MaxLength)
            throw new ArgumentException(
                $"description must be at most {MaxLength} characters (got {text.Length})", nameof(raw));
        return text;
    }

    /// <summary>Derives a deterministic description from the plan markdown. Returns "" when the
    /// document has no usable prose.</summary>
    public static string Derive(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "";

        string? block = null;
        foreach (var sectionName in new[] { "Summary", "Decision", "Goal" })
        {
            var body = PlanDocument.Section(markdown, sectionName);
            if (string.IsNullOrWhiteSpace(body)) continue;
            if (sectionName == "Decision")
            {
                var changes = DecisionChangesParagraph(body);
                block = !string.IsNullOrWhiteSpace(changes) ? changes : body;
            }
            else
            {
                block = body;
            }
            if (!string.IsNullOrWhiteSpace(block)) break;
        }
        if (string.IsNullOrWhiteSpace(block))
        {
            // No recognised section: first non-heading prose in the document body.
            var lines = markdown.Replace("\r\n", "\n").Split('\n')
                .Where(line => !line.TrimStart().StartsWith('#'))
                .ToList();
            block = string.Join("\n", lines);
        }

        var plain = StripMarkdown(block);
        if (plain.Length == 0) return "";
        var sentence = FirstSentence(plain);
        return Truncate(sentence, MaxLength);
    }

    private static string? DecisionChangesParagraph(string section)
    {
        var lines = section.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var stripped = StripMarkdown(lines[i]);
            var match = WhatThisChanges().Match(stripped);
            if (!match.Success) continue;
            var remainder = stripped[(match.Index + match.Length)..].Trim();
            if (remainder.Length > 0)
                return remainder;
            var collected = new List<string>();
            for (var j = i + 1; j < lines.Length; j++)
            {
                if (string.IsNullOrWhiteSpace(lines[j]))
                {
                    if (collected.Count > 0) break;
                    continue;
                }
                collected.Add(lines[j]);
            }
            if (collected.Count > 0) return string.Join("\n", collected);
        }
        return null;
    }

    /// <summary>Strips markdown syntax that would pollute a one-line description: code ticks,
    /// emphasis markers, headings, list/quote markers, and link targets.</summary>
    public static string StripMarkdown(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var value = text.Replace("\r\n", "\n");
        // Links/images: keep the visible label, drop the URL target.
        value = Regex.Replace(value, @"!?\[([^\]]*)\]\([^)]*\)", "$1");
        // Code ticks / fences.
        value = value.Replace("```", "").Replace("`", "");
        // Emphasis markers.
        value = Regex.Replace(value, @"\*\*|__|~~|\*", "");
        value = Regex.Replace(value, @"(?<!\w)_|_(?!\w)", "");
        // Per-line structural prefixes: headings, blockquotes, bullets and ordered-list numbers.
        var lines = value.Split('\n').Select(line =>
        {
            var l = line.Trim();
            l = Regex.Replace(l, @"^#{1,6}\s+", "");
            l = Regex.Replace(l, @"^>\s?", "");
            l = Regex.Replace(l, @"^[-*+]\s+", "");
            l = Regex.Replace(l, @"^\d+[.)]\s+", "");
            return l;
        });
        value = string.Join(" ", lines);
        value = HorizontalSpace().Replace(value, " ");
        return value.Trim();
    }

    private static string FirstSentence(string plain)
    {
        var text = HorizontalSpace().Replace(plain.Replace('\n', ' '), " ").Trim();
        if (text.Length == 0) return "";
        var parts = SentenceBreak().Split(text);
        foreach (var part in parts)
        {
            var trimmed = part.Trim();
            if (trimmed.Length > 0) return trimmed;
        }
        return text;
    }

    private static string Truncate(string text, int max)
    {
        text = text.Trim();
        if (text.Length <= max) return text;
        if (max <= 1) return text[..max];
        var cut = text[..(max - 1)];
        var space = cut.LastIndexOf(' ');
        if (space >= max / 2) cut = cut[..space];
        return cut.TrimEnd(' ', ',', ';', ':', '-', '—') + "…";
    }
}
