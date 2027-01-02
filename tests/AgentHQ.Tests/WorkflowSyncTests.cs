using AgentHQ.Commands.ZCode;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// The sync-workflow verb: installs the /plan:* workflow pack into a repository's
/// project-scope `.zcode/commands/plan/`, marker-guarded and idempotent, like the installer.
/// A repository-specific fork pack (fork marker) is authoritative and refused even under --force.
/// </summary>
public class WorkflowSyncTests : IDisposable
{
    private readonly string _repo = Path.Combine(Path.GetTempPath(), "agenthq-wfrepo-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_repo, recursive: true); } catch { }
    }

    private string DestDir => Path.Combine(_repo, ".zcode", "commands", "plan");

    [Fact]
    public void InstallsPackIntoProjectScope()
    {
        var exit = WorkflowSync.Run(_repo, force: false);
        Assert.Equal(0, exit);

        var files = Directory.GetFiles(DestDir, "*.md");
        Assert.Equal(6, files.Length);
        Assert.Equal("6", WorkflowSync.CommandVersion);
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            Assert.StartsWith($"<!-- agent-hq v{WorkflowSync.CommandVersion} -->", text);
            Assert.Contains("name: plan:", text);
        }
        // abort was renamed: the pack must not carry it under the old name.
        Assert.DoesNotContain(Path.Combine(DestDir, "abort.md"), files);
    }

    [Fact]
    public void SecondRunChangesNothing()
    {
        WorkflowSync.Run(_repo, force: false);
        var snapshot = Snapshot();
        Assert.Equal(0, WorkflowSync.Run(_repo, force: false));
        Assert.Equal(snapshot, Snapshot());
    }

    [Fact]
    public void PreservesUserAuthoredFileWithoutMarker()
    {
        Directory.CreateDirectory(DestDir);
        File.WriteAllText(Path.Combine(DestDir, "start.md"), "mine");
        File.WriteAllText(Path.Combine(DestDir, "notes.md"), "unrelated file");

        var exit = WorkflowSync.Run(_repo, force: false);

        Assert.Equal(2, exit);  // deliberate, visible partial install
        Assert.Equal("mine", File.ReadAllText(Path.Combine(DestDir, "start.md")));
        Assert.Equal("unrelated file", File.ReadAllText(Path.Combine(DestDir, "notes.md")));
        // the rest of the pack still installs
        Assert.True(File.Exists(Path.Combine(DestDir, "review.md")));
    }

    [Fact]
    public void ForceOverwritesUnmarkedFile()
    {
        Directory.CreateDirectory(DestDir);
        File.WriteAllText(Path.Combine(DestDir, "start.md"), "old abort-era template");

        var exit = WorkflowSync.Run(_repo, force: true);

        Assert.Equal(0, exit);
        Assert.StartsWith($"<!-- agent-hq v{WorkflowSync.CommandVersion} -->", File.ReadAllText(Path.Combine(DestDir, "start.md")));
    }

    [Fact]
    public void UpgradesOlderManagedPack()
    {
        Directory.CreateDirectory(DestDir);
        File.WriteAllText(Path.Combine(DestDir, "start.md"), "<!-- agent-hq v4 -->\nold generic pack\n");

        var exit = WorkflowSync.Run(_repo, force: false);

        Assert.Equal(0, exit);
        Assert.StartsWith($"<!-- agent-hq v{WorkflowSync.CommandVersion} -->", File.ReadAllText(Path.Combine(DestDir, "start.md")));
    }

    [Fact]
    public void RefusesRepoWithForkMarkedPack_EvenWithForce()
    {
        Directory.CreateDirectory(DestDir);
        var forkStart = "<!-- agent-hq-fork nastv v4 -->\n---\nname: plan:start\n---\n# NASTV authoritative pack\n";
        var forkVerify = "<!-- agent-hq-fork nastv v4 -->\n---\nname: plan:verify\n---\n# NASTV verify contract\n";
        File.WriteAllText(Path.Combine(DestDir, "start.md"), forkStart);
        File.WriteAllText(Path.Combine(DestDir, "verify.md"), forkVerify);
        var before = Snapshot();

        Assert.Equal(1, WorkflowSync.Run(_repo, force: false));
        Assert.Equal(before, Snapshot());
        // --force must not bypass the fork guard: nothing is written, not even the missing verbs.
        Assert.Equal(1, WorkflowSync.Run(_repo, force: true));
        Assert.Equal(before, Snapshot());
        Assert.False(File.Exists(Path.Combine(DestDir, "review.md")));
    }

    [Fact]
    public void RefusesRepoWhenAnyFileCarriesForkMarker()
    {
        Directory.CreateDirectory(DestDir);
        // The fork marker is in the last verb only; the whole repo sync is refused.
        File.WriteAllText(Path.Combine(DestDir, "abandon.md"), "<!-- agent-hq-fork nastv v4 -->\n# fork\n");
        var before = Snapshot();

        Assert.Equal(1, WorkflowSync.Run(_repo, force: true));
        Assert.Equal(before, Snapshot());
        Assert.False(File.Exists(Path.Combine(DestDir, "start.md")));
    }

    [Fact]
    public void RefusesRepoWhenForkMarkerHasLeadingWhitespace()
    {
        Directory.CreateDirectory(DestDir);
        // Leading blank lines/spaces before the fork marker must still be recognized (TrimStart).
        File.WriteAllText(Path.Combine(DestDir, "start.md"),
            "\n  \n\t<!-- agent-hq-fork nastv v4 -->\n# authoritative fork pack\n");
        var before = Snapshot();

        Assert.Equal(1, WorkflowSync.Run(_repo, force: true));
        Assert.Equal(before, Snapshot());
        Assert.False(File.Exists(Path.Combine(DestDir, "review.md")));
    }

    private string[] Snapshot() => Directory.GetFiles(DestDir, "*", SearchOption.AllDirectories)
        .OrderBy(p => p, StringComparer.Ordinal)
        .Select(p => $"{p}:{File.ReadAllText(p).GetHashCode().ToString()}")
        .ToArray();
}
