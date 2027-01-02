using System.Text.RegularExpressions;
using AgentHQ.Commands.ZCode;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// Structural guard for the Phase 2b receipt-led prompt/template cutover. These tests read the
/// built copies of the 14 user-scope Commands and 6 workflow WorkflowCommands:
///   * v6 marker / frontmatter / $ARGUMENTS conventions stay intact;
///   * every template carries the shared receipt preamble (next first, NEXT GATE, WORK/RECORD/
///     WAIT/ALT/ADMIN, work-before-record, no hand-written ledger, Status: prohibition, receipt
///     authority, typing records nothing) and the explicit no-engine fallback;
///   * per-prompt stage/evidence flags match the engine contract;
///   * stale "typing already recorded" / hub-authority / hook / watcher-archive / hub-MCP-as-
///     transition claims stay gone.
/// </summary>
public class PlanPromptContractTests
{
    private static readonly string[] StateVerbs =
    {
        "abandon", "block", "defer", "done", "fail", "implement", "implemented",
        "pass", "reactivate", "review", "sendback", "start", "unblock", "verify"
    };

    private static readonly string[] WorkflowVerbs = { "abandon", "done", "implement", "review", "start", "verify" };

    private const string Preamble = """
        Run `scripts/nastv-plan-state.sh next <plan>` first. `NEXT GATE` is authoritative;
        follow its `WORK:` / `RECORD:` / `WAIT:` / `ALT:` / `ADMIN:` lines. Do not do work ahead
        of the gate and do not record a stage the gate did not name. Work first, then record with
        the printed `RECORD:` and real evidence. A missed receipt is recorded late from the printed
        command; receipts are idempotent — never hand-write `.state/<Plan-Id>.jsonl` and never
        fabricate evidence. When `WAIT:` is printed, resolve the linked record and run the printed
        `unblocked` or `reactivated`; never stage work or use an override while a wait is open.
        Never write a `Status:` line; the engine sets the mechanical `Status:` only when it archives
        the plan. The receipt ledger on main is the authority; Agent HQ remains the board until the
        Phase 3 projection. Any hub section is transitional and labelled “Legacy board refresh
        (Phase 2)”; it is never the transition. Typing this prompt records nothing; the receipt does.
        """;

    private const string Fallback = """
        If this repository has no `scripts/nastv-plan-state.sh`, the receipt path is unavailable:
        follow that repository's AGENTS.md and plan command docs and its documented board path; never
        write hub state directly.
        """;

    private static string CommandsDir => Path.Combine(AppContext.BaseDirectory, "Commands");
    private static string WorkflowsDir => Path.Combine(AppContext.BaseDirectory, "WorkflowCommands");

    private static string Collapse(string s) =>
        Regex.Replace(s.Replace("\r\n", "\n"), @"\s+", " ").Trim();

    private static void Require(string file, string content, params string[] needles)
    {
        foreach (var needle in needles)
            Assert.True(content.Contains(needle, StringComparison.Ordinal),
                $"{file}: missing required text: {needle}");
    }

    private static void Forbid(string file, string content, params string[] needles)
    {
        var collapsed = Collapse(content);
        foreach (var needle in needles)
            Assert.False(collapsed.Contains(needle, StringComparison.OrdinalIgnoreCase),
                $"{file}: contains forbidden stale text: {needle}");
    }

