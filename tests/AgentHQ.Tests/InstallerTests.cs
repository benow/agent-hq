using System.Text.Json;
using AgentHQ.Commands.ZCode;
using Xunit;

namespace AgentHQ.Tests;

public class InstallerTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "agenthq-home-" + Guid.NewGuid().ToString("N"));
    private readonly string _repo = Path.Combine(Path.GetTempPath(), "agenthq-repo-" + Guid.NewGuid().ToString("N"));

    private static readonly string ManagedHookCommand =
        """curl -sf -X POST http://127.0.0.1:5317/hooks/zcode/prompts -H 'Content-Type: application/json' -d '{"session_id":"${CLAUDE_SESSION_ID}","prompt":"$PROMPT","cwd":"$CWD"}' || true""";

    public InstallerTests()
    {
        Directory.CreateDirectory(Path.Combine(_home, ".zcode"));
        Directory.CreateDirectory(_repo);
    }

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch { }
        try { Directory.Delete(_repo, recursive: true); } catch { }
    }

    [Fact]
    public void InstallsCommandsAndAgentsSnippet_WithoutAddingHook()
    {
        var settingsPath = Path.Combine(_home, ".zcode", "settings.json");
        var exit = Installer.Run(_home, _repo, "5317");
        Assert.Equal(0, exit);

        var commands = Directory.GetFiles(Path.Combine(_home, ".zcode", "commands", "plan"), "*.md");
        Assert.Equal(14, commands.Length);
        // The marker is the installer's own version (bump both together, per the commands
        // feature file): every shipped template must carry the current one.
        var marker = $"<!-- agent-hq v{Installer.CommandVersion} -->";
        Assert.Equal("6", Installer.CommandVersion);
        foreach (var file in commands)
            Assert.StartsWith(marker, File.ReadAllText(file));

        // The legacy prompt-feed hook must not be added, nor a settings.json created just to
        // hold it. The endpoint/service code lives on for Phase 3 removal.
        Assert.False(File.Exists(settingsPath), "installer must not create settings.json just to add a hook");
        Assert.Contains("<!-- agent-hq -->", File.ReadAllText(Path.Combine(_repo, "AGENTS.md")));
    }

    [Fact]
    public void RemovesManagedHook_AndPreservesUnrelatedSettingsKeysAndHooks()
    {
        var settingsPath = Path.Combine(_home, ".zcode", "settings.json");
        File.WriteAllText(settingsPath, JsonSerializer.Serialize(new
        {
            theme = "dark",
            nested = new { a = 1 },
            hooks = new
            {
                Stop = new[] { new { command = "echo bye" } },
                UserPromptSubmit = new object[]
                {
                    new { matcher = "", command = ManagedHookCommand },
                    new { matcher = "", command = "echo my own prompt hook" }
                }
            }
        }));

        Installer.Run(_home, _repo, "5317");

        var doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
        Assert.Equal("dark", doc.RootElement.GetProperty("theme").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("nested").GetProperty("a").GetInt32());
        Assert.Equal("echo bye", doc.RootElement.GetProperty("hooks").GetProperty("Stop")[0]
            .GetProperty("command").GetString());
        var submit = doc.RootElement.GetProperty("hooks").GetProperty("UserPromptSubmit").EnumerateArray().ToList();
        Assert.Single(submit);
        Assert.Equal("echo my own prompt hook", submit[0].GetProperty("command").GetString());
        Assert.DoesNotContain(ManagedHookCommand, File.ReadAllText(settingsPath));
    }

    [Fact]
    public void RemovesManagedHookWhenItIsTheOnlyHookEntry()
    {
        var settingsPath = Path.Combine(_home, ".zcode", "settings.json");
        File.WriteAllText(settingsPath, JsonSerializer.Serialize(new
        {
            hooks = new
            {
                UserPromptSubmit = new[] { new { matcher = "", command = ManagedHookCommand } }
            }
        }));

        Installer.Run(_home, _repo, "5317");

        var doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
        Assert.False(doc.RootElement.TryGetProperty("hooks", out _));
        Assert.DoesNotContain("/hooks/zcode/prompts", File.ReadAllText(settingsPath));
    }

    [Fact]
    public void PreservesUnrelatedUserHookThatMerelyContainsSimilarPath()
    {
        var settingsPath = Path.Combine(_home, ".zcode", "settings.json");
        var unrelated = "curl -sf http://127.0.0.1:5317/hooks/zcode/prompts-extra || true";
        File.WriteAllText(settingsPath, JsonSerializer.Serialize(new
        {
            hooks = new
            {
                UserPromptSubmit = new[]
                {
                    new { matcher = "", command = ManagedHookCommand },
                    new { matcher = "", command = unrelated }
                }
            }
        }));

        Installer.Run(_home, _repo, "5317");

        var doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
        var submit = doc.RootElement.GetProperty("hooks").GetProperty("UserPromptSubmit").EnumerateArray().ToList();
        Assert.Single(submit);
        Assert.Equal(unrelated, submit[0].GetProperty("command").GetString());
    }

    [Fact]
    public void ExistingSettingsWithoutManagedHookIsNotRewritten()
    {
        var settingsPath = Path.Combine(_home, ".zcode", "settings.json");
        var original = "{\n  \"theme\": \"dark\",\n  \"hooks\": {\"Stop\": [{\"command\": \"echo bye\"}]}\n}";
        File.WriteAllText(settingsPath, original);

        Installer.Run(_home, _repo, "5317");

        Assert.Equal(original, File.ReadAllText(settingsPath));
    }

    [Fact]
    public void SecondRunChangesNothing()
    {
        var settingsPath = Path.Combine(_home, ".zcode", "settings.json");
        File.WriteAllText(settingsPath, JsonSerializer.Serialize(new
        {
            theme = "dark",
            hooks = new
            {
                Stop = new[] { new { command = "echo bye" } },
                UserPromptSubmit = new[] { new { matcher = "", command = ManagedHookCommand } }
            }
        }));
        Installer.Run(_home, _repo, "5317");
        var snapshot = Snapshot();
        var agentSnapshot = File.ReadAllText(Path.Combine(_repo, "AGENTS.md"));

        Installer.Run(_home, _repo, "5317");
        Assert.Equal(snapshot, Snapshot());
        Assert.Equal(agentSnapshot, File.ReadAllText(Path.Combine(_repo, "AGENTS.md")));
    }

    [Fact]
    public void UserEditedCommandIsLeftAlone()
    {
        var dest = Path.Combine(_home, ".zcode", "commands", "plan");
        Directory.CreateDirectory(dest);
        var edited = "# my own start command\n\ncustom\n";
        File.WriteAllText(Path.Combine(dest, "start.md"), edited);

        var exit = Installer.Run(_home, _repo, "5317");
        Assert.Equal(2, exit);   // warnings
        Assert.Equal(edited, File.ReadAllText(Path.Combine(dest, "start.md")));
        // ...but the other commands are still installed (current marker, per the constant)
        Assert.StartsWith($"<!-- agent-hq v{Installer.CommandVersion} -->",
            File.ReadAllText(Path.Combine(dest, "implement.md")));
    }

    [Fact]
    public void LegacyInstallIsUpgradedNotWarnedAbout()
    {
        // What a pre-rename install looks like: same body, old marker on line one.
        var dest = Path.Combine(_home, ".zcode", "commands", "plan");
        Directory.CreateDirectory(dest);
        var packSrc = Path.Combine(AppContext.BaseDirectory, "Commands");
        var ours = File.ReadAllText(Path.Combine(packSrc, "implement.md"));
        var body = ours[ours.IndexOf('\n')..];
        File.WriteAllText(Path.Combine(dest, "implement.md"), "<!-- dev-bridge v1 -->" + body);

        var exit = Installer.Run(_home, _repo, "5317");
        Assert.Equal(0, exit);
        Assert.StartsWith($"<!-- agent-hq v{Installer.CommandVersion} -->",
            File.ReadAllText(Path.Combine(dest, "implement.md")));
    }

    [Fact]
    public void LegacyInstallWithEditedBodyIsLeftAlone()
    {
        var dest = Path.Combine(_home, ".zcode", "commands", "plan");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "start.md"), "<!-- dev-bridge v1 -->\n---\nmy tweak\n");

        var exit = Installer.Run(_home, _repo, "5317");
        Assert.Equal(2, exit);
        Assert.Contains("my tweak", File.ReadAllText(Path.Combine(dest, "start.md")));
    }

    private string Snapshot() => string.Join("\n", Directory.GetFiles(_home, "*", SearchOption.AllDirectories)
        .OrderBy(f => f)
        .Select(f => f + ":" + File.ReadAllText(f)));
}
