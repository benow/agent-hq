using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentHQ.Commands.ZCode;

/// <summary>
/// One-command, idempotent ZCode-side installation: copies the /plan command pack to
/// ~/.zcode/commands/plan/ (user scope; overwrites only files whose Agent HQ version
/// marker differs, leaving user-edited files alone — including files installed under the
/// previous name, which carry an older marker), and appends the Agent HQ section to the
/// repository's AGENTS.md if the marker is absent. It no longer adds the legacy
/// UserPromptSubmit hook feed; any existing managed Agent HQ hook entry is removed on
/// install, with all unrelated settings and hooks preserved. The prompt-feed endpoint and
/// <c>HookFeedService</c> stay dormant until Phase 3 removes them.
/// </summary>
public static class Installer
{
    public const string CommandVersion = "6";

    // Agent HQ's old installed hook command posts prompts to this endpoint. Match the
    // endpoint as a whole path segment so an unrelated hook with a similar URL is preserved.
    private static readonly Regex ManagedHook = new(@"/hooks/zcode/prompts(?:[?#\s]|$)", RegexOptions.Compiled);

    public static int Run(string home, string repo, string port)
    {
        var warnings = new List<string>();

        // 0. Disable the legacy prompt-feed hook before installing the receipt-led prompts:
        //    remove only Agent HQ's managed entry; never add or re-add it.
        RemoveManagedPromptHook(home);

        // 1. command pack
        var packSrc = Path.Combine(AppContext.BaseDirectory, "Commands");
        var packDest = Path.Combine(home, ".zcode", "commands", "plan");
        var copied = 0;
        if (Directory.Exists(packSrc))
        {
            Directory.CreateDirectory(packDest);
            foreach (var file in Directory.GetFiles(packSrc, "*.md"))
            {
                var dest = Path.Combine(packDest, Path.GetFileName(file));
                var ours = File.ReadAllText(file);
                if (File.Exists(dest))
                {
                    var installed = File.ReadAllText(dest);
                    if (FirstLineMarker(installed) is null && !IsLegacyMarker(installed))
                    {
                        warnings.Add($"left user-edited command alone: {Path.GetFileName(file)}");
                        continue;
                    }
                    // Ours from before the rename, but edited since: treat it like any other
                    // edited command rather than overwriting someone's change.
                    if (IsLegacyMarker(installed) && LegacyBodyEdited(installed, ours))
                    {
                        warnings.Add($"left user-edited command alone: {Path.GetFileName(file)}");
                        continue;
                    }
                }
                File.WriteAllText(dest, ours);
                copied++;
            }
        }
        else warnings.Add($"command pack not found at {packSrc}");

        // 2. AGENTS.md snippet
        var agentsPath = Path.Combine(repo, "AGENTS.md");
        var snippet = """

            <!-- agent-hq -->
            ## Development is managed via Agent HQ

            Plans live in `docs/plans/` and move through a managed lifecycle (`/plan` commands).
            Before working: read `docs/plans/lessons.md` — the repository's accumulated lessons.
            The Agent HQ MCP tools are self-describing; orient with `get_overview`.
            """;
        if (File.Exists(agentsPath))
        {
            if (!File.ReadAllText(agentsPath).Contains("<!-- agent-hq -->"))
                File.AppendAllText(agentsPath, snippet);
        }
        else
        {
            File.WriteAllText(agentsPath, "# AGENTS" + snippet);
        }

        Console.WriteLine($"Agent HQ ZCode integration installed (commands copied: {copied}; legacy UserPromptSubmit hook feed disabled).");
        foreach (var w in warnings) Console.WriteLine($"warning: {w}");
        return warnings.Count == 0 ? 0 : 2;
    }

    /// <summary>True when a hook command targets Agent HQ's legacy prompt-feed endpoint.</summary>
    internal static bool IsManagedPromptHook(string? command) =>
        !string.IsNullOrEmpty(command) && ManagedHook.IsMatch(command);

    /// <summary>
    /// Removes Agent HQ's managed <c>hooks.UserPromptSubmit</c> entry from
    /// <c>~/.zcode/settings.json</c>, leaving every other key, hook, and user hook entry
    /// untouched. Writes the file only when an entry was actually removed (so an absent or
    /// unrelated settings file is never rewritten or created). Returns true when it changed
    /// the file.
    /// </summary>
    internal static bool RemoveManagedPromptHook(string home)
    {
        var settingsPath = Path.Combine(home, ".zcode", "settings.json");
        if (!File.Exists(settingsPath)) return false;
        if (JsonNode.Parse(File.ReadAllText(settingsPath)) is not JsonObject settings) return false;
        if (settings["hooks"] is not JsonObject hooks) return false;
        if (hooks["UserPromptSubmit"] is not JsonArray submit) return false;

        var removed = 0;
        for (var i = submit.Count - 1; i >= 0; i--)
        {
            if (submit[i] is JsonObject entry && IsManagedPromptHook(entry["command"]?.ToString()))
            {
                submit.RemoveAt(i);
                removed++;
            }
        }
        if (removed == 0) return false;

        if (submit.Count == 0) hooks.Remove("UserPromptSubmit");
        if (hooks.Count == 0) settings.Remove("hooks");
        File.WriteAllText(settingsPath, settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return true;
    }

    /// <summary>True for a file installed before the rename: same marker, previous name.</summary>
    internal static bool IsLegacyMarker(string content) =>
        content.Split('\n', 2)[0].Trim().StartsWith("<!-- dev-bridge v");

    /// <summary>Body equality ignoring the marker line — the test for "nobody edited this".</summary>
    internal static bool LegacyBodyEdited(string installed, string ours) =>
        !string.Equals(AfterFirstLine(installed), AfterFirstLine(ours), StringComparison.Ordinal);

    private static string AfterFirstLine(string content) =>
        content.Contains('\n') ? content[(content.IndexOf('\n') + 1)..].ReplaceLineEndings("\n").TrimEnd() : "";

    internal static string? FirstLineMarker(string content)
    {
        var first = content.Split('\n', 2)[0].Trim();
        return first.StartsWith("<!-- agent-hq v") ? first : null;
    }
}