    [Fact]
    public void Packs_HaveExactFilesAndVersionedFrontmatter()
    {
        Assert.Equal("6", Installer.CommandVersion);
        Assert.Equal("6", WorkflowSync.CommandVersion);

        var stateFiles = Directory.GetFiles(CommandsDir, "*.md").Select(Path.GetFileName).OrderBy(n => n).ToArray();
        Assert.Equal(StateVerbs.Select(v => v + ".md").OrderBy(n => n).ToArray(), stateFiles);
        var workflowFiles = Directory.GetFiles(WorkflowsDir, "*.md").Select(Path.GetFileName).OrderBy(n => n).ToArray();
        Assert.Equal(WorkflowVerbs.Select(v => v + ".md").OrderBy(n => n).ToArray(), workflowFiles);

        foreach (var verb in StateVerbs)
        {
            var file = Path.Combine(CommandsDir, verb + ".md");
            var content = File.ReadAllText(file);
            Assert.StartsWith("<!-- agent-hq v6 -->", content);
            Assert.Contains("\ndescription: ", content);
            Assert.Contains("$ARGUMENTS", content);
            // Space-form user-scope prompts must not gain a colon name (duplicate /plan:<verb>).
            Assert.DoesNotContain("\nname:", content);
        }

        foreach (var verb in WorkflowVerbs)
        {
            var file = Path.Combine(WorkflowsDir, verb + ".md");
            var content = File.ReadAllText(file);
            Assert.StartsWith("<!-- agent-hq v6 -->", content);
            Assert.Contains($"\nname: plan:{verb}\n", content);
            Assert.Contains("\ndescription: ", content);
            Assert.Contains("\nargument-hint: ", content);
            Assert.Contains("$ARGUMENTS", content);
        }
    }

    [Fact]
    public void EveryTemplate_CarriesTheSharedReceiptPreambleAndFallback()
    {
        foreach (var file in Directory.GetFiles(CommandsDir, "*.md").Concat(Directory.GetFiles(WorkflowsDir, "*.md")))
        {
            var content = File.ReadAllText(file);
            var collapsed = Collapse(content);
            var name = Path.GetFileName(file);

            Assert.True(collapsed.Contains(Collapse(Preamble)),
                $"{name}: shared receipt preamble is missing or altered");
            Assert.True(collapsed.Contains(Collapse(Fallback)),
                $"{name}: explicit no-receipt-engine fallback is missing");
            Require(name, collapsed,
                "Legacy board refresh (Phase 2",
                "Typing this prompt records nothing; the receipt does.",
                "Never write a `Status:` line",
                "never hand-write `.state/<Plan-Id>.jsonl`",
                "NEXT GATE",
                "WORK:",
                "RECORD:",
                "WAIT:",
                "ALT:",
                "ADMIN:",
                "unblocked",
                "reactivated",
                "never stage work",
                "override while a wait is open",
                "Agent HQ remains the board until the Phase 3 projection");
        }
    }

    [Fact]
    public void EveryTemplate_ForbidsStaleHubWriterAndHookClaims()
    {
        string[] forbidden =
        {
            "already recorded `submitted",
            "already recorded `refining",
            "already moved the plan",
            "Agent HQ records the state",
            "hub database",
            "single status authority",
            "Status lives in Agent HQ",
            "status lives in Agent HQ",
            "Agent HQ watches the plans directory",
            "records the archive move itself",
            "watcher records the archive",
            "local commits on main",
            "commit locally on main",
            "commit locally, never push",
            "never push",
            "UserPromptSubmit",
            "/hooks/zcode/prompts",
            "update_plan_status",
            "record_plan_outcome",
            "set_plan_metadata",
            "triage_plan",
            "bulk_triage_plans",
            "close_archived_plan",
            "facts-carrying",
            "hook-fed",
            "the hook records",
            "run `/plan implemented`",
            "This command only enters verification",
            "never moves the plan out of",
            "Agent HQ is the status authority",
            "two spellings are one-to-one"
        };

        foreach (var file in Directory.GetFiles(CommandsDir, "*.md").Concat(Directory.GetFiles(WorkflowsDir, "*.md")))
        {
            var content = File.ReadAllText(file);
            var name = Path.GetFileName(file);
            Forbid(name, content, forbidden);

            // "Typing X already recorded/moved" claims, in any wording, are gone.
            Assert.False(Regex.IsMatch(content, @"(?is)typing[^\n]{0,120}(already (recorded|moved)|records? the (transition|stage))"),
                $"{name}: still claims typing the prompt records/moves the stage");
            // No hub MCP write is presented as the transition or evidence.
            Assert.False(Regex.IsMatch(content, @"(?:update_plan_status|record_plan_outcome|set_plan_metadata|triage_plan|bulk_triage_plans|close_archived_plan)\s*\("),
                $"{name}: contains a hub MCP transition call");
            // verifiedBy/verifiedAt may only appear as an explicit negation (pass.md).
            if (content.Contains("verifiedBy", StringComparison.OrdinalIgnoreCase))
                Assert.Contains("no `verifiedBy`/`verifiedAt` hub-MCP path", Collapse(content));
        }
    }

