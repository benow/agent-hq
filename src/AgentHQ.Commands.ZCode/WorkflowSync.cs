using System.Text.RegularExpressions;

namespace AgentHQ.Commands.ZCode;

/// <summary>
/// Installs the generic colon workflow command pack (WorkflowCommands/*.md, invoked as
/// /plan:&lt;verb&gt;) into a repository's project-scope `.zcode/commands/plan/`. The overwrite
/// rules mirror the installer's: a destination carrying our version marker is upgraded, a file
/// without the marker is treated as user-authored and left alone unless --force (the documented
/// one-time cutover for repositories whose pack predates the marker).
///
/// A repository that owns a repository-specific pack (NASTV) marks its files with the fork marker
/// <c>&lt;!-- agent-hq-fork &lt;repo&gt; v&lt;N&gt; --&gt;</c>. When any fork-marked file is present,
/// the whole sync is refused (exit 1) and nothing is written — even with --force. The fork pack is
/// authoritative there; the generic master must never replace it.
/// </summary>
public static class WorkflowSync
{
    public const string CommandVersion = "6";
    private static readonly Regex Marker = new(@"^<!-- agent-hq v(\d+) -->", RegexOptions.Compiled);
    private static readonly Regex ForkMarker = new(@"^<!-- agent-hq-fork (\S+) v(\d+) -->", RegexOptions.Compiled);

    public static int Run(string repo, bool force, string? sourceDir = null)
    {
        var warnings = new List<string>();
        var src = sourceDir ?? Path.Combine(AppContext.BaseDirectory, "WorkflowCommands");
        if (!Directory.Exists(src))
        {
            Console.Error.WriteLine($"workflow command pack not found at {src}");
            return 1;
        }
        var destDir = Path.Combine(repo, ".zcode", "commands", "plan");

        // Repository-specific fork protection: a fork-marked pack is authoritative and is never
        // overwritten by the generic master, even under --force.
        if (Directory.Exists(destDir))
        {
            var forkFile = Directory.GetFiles(destDir, "*.md")
                .OrderBy(f => f, StringComparer.Ordinal)
                .FirstOrDefault(f => ForkMarker.IsMatch(File.ReadAllText(f).TrimStart()));
            if (forkFile is not null)
            {
                Console.Error.WriteLine(
                    $"refusing to sync workflow commands into {destDir}: {Path.GetFileName(forkFile)} is a repository-specific fork pack (fork marker); it is authoritative and is never replaced by sync-workflow");
                return 1;
            }
        }
        Directory.CreateDirectory(destDir);

        var installed = 0;
        var preserved = 0;
        foreach (var file in Directory.GetFiles(src, "*.md").OrderBy(f => f, StringComparer.Ordinal))
        {
            var dest = Path.Combine(destDir, Path.GetFileName(file));
            var ours = File.ReadAllText(file);
            if (File.Exists(dest))
            {
                var current = File.ReadAllText(dest);
                var version = MarkerVersion(current);
                if (version is null && !force)
                {
                    warnings.Add($"left user-authored command alone (no marker): {Path.GetFileName(dest)}");
                    preserved++;
                    continue;
                }
                if (version > MarkerVersion(ours) && !force)
                {
                    warnings.Add($"left newer command alone: {Path.GetFileName(dest)}");
                    preserved++;
                    continue;
                }
                if (current == ours)
                {
                    installed++;   // already up to date; idempotent re-run
                    continue;
                }
            }
            File.WriteAllText(dest, ours);
            installed++;
        }

        foreach (var w in warnings) Console.WriteLine($"warning: {w}");
        Console.WriteLine($"workflow commands synced to {destDir}: {installed} written, {preserved} preserved");
        // 2 = a deliberate, visible partial install (same convention as the installer).
        return preserved > 0 ? 2 : 0;
    }

    private static int? MarkerVersion(string text)
    {
        var m = Marker.Match(text.TrimStart());
        if (!m.Success) return null;
        return int.TryParse(m.Groups[1].Value, out var v) ? v : null;
    }
}