    [Fact]
    public void StatePrompts_CarryTheirStageAndEvidenceContract()
    {
        var required = new Dictionary<string, string[]>
        {
            ["start.md"] = new[]
            {
                "record started <plan>", "record baseline", "Worktree:", "Branch:", "Summary:",
                "User impact:", "Origin:", "docs lane", "push the branch",
                "Never record `started` for a plan that is not on main", "refinement"
            },
            ["review.md"] = new[]
            {
                "record reviewed <plan> --reviewer \"<reviewer>\" --note \"<review note>\" --verdict approved",
                "binds the reviewed contract", "needs-author", "different session", "docs lane"
            },
            ["sendback.md"] = new[]
            {
                "No receipt stage", "`sendback` records nothing", "Do not record `reviewed`",
                "re-review", "no hub-only sendback transition"
            },
            ["implement.md"] = new[]
            {
                "record implementation-started <plan>",
                "record implemented <plan> --test \"<test command>: <result>\" --clean-tree clean --implemented-by \"<implementer>\"",
                "no separate `/plan implemented` step", "Do not verify your own work", "verify-failed return"
            },
            ["implemented.md"] = new[]
            {
                "record/recovery alias", "record implemented <plan>", "--clean-tree clean",
                "Gates first", "record blocked", "Do not verify your own work"
            },
            ["verify.md"] = new[]
            {
                "record verification-started <plan> --verifier \"<verifier>\"",
                "record verify-failed <plan> --failed \"<failing criterion/test>\" --verifier \"<verifier>\"",
                "**not** `--criterion`",
                "record verified <plan> --criterion \"<criterion → test>\" --mutation \"<mutation-check result>\" --verifier \"<verifier>\" --verdict pass --writeup \"sent: <write-up link>\" --sod \"different-actor\" --implemented-by \"<implementer>\"",
                "--writeup \"skip: <reason>\"", "--repair \"<what was repaired>\"",
                "bare `--repair` is refused", "feature_writeup_record", "planId", "howToView",
                "FEATURE_WRITEUP: skip reason=", "FEATURE_WRITEUP: sent link=",
                "FEATURE_WRITEUP: sent skip reason=", "not-user-visible", "tools-missing",
                "capture-unreachable", "coordinator", "No hub-only `fixing` transition",
                "different-actor", "same-actor"
            },
            ["pass.md"] = new[]
            {
                "record-only state alias", "record verified <plan>", "feature_writeup_record",
                "planId", "howToView", "FEATURE_WRITEUP: skip reason=",
                "FEATURE_WRITEUP: sent link=", "FEATURE_WRITEUP: sent skip reason=",
                "not-user-visible", "tools-missing", "capture-unreachable", "coordinator",
                "`verifiedBy`/`verifiedAt` hub-MCP path", "Do not print a hub token."
            },
            ["fail.md"] = new[]
            {
                "record-only state alias",
                "record verify-failed <plan> --failed \"<failing criterion/test>\" --verifier \"<verifier>\"",
                "**not** `--criterion`", "--note \"<punch list>\"", "lessons.md", "novel",
                "No hub-only `fixing` transition"
            },
            ["block.md"] = new[]
            {
                "record blocked <plan> --link-type decision|outstanding|dependsOn|external --link \"<slug/path/plan>\" --reason \"<why waiting>\" --owner \"<who resolves>\"",
                "--expiry YYYY-MM-DD", "--recheck YYYY-MM-DD", "not a wait",
                "do not stage work", "override"
            },
            ["unblock.md"] = new[]
            {
                "record unblocked <plan> --reason \"<what resolved the wait>\"",
                "`--repair` only for a false hold or invalid link", "linked record",
                "No auto-unblock on a deadline", "no hub-only clear"
            },
            ["defer.md"] = new[]
            {
                "record deferred <plan> --reason \"<why>\" --owner \"<who reactivates>\" --recheck YYYY-MM-DD",
                "--until YYYY-MM-DD", "reactivated", "No further work now"
            },
            ["reactivate.md"] = new[]
            {
                "record reactivated <plan> --reason \"<why the plan resumes>\"",
                "No hub-only `deferred → refining` transition", "revival condition"
            },
            ["done.md"] = DoneRequired(),
            ["abandon.md"] = AbandonRequired()
        };

        foreach (var (file, needles) in required)
            Require(file, Collapse(File.ReadAllText(Path.Combine(CommandsDir, file))), needles);
    }

    [Fact]
    public void WorkflowPrompts_CarryTheirStageAndEvidenceContract()
    {
        var required = new Dictionary<string, string[]>
        {
            ["start.md"] = new[]
            {
                "record started <plan>", "record baseline", "plan lives on main", "docs lane",
                "Worktree:", "Branch:", "Summary:", "User impact:", "Origin:", "push the branch",
                "Never record `started` for a plan that is not on main", "different session"
            },
            ["review.md"] = new[]
            {
                "record reviewed <plan> --reviewer \"<reviewer>\" --note \"<review note>\" --verdict approved",
                "binds the reviewed contract", "needs-author", "different session", "docs lane"
            },
            ["implement.md"] = new[]
            {
                "record implementation-started <plan>",
                "record implemented <plan> --test \"<test command>: <result>\" --clean-tree clean --implemented-by \"<implementer>\"",
                "no separate `/plan implemented` step", "Do not verify your own work",
                "record blocked", "verify-failed return"
            },
            ["verify.md"] = new[]
            {
                "record verification-started <plan> --verifier \"<verifier>\"",
                "record verify-failed <plan> --failed \"<failing criterion/test>\" --verifier \"<verifier>\"",
                "**not** `--criterion`",
                "record verified <plan> --criterion \"<criterion → test>\" --mutation \"<mutation-check result>\" --verifier \"<verifier>\" --verdict pass --writeup \"sent: <write-up link>\" --sod \"different-actor\" --implemented-by \"<implementer>\"",
                "--writeup \"skip: <reason>\"", "--repair \"<what was repaired>\"",
                "bare `--repair` is refused", "feature_writeup_record", "planId", "howToView",
                "FEATURE_WRITEUP: skip reason=", "FEATURE_WRITEUP: sent link=",
                "FEATURE_WRITEUP: sent skip reason=", "not-user-visible", "tools-missing",
                "capture-unreachable", "coordinator", "No hub-only `fixing` transition",
                "different-actor", "same-actor", "mutation-check"
            },
            ["done.md"] = DoneRequired(),
            ["abandon.md"] = AbandonRequired()
        };

        foreach (var (file, needles) in required)
            Require(file, Collapse(File.ReadAllText(Path.Combine(WorkflowsDir, file))), needles);
    }

    [Fact]
    public void PreambleWithNextFirst_PrecedesEveryStageReceipt()
    {
        string[] stageReceipts =
        {
            "record started <plan>", "record reviewed <plan>", "record implementation-started <plan>",
            "record implemented <plan>", "record verification-started <plan>",
            "record verify-failed <plan>", "record verified <plan>", "record blocked <plan>",
            "record unblocked <plan>", "record deferred <plan>", "record reactivated <plan>",
            "record deployed <plan>", "record archived <plan>", "record abandoned <plan>"
        };

        foreach (var file in Directory.GetFiles(CommandsDir, "*.md").Concat(Directory.GetFiles(WorkflowsDir, "*.md")))
        {
            var collapsed = Collapse(File.ReadAllText(file));
            var name = Path.GetFileName(file);
            var nextAt = collapsed.IndexOf("Run `scripts/nastv-plan-state.sh next <plan>` first.", StringComparison.Ordinal);
            Assert.True(nextAt >= 0, $"{name}: next-first sentence missing");
            foreach (var token in stageReceipts)
            {
                var at = collapsed.IndexOf(token, StringComparison.Ordinal);
                if (at >= 0)
                    Assert.True(at > nextAt, $"{name}: stage receipt '{token}' appears before `next` first");
            }
        }
    }

    [Fact]
    public void DoneTemplates_StateDerivedDeployFactsAndManualGreenOnly()
    {
        foreach (var path in new[]
                 {
                     Path.Combine(CommandsDir, "done.md"),
                     Path.Combine(WorkflowsDir, "done.md")
                 })
        {
            var name = Path.GetFileName(path);
            var content = Collapse(File.ReadAllText(path));

            // Affirmative contract: the ledger owns the deploy result; manual deployed is green-only.
            Require(name, content,
                "docs/plans/.state/_deploy-facts.jsonl",
                "green/undeployable-by-design/red/partial",
                "land actor records no-run",
                "The gate reads that derived fact",
                "never hand-assert `--result undeployable-by-design` or `--result no-run`",
                "the engine refuses both as manual results",
                "Manual `record deployed` is a green fallback only",
                "with a real run and live probe",
                "red or partial fact is a visible wait/incident, never faked");

            // Any manual --result for a fact-derived result outside the explicit refusal is the
            // old bug: the engine refuses those inputs.
            var withoutRefusal = content.Replace(
                "never hand-assert `--result undeployable-by-design` or `--result no-run`", "");
            Assert.DoesNotContain("--result undeployable-by-design", withoutRefusal);
            Assert.DoesNotContain("--result no-run", withoutRefusal);

            Forbid(name, content,
                "use `--result undeployable-by-design`",
                "use `--result no-run`",
                "only per the real classification",
                "`undeployable-by-design`/`no-run` are the real classifications");
        }
    }

    [Fact]
    public void DoneTemplates_OpenQuietArchivePathWithoutAFalseDoneClaim()
    {
        foreach (var path in new[]
                 {
                     Path.Combine(CommandsDir, "done.md"),
                     Path.Combine(WorkflowsDir, "done.md")
                 })
        {
            var name = Path.GetFileName(path);
            var content = Collapse(File.ReadAllText(path));

            Require(name, content,
                "normal order stays `landed → deployed → archived`",
                "Quiet archive path",
                "`record archived <plan>` while `deployed` is unmet",
                "archived-incomplete (not done)",
                "derives `done` with no session",
                "Do not record a false `deployed` receipt");

            Forbid(name, content,
                "do not archive before deploy",
                "until the deploy-fact actor is proven",
                "leaves the plan active and `next` still names `deployed`",
                "next names `deployed` and reports whether");
        }
    }

    [Fact]
    public void DoneTemplates_CleanupRunsOnBothPathsAndQuietPendingStateIsReported()
    {
        foreach (var path in new[]
                 {
                     Path.Combine(CommandsDir, "done.md"),
                     Path.Combine(WorkflowsDir, "done.md")
                 })
        {
            var name = Path.GetFileName(path);
            var content = Collapse(File.ReadAllText(path));

            Require(name, content,
                "Recording `archived` while `next` names `deployed` is the single authorized exception to the \"record only the printed RECORD\" rule",
                "`next`/receipt state is authoritative",
                "Clean up the worktree and branch on both paths, after land and archive",
                "on the quiet archive path too, before stopping",
                "Never wait for `deployed`/`done`",
                "Only the legacy HQ close waits for `done`",
                "do not close it at a quiet stop",
                "Store-close is NOT automated",
                "`## Finishes` findings, problems, and features stay pending until a session runs",
                "Never claim zero leftovers while a `## Finishes` item is still open",
                "half-hour build-health auto-repair closes archived+verified HQ rows",
                "Report leftovers precisely: worktree/branch gone ✓; legacy HQ close and `## Finishes` store-close pending when the quiet path stopped before the deploy fact settled");

            Forbid(name, content,
                "Then remove the worktree and branch; confirm the leftovers are gone",
                "store-close and the legacy board close wait for the deploy fact",
                "leave store-close for when the deploy fact settles",
                "Clean up the worktree and branch after land.",
                "leftover check: worktree gone ✓ branch gone ✓ · legacy board closed ✓ · store-close done gate ✓");
        }
    }

    [Fact]
    public void Forbid_MatchesStalePhrasesSplitAcrossLineBreaks()
    {
        var ex = Assert.ThrowsAny<Exception>(() =>
            Forbid("synthetic", "stale\nphrase", "stale phrase"));
        Assert.Contains("forbidden stale text", ex.Message);
    }

    private static string[] DoneRequired() => new[]
    {
        "automatically records the `landed` receipt",
        // Negated forms: a bare "call record landed" / "run git mv" would also match the
        // sentence that forbids it, so flipping "Do not" to "Do" must fail these pins.
        "not call `record landed` as the normal path",
        "`LAND: plan-receipt=FAILED` / exit 21",
        "record-landed ... --base ...",
        "bash scripts/nastv-land.sh",
        "content-identity-changed",
        "re-verify",
        "no-receipts",
        "Manual fallback only",
        "record landed <plan> --classification deployable",
        "record landed <plan> --classification docs-only",
        // Deploy facts are derived from the committed ledger; manual deployed is green-only.
        "docs/plans/.state/_deploy-facts.jsonl",
        "green/undeployable-by-design/red/partial",
        "land actor records no-run",
        "The gate reads that derived fact",
        "never hand-assert `--result undeployable-by-design` or `--result no-run`",
        "the engine refuses both as manual results",
        "Manual `record deployed` is a green fallback only",
        "record deployed <plan> --result green --run \"<run id>\" --probe \"<live probe result>\"",
        "real run and live probe",
        "red or partial fact is a visible wait/incident, never faked",
        "record archived <plan>",
        "scripts/nastv-store-close.sh done-gate",
        "scripts/nastv-hq-close.sh close",
        // Quiet archive path is open; the normal order and the false-done guard stay.
        "normal order stays `landed → deployed → archived`",
        "Quiet archive path",
        "while `deployed` is unmet",
        "archived-incomplete (not done)",
        "derives `done` with no session",
        "Do not record a false `deployed` receipt",
        "never claim done before the deploy fact",
        // Quiet path cleanup, authorized exception, and honest pending leftovers.
        "Recording `archived` while `next` names `deployed` is the single authorized exception to the \"record only the printed RECORD\" rule",
        "`next`/receipt state is authoritative",
        "Clean up the worktree and branch on both paths, after land and archive",
        "on the quiet archive path too, before stopping",
        "Never wait for `deployed`/`done`",
        "Only the legacy HQ close waits for `done`",
        "Store-close is NOT automated",
        "Never claim zero leftovers while a `## Finishes` item is still open",
        "half-hour build-health auto-repair closes archived+verified HQ rows",
        "Report leftovers precisely: worktree/branch gone ✓; legacy HQ close and `## Finishes` store-close pending when the quiet path stopped before the deploy fact settled",
        "Do not hand-write the archive commit or run `git mv`",
        "never pre-write `Status:`",
        "mechanical `Status:`",
        "FEATURE_WRITEUP: skip reason=",
        "FEATURE_WRITEUP: sent link=",
        "FEATURE_WRITEUP: sent skip reason=",
        "coordinator",
        "Summary:",
        "User impact:",
        "Origin:",
        "legacy file watcher's archive/done adoption",
        "never a substitute for this receipt",
        "Do not print a hub token."
    };

    private static string[] AbandonRequired() => new[]
    {
        "record abandoned <plan> --reason \"<why>\" --cleanup \"<worktree/branch cleanup fact>\"",
        "Status: Abandoned",
        "engine archives",
        "Do not run `git mv`",
        "never pre-write `Status:`",
        "no hub-only abandoned",
        "legacy unbaselined",
        "terminal"
    };
}
