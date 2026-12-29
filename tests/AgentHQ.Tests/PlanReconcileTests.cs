using System.Diagnostics;
using System.Text.Json;
using AgentHQ.Api.Cli;
using AgentHQ.Core.Events;
using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure;
using AgentHQ.Infrastructure.Events;
using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;
using Xunit;

namespace AgentHQ.Tests;

public class OutstandingWorkParserTests
{
    [Fact]
    public void ParsesStrictFrontMatterWithBomQuotesCommentsAndKeyCase()
    {
        var md = "\uFEFF---\n"
                 + "Title: ignored\n"
                 + "Status: Open\n"
                 + "Priority: \"P1\" # inline comment\n"
                 + "PRIORITY: P0\n" // first key wins
                 + "slug: 'epg/matcher-p3-p5' # comment\n"
                 + "---\n\nBody\n";
        Assert.True(OutstandingWorkParser.TryParse("epg/matcher-p3-p5", md, out var item, out var warning));
        Assert.Null(warning);
        Assert.NotNull(item);
        Assert.Equal("epg/matcher-p3-p5", item!.SourcePath);
        Assert.Equal("epg-matcher-p3-p5", item.Slug);
        Assert.Equal(200, item.Priority);
        Assert.Equal("open", item.Status);
    }

    [Fact]
    public void PriorityValueMapsExactNumbers()
    {
        Assert.True(OutstandingWorkParser.PriorityValue("P0", out var p0));
        Assert.Equal(300, p0);
        Assert.True(OutstandingWorkParser.PriorityValue("p1", out var p1));
        Assert.Equal(200, p1);
        Assert.True(OutstandingWorkParser.PriorityValue(" P2 ", out var p2));
        Assert.Equal(100, p2);
        Assert.False(OutstandingWorkParser.PriorityValue("P3", out var bad));
        Assert.Equal(0, bad);
        Assert.False(OutstandingWorkParser.PriorityValue(null, out _));
    }

    [Fact]
    public void NonFrontMatterAtByteZeroIsSkippedSilently()
    {
        const string readme = "# README\n\n```yaml\n---\npriority: P0\n---\n```\n";
        Assert.False(OutstandingWorkParser.TryParse("README", readme, out var item, out var warning));
        Assert.Null(item);
        Assert.Null(warning);

        const string leadingText = "intro\n---\npriority: P0\n---\n";
        Assert.False(OutstandingWorkParser.TryParse("x", leadingText, out _, out var w2));
        Assert.Null(w2);
    }

    [Fact]
    public void UnterminatedFrontMatterWarnsAndSkips()
    {
        Assert.False(OutstandingWorkParser.TryParse("bad/item", "---\npriority: P1\n", out var item, out var warning));
        Assert.Null(item);
        Assert.Contains("unterminated front matter", warning);
        Assert.Contains("bad/item", warning);
    }

    [Fact]
    public void StatusClosedIsSilentOpenAndMissingAreOpenOtherStatusWarns()
    {
        Assert.False(OutstandingWorkParser.TryParse("a", "---\nstatus: closed\npriority: P0\n---\n", out _, out var w));
        Assert.Null(w);

        Assert.True(OutstandingWorkParser.TryParse("a", "---\npriority: P0\n---\n", out var missingStatus, out var wm));
        Assert.Null(wm);
        Assert.NotNull(missingStatus);

        Assert.True(OutstandingWorkParser.TryParse("a", "---\nstatus: open\npriority: P0\n---\n", out _, out _));

        Assert.False(OutstandingWorkParser.TryParse("bad/status", "---\nstatus: wip\npriority: P0\n---\n", out _, out var w3));
        Assert.Contains("bad/status", w3);
        Assert.Contains("wip", w3);
    }

    [Fact]
    public void InvalidAndMissingPriorityWarnAndSkip()
    {
        Assert.False(OutstandingWorkParser.TryParse("no/priority", "---\nstatus: open\n---\n", out _, out var w1));
        Assert.Contains("no/priority", w1);
        Assert.False(OutstandingWorkParser.TryParse("bad/priority", "---\nstatus: open\npriority: P9\n---\n", out _, out var w2));
        Assert.Contains("P9", w2);
    }

    [Fact]
    public void SlugDefaultsToFilenameStemAndHashNeedsWhitespace()
    {
        Assert.True(OutstandingWorkParser.TryParse("folder/My-Item", "---\npriority: P2\n---\n", out var item, out _));
        Assert.Equal("my-item", item!.Slug);

        // '#' not at start and not preceded by whitespace is part of the value.
        Assert.False(OutstandingWorkParser.TryParse("x", "---\nstatus: open\npriority: P1#junk\n---\n", out _, out var w));
        Assert.NotNull(w);

        // '#' at the start of the value is a comment.
        Assert.False(OutstandingWorkParser.TryParse("x", "---\nstatus: open\npriority: #P1\n---\n", out _, out _));
    }
}

public class PlanReconcilePlannerTests
{
    private static ReconcileRowInput Row(string id, string slug, string status, string path,
        long priority = 0, string? name = null, long createdAt = 1000, string contentHash = "",
        string? registeredStem = null) =>
        new(id, slug, name ?? slug, status, priority, path, contentHash, createdAt,
            registeredStem ?? ReconcilePaths.Stem(path));

    private static ReconcileRepoInput Repo(string repoId, IEnumerable<string> tree,
        IEnumerable<ReconcileRowInput> rows, IEnumerable<OutstandingItem>? items = null,
        IEnumerable<string>? local = null, string? skipReason = null, bool rootExists = true,
        string? sha = "abc123", string plansDir = "docs/plans") =>
        new(repoId, rootExists, sha, plansDir, tree.ToList(), (items ?? Array.Empty<OutstandingItem>()).ToList(),
            skipReason, rows.ToList(), local?.ToList());

    private static Dictionary<string, ReconcileRowResult> BySlug(ReconcilePlan plan) =>
        plan.Rows.ToDictionary(r => r.Slug, StringComparer.Ordinal);

    [Fact]
    public void ClassificationTableCoversEveryCategoryAndEdge()
    {
        var tree = new[]
        {
            "docs/plans/done/consistent-done.md",
            "docs/plans/done/done-at-live-path.md",
            "docs/plans/archive/archived-sub.md",
            "docs/plans/done/at-done-path.md",
            "docs/plans/dup.md",
            "docs/plans/live-sub.md",
            "docs/plans/live-implementing.md",
            "docs/plans/old/ambig.md",
            "docs/plans/older/ambig.md",
            "docs/plans/done/active-done.md",
            "docs/plans/done-live.md",
            "docs/plans/weird.md",
            "docs/plans/done/old-abandoned.md",
            "docs/plans/active-dup.md"
        };
        var rows = new[]
        {
            Row("1", "consistent-done", "done", "docs/plans/done/consistent-done.md"),
            Row("2", "done-at-live-path", "done", "docs/plans/done-at-live-path.md"),
            Row("3", "archived-sub", "submitted", "docs/plans/archived-sub.md"),
            Row("4", "at-done-path", "submitted", "docs/plans/done/at-done-path.md"),
            Row("5", "dup-a", "submitted", "docs/plans/dup.md", name: "dup plan", createdAt: 100),
            Row("6", "dup-b", "submitted", "docs/plans/dup.md", name: "dup plan", createdAt: 200),
            Row("7", "stale-live", "submitted", "docs/plans/stale-live.md"),
            Row("8", "stale-done", "done", "docs/plans/stale-done.md"),
            Row("9", "live-sub", "submitted", "docs/plans/live-sub.md"),
            Row("10", "live-implementing", "implementing", "docs/plans/live-implementing.md"),
            Row("11", "ambig", "submitted", "docs/plans/ambig.md"),
            Row("12", "active-done", "implementing", "docs/plans/done/active-done.md"),
            Row("13", "done-live", "done", "docs/plans/done-live.md"),
            Row("14", "outside", "submitted", "other/outside.md", name: "live-sub"),
            Row("15", "weird", "mystery", "docs/plans/weird.md"),
            Row("16", "old-abandoned", "abandoned", "docs/plans/done/old-abandoned.md"),
            Row("17", "active-cluster", "submitted", "docs/plans/active-dup.md",
                name: "active cluster", createdAt: 100),
            Row("18", "active-cluster-2", "implementing", "docs/plans/active-dup.md",
                name: "active cluster", createdAt: 200)
        };
        var plan = PlanReconcilePlanner.Plan([Repo("repo-a", tree, rows)]);
        var r = BySlug(plan);

        Assert.Equal((ReconcileClassification.Consistent, ReconcileActionKind.None),
            (r["consistent-done"].Classification, r["consistent-done"].Action));
        Assert.Equal("docs/plans/done/consistent-done.md", r["consistent-done"].Target);

        Assert.Equal((ReconcileClassification.ShouldBeDone, ReconcileActionKind.Repoint),
            (r["done-at-live-path"].Classification, r["done-at-live-path"].Action));
        Assert.Equal("docs/plans/done/done-at-live-path.md", r["done-at-live-path"].Target);

        Assert.Equal((ReconcileClassification.ShouldBeDone, ReconcileActionKind.MarkDone),
            (r["archived-sub"].Classification, r["archived-sub"].Action));
        Assert.Equal("docs/plans/archive/archived-sub.md", r["archived-sub"].Target);
        Assert.Equal("mark-done+repoint", r["archived-sub"].ActionLabel);

        Assert.Equal((ReconcileClassification.ShouldBeDone, ReconcileActionKind.MarkDone),
            (r["at-done-path"].Classification, r["at-done-path"].Action));
        Assert.Equal("mark-done", r["at-done-path"].ActionLabel);

        Assert.Equal((ReconcileClassification.RealOutstanding, ReconcileActionKind.None),
            (r["dup-a"].Classification, r["dup-a"].Action));
        Assert.Equal((ReconcileClassification.Duplicate, ReconcileActionKind.Abandon),
            (r["dup-b"].Classification, r["dup-b"].Action));
        Assert.Equal("reconcile: duplicate of dup-a", r["dup-b"].Reason);

        Assert.Equal((ReconcileClassification.StaleNoFile, ReconcileActionKind.Abandon),
            (r["stale-live"].Classification, r["stale-live"].Action));
        Assert.Equal("reconcile: no file on origin/main", r["stale-live"].Reason);
        Assert.Equal((ReconcileClassification.StaleNoFile, ReconcileActionKind.None),
            (r["stale-done"].Classification, r["stale-done"].Action));

        Assert.Equal((ReconcileClassification.RealOutstanding, ReconcileActionKind.None),
            (r["live-sub"].Classification, r["live-sub"].Action));
        Assert.Equal((ReconcileClassification.RealOutstanding, ReconcileActionKind.None),
            (r["live-implementing"].Classification, r["live-implementing"].Action));

        Assert.Equal((ReconcileClassification.NeedsReview, ReconcileActionKind.None),
            (r["ambig"].Classification, r["ambig"].Action));
        Assert.Null(r["ambig"].Target);
        Assert.Equal((ReconcileClassification.NeedsReview, ReconcileActionKind.None),
            (r["active-done"].Classification, r["active-done"].Action));
        Assert.Equal((ReconcileClassification.NeedsReview, ReconcileActionKind.None),
            (r["done-live"].Classification, r["done-live"].Action));
        Assert.Equal((ReconcileClassification.NeedsReview, ReconcileActionKind.None),
            (r["outside"].Classification, r["outside"].Action));
        Assert.Equal("path outside plans dir", r["outside"].Reason);
        Assert.Equal((ReconcileClassification.NeedsReview, ReconcileActionKind.None),
            (r["weird"].Classification, r["weird"].Action));
        Assert.Contains(plan.Warnings, w => w.Contains("unknown plan status 'mystery'"));

        Assert.Equal((ReconcileClassification.Consistent, ReconcileActionKind.None),
            (r["old-abandoned"].Classification, r["old-abandoned"].Action));
        Assert.Equal("already abandoned", r["old-abandoned"].Reason);

        // Active duplicate cluster: wholly needs-review, no abandons, no closure.
        foreach (var slug in new[] { "active-cluster", "active-cluster-2" })
        {
            Assert.Equal((ReconcileClassification.NeedsReview, ReconcileActionKind.None),
                (r[slug].Classification, r[slug].Action));
            Assert.Equal("active row in duplicate cluster", r[slug].Reason);
        }
        Assert.DoesNotContain(plan.Actions,
            a => a.RowId == "17" || a.RowId == "18");

        // Actions carry the expected order/shape for this snapshot.
        var staleAbandon = Assert.Single(plan.Actions,
            a => a.RowId == "7" && a.Kind == ReconcileActionKind.Abandon);
        Assert.Equal("reconcile: no file on origin/main", staleAbandon.Reason);
        var repoint = Assert.Single(plan.Actions,
            a => a.RowId == "2" && a.Kind == ReconcileActionKind.Repoint);
        Assert.Equal("docs/plans/done/done-at-live-path.md", repoint.NewFilePath);
        Assert.DoesNotContain(plan.Actions, a => a.Kind == ReconcileActionKind.SetPriority);
    }

    [Fact]
    public void SkippedRepositoriesAndUnknownRowsAreUntouched()
    {
        var plan = PlanReconcilePlanner.Plan(
        [
            Repo("missing-root", [], [Row("1", "a", "submitted", "docs/plans/a.md", priority: 77)],
                rootExists: false, skipReason: null),
            Repo("no-origin", [], [Row("2", "b", "submitted", "docs/plans/b.md", priority: 55)],
                skipReason: "no origin/main"),
            Repo("git-error", [], [Row("3", "c", "submitted", "docs/plans/c.md", priority: 44)],
                skipReason: "git error: boom"),
            Repo("ghost", [], [Row("4", "d", "submitted", "docs/plans/d.md", priority: 33)],
                skipReason: "unknown repository")
        ]);
        var r = BySlug(plan);
        Assert.Equal(ReconcileClassification.Skipped, r["a"].Classification);
        Assert.Equal("root missing", r["a"].Reason);
        Assert.Equal(77, r["a"].Priority);
        Assert.Equal(ReconcileClassification.Skipped, r["b"].Classification);
        Assert.Equal("no origin/main", r["b"].Reason);
        Assert.Equal(ReconcileClassification.Skipped, r["c"].Classification);
        Assert.Equal("git error: boom", r["c"].Reason);
        Assert.Equal(ReconcileClassification.Skipped, r["d"].Classification);
        Assert.Equal("unknown repository", r["d"].Reason);
        Assert.All(r.Values, x => Assert.Equal(ReconcileActionKind.None, x.Action));
        Assert.Empty(plan.Actions);
        Assert.Equal(4, plan.Warnings.Count(w => w.Contains("skipped:")));
        Assert.Contains(plan.Warnings, w => w.Contains("missing-root") && w.Contains("root missing"));
        Assert.Contains(plan.Warnings, w => w.Contains("unknown repository"));
    }

    [Fact]
    public void EpgTriplePicksBaseSubmittedOverDoneSuffixesAndDoesNotClobberArchivedHistory()
    {
        var path = "docs/plans/done/epg-matcher.md";
        var plan = PlanReconcilePlanner.Plan(
        [
            Repo("repo-a", [path],
            [
                Row("id-base", "epg-matcher", "submitted", path, name: "epg", createdAt: 100),
                Row("id-2", "epg-matcher-2", "done", path, name: "epg", createdAt: 200),
                Row("id-3", "epg-matcher-3", "done", path, name: "epg", createdAt: 300)
            ])
        ]);
        var r = BySlug(plan);
        Assert.Equal((ReconcileClassification.ShouldBeDone, ReconcileActionKind.MarkDone),
            (r["epg-matcher"].Classification, r["epg-matcher"].Action));
        Assert.Equal("mark-done", r["epg-matcher"].ActionLabel); // path already at destination
        Assert.Equal((ReconcileClassification.Duplicate, ReconcileActionKind.Abandon),
            (r["epg-matcher-2"].Classification, r["epg-matcher-2"].Action));
        Assert.Equal("reconcile: duplicate of epg-matcher", r["epg-matcher-2"].Reason);
        Assert.Equal("reconcile: duplicate of epg-matcher", r["epg-matcher-3"].Reason);

        // Duplicate abandons run before the canonical mark-done.
        Assert.Equal(
            [ReconcileActionKind.Abandon, ReconcileActionKind.Abandon, ReconcileActionKind.MarkDone],
            plan.Actions.Select(a => a.Kind).ToList());
        Assert.Equal("id-base", plan.Actions[^1].RowId);
    }

    [Fact]
    public void ChatInjectExactSuffixedDoneRowWinsOverStaleBase()
    {
        var plan = PlanReconcilePlanner.Plan(
        [
            Repo("repo-a", ["docs/plans/done/chat-inject.md"],
            [
                Row("base", "chat-inject", "submitted", "docs/plans/chat-inject.md",
                    name: "chat inject", createdAt: 100),
                Row("suffix", "chat-inject-2", "done", "docs/plans/done/chat-inject.md",
                    name: "chat inject", createdAt: 200)
            ])
        ]);
        var r = BySlug(plan);
        Assert.Equal((ReconcileClassification.Consistent, ReconcileActionKind.None),
            (r["chat-inject-2"].Classification, r["chat-inject-2"].Action));
        Assert.Equal((ReconcileClassification.Duplicate, ReconcileActionKind.Abandon),
            (r["chat-inject"].Classification, r["chat-inject"].Action));
        Assert.Equal("reconcile: duplicate of chat-inject-2", r["chat-inject"].Reason);
    }

    [Fact]
    public void ContentHashClusterPicksRealRowOverMissingSymlinkRows()
    {
        const string hash = "same-content-hash";
        var plan = PlanReconcilePlanner.Plan(
        [
            Repo("repo-a", ["docs/plans/conversation-enhancements-etc.md"],
            [
                Row("real", "conversation-enhancements-etc", "submitted",
                    "docs/plans/conversation-enhancements-etc.md", contentHash: hash),
                Row("sym1", "conv-symlink-a", "submitted", "docs/plans/conv-symlink-a.md",
                    name: "symlink a", contentHash: hash),
                Row("sym2", "conv-symlink-b", "submitted", "docs/plans/conv-symlink-b.md",
                    name: "symlink b", contentHash: hash)
            ])
        ]);
        var r = BySlug(plan);
        Assert.Equal(ReconcileClassification.RealOutstanding, r["conversation-enhancements-etc"].Classification);
        Assert.Equal(ReconcileClassification.Duplicate, r["conv-symlink-a"].Classification);
        Assert.Equal("reconcile: duplicate of conversation-enhancements-etc", r["conv-symlink-a"].Reason);
        Assert.Equal("reconcile: duplicate of conversation-enhancements-etc", r["conv-symlink-b"].Reason);
    }

    [Fact]
    public void MusicEnhancementsClusterRepointsToFinishedPathHeldByAbandonedDuplicate()
    {
        var tree = new[] { "docs/plans/done/music-enhancements.md" };
        var plan = PlanReconcilePlanner.Plan(
        [
            Repo("repo-a", tree,
            [
                Row("base", "music-enhancements", "submitted", "docs/plans/music-enhancements.md",
                    name: "music enhancements", createdAt: 100),
                Row("suffix", "music-enhancements-2", "done", "docs/plans/old/music-enhancements.md",
                    name: "music enhancements", createdAt: 200),
                Row("abandoned", "music-enhancements-3", "abandoned",
                    "docs/plans/done/music-enhancements.md", name: "music enhancements", createdAt: 300)
            ], local: tree)
        ]);
        var r = BySlug(plan);
        Assert.Equal((ReconcileClassification.ShouldBeDone, ReconcileActionKind.MarkDone),
            (r["music-enhancements"].Classification, r["music-enhancements"].Action));
        Assert.Equal("mark-done+repoint", r["music-enhancements"].ActionLabel);
        Assert.Equal("docs/plans/done/music-enhancements.md", r["music-enhancements"].Target);
        Assert.Equal((ReconcileClassification.Duplicate, ReconcileActionKind.Abandon),
            (r["music-enhancements-2"].Classification, r["music-enhancements-2"].Action));
        Assert.Equal("reconcile: duplicate of music-enhancements", r["music-enhancements-2"].Reason);
        Assert.Equal((ReconcileClassification.Consistent, ReconcileActionKind.None),
            (r["music-enhancements-3"].Classification, r["music-enhancements-3"].Action));
        Assert.Equal("already abandoned", r["music-enhancements-3"].Reason);

        var action = Assert.Single(plan.Actions, a => a.RowId == "base");
        Assert.Equal(ReconcileActionKind.MarkDone, action.Kind);
        Assert.Equal("docs/plans/done/music-enhancements.md", action.NewFilePath);
    }

    [Fact]
    public void ActiveDuplicateClusterGuardPreventsBaseSlugFromClosingLiveWork()
    {
        var donePath = "docs/plans/done/guard.md";
        var plan = PlanReconcilePlanner.Plan(
        [
            Repo("repo-a", [donePath],
            [
                Row("base", "guard", "submitted", donePath, name: "guard", createdAt: 100),
                Row("suffix", "guard-2", "implementing", "docs/plans/guard.md",
                    name: "guard", createdAt: 200)
            ])
        ]);
        var r = BySlug(plan);
        foreach (var slug in new[] { "guard", "guard-2" })
        {
            Assert.Equal((ReconcileClassification.NeedsReview, ReconcileActionKind.None),
                (r[slug].Classification, r[slug].Action));
            Assert.Equal("active row in duplicate cluster", r[slug].Reason);
        }
        Assert.Empty(plan.Actions);
    }

    [Fact]
    public void ProgressRankDecidesWhenBothSlugsAreBases()
    {
        var plan = PlanReconcilePlanner.Plan(
        [
            Repo("repo-a", ["docs/plans/shared.md"],
            [
                Row("sub", "sub-alpha", "submitted", "docs/plans/shared.md",
                    name: "shared plan", createdAt: 100),
                Row("ref", "ref-beta", "refining", "docs/plans/shared.md",
                    name: "shared plan", createdAt: 200)
            ])
        ]);
        var r = BySlug(plan);
        Assert.Equal(ReconcileClassification.RealOutstanding, r["ref-beta"].Classification);
        Assert.Equal(ReconcileClassification.Duplicate, r["sub-alpha"].Classification);
        Assert.Equal("reconcile: duplicate of ref-beta", r["sub-alpha"].Reason);
    }

    [Fact]
    public void EarliestCreatedThenSlugThenIdBreakTies()
    {
        var planA = PlanReconcilePlanner.Plan(
        [
            Repo("repo-a", ["docs/plans/tie.md"],
            [
                Row("id-b-newer", "tie-b", "submitted", "docs/plans/tie.md",
                    name: "tie", createdAt: 200),
                Row("id-a-older", "tie-a", "submitted", "docs/plans/tie.md",
                    name: "tie", createdAt: 100)
            ])
        ]);
        var rA = BySlug(planA);
        Assert.Equal(ReconcileClassification.RealOutstanding, rA["tie-a"].Classification);
        Assert.Equal(ReconcileClassification.Duplicate, rA["tie-b"].Classification);

        var planB = PlanReconcilePlanner.Plan(
        [
            Repo("repo-a", ["docs/plans/tie.md"],
            [
                Row("id-z", "same-slug", "submitted", "docs/plans/tie.md", name: "tie", createdAt: 100),
                Row("id-a", "same-slug", "submitted", "docs/plans/tie.md", name: "tie", createdAt: 100)
            ])
        ]);
        var byId = planB.Rows.ToDictionary(x => x.RowId, StringComparer.Ordinal);
        // Same slug, progress, created and name: the smaller id wins the total order.
        Assert.Equal(ReconcileClassification.RealOutstanding, byId["id-a"].Classification);
        Assert.Equal(ReconcileClassification.Duplicate, byId["id-z"].Classification);
        Assert.Equal("reconcile: duplicate of same-slug", byId["id-z"].Reason);

        var planC = PlanReconcilePlanner.Plan(
        [
            Repo("repo-a", ["docs/plans/tie.md"],
            [
                Row("id-b", "bbb-slug", "submitted", "docs/plans/tie.md", name: "tie", createdAt: 100),
                Row("id-a", "aaa-slug", "submitted", "docs/plans/tie.md", name: "tie", createdAt: 100)
            ])
        ]);
        var rC = BySlug(planC);
        // Same progress, created and name, both base slugs: the smaller slug wins.
        Assert.Equal(ReconcileClassification.RealOutstanding, rC["aaa-slug"].Classification);
        Assert.Equal(ReconcileClassification.Duplicate, rC["bbb-slug"].Classification);
        Assert.Equal("reconcile: duplicate of aaa-slug", rC["bbb-slug"].Reason);
    }

    [Fact]
    public void PriorityMappingAndMatchingEdges()
    {
        var tree = new[]
        {
            "docs/plans/done/epg-matcher-p3-p5.md",
            "docs/plans/done/dest-stem.md",
            "docs/plans/reg-file.md",
            "docs/plans/tie-me.md",
            "docs/plans/unmatched.md",
            "docs/plans/zero.md"
        };
        var items = new List<OutstandingItem>
        {
            // Matches epg-matcher-p3-p5 by normalized slug (from front matter).
            new("epg/matcher-p3-p5", "epg-matcher-p3-p5", 200, "open"),
            // Matches dest-stem by destination filename stem.
            new("folder/dest-stem", "different-slug", 100, "open"),
            // Matches reg-file by registered filename stem.
            new("a/whatever", "reg-file", 100, "open"),
            // Two matches for tie-me: same priority, lexicographically smallest item slug wins.
            new("sub/tie-me", "zzz-alias", 200, "open"),
            new("other/tie-me", "aaa-alias", 200, "open"),
            // Matches nothing.
            new("other/x", "unmatched-other", 300, "open")
        };
        var rows = new[]
        {
            Row("1", "epg-matcher-p3-p5", "done", "docs/plans/done/epg-matcher-p3-p5.md"),
            Row("2", "mystery-row", "done", "docs/plans/done/dest-stem.md",
                registeredStem: "dest-stem"),
            Row("3", "some-slug", "submitted", "docs/plans/reg-file.md",
                registeredStem: "reg-file"),
            Row("4", "tie-me", "submitted", "docs/plans/tie-me.md"),
            Row("5", "unmatched", "submitted", "docs/plans/unmatched.md", priority: 10),
            Row("6", "zero", "submitted", "docs/plans/zero.md", priority: 0)
        };
        var plan = PlanReconcilePlanner.Plan([Repo("repo-a", tree, rows, items)]);
        var r = BySlug(plan);
        var actions = plan.Actions.Where(a => a.Kind == ReconcileActionKind.SetPriority)
            .ToDictionary(a => a.RowId);

        Assert.Equal(200, r["epg-matcher-p3-p5"].Priority);
        Assert.True(r["epg-matcher-p3-p5"].SetsPriority); // done rows receive priority too
        Assert.Equal("outstanding-work P1=200: epg/matcher-p3-p5",
            r["epg-matcher-p3-p5"].PriorityReason);
        Assert.Equal("epg/matcher-p3-p5", actions["1"].MatchedOutstanding);

        Assert.Equal(100, r["mystery-row"].Priority);
        Assert.True(r["mystery-row"].SetsPriority);
        Assert.Equal(100, r["some-slug"].Priority);

        Assert.Equal(200, r["tie-me"].Priority);
        Assert.Equal("outstanding-work P1=200: other/tie-me", r["tie-me"].PriorityReason);
        Assert.Equal("other/tie-me", actions["4"].MatchedOutstanding);

        Assert.Equal(0, r["unmatched"].Priority);
        Assert.True(r["unmatched"].SetsPriority);
        Assert.Equal("no open outstanding-work match", r["unmatched"].PriorityReason);
        Assert.Equal(0, r["zero"].Priority);
        Assert.False(r["zero"].SetsPriority);
        Assert.DoesNotContain(plan.Actions, a => a.RowId == "6");
    }

    [Fact]
    public void MultipleMatchesPickHighestMappedValue()
    {
        var items = new[]
        {
            new OutstandingItem("a/one", "winner", 200, "open"),
            new OutstandingItem("b/two", "winner", 300, "open"),
            new OutstandingItem("c/three", "winner", 100, "open")
        };
        var rows = new[] { Row("1", "winner", "submitted", "docs/plans/winner.md") };
        var plan = PlanReconcilePlanner.Plan(
            [Repo("repo-a", ["docs/plans/winner.md"], rows, items)]);
        var row = BySlug(plan)["winner"];
        Assert.Equal(300, row.Priority);
        Assert.Equal("outstanding-work P0=300: b/two", row.PriorityReason);
    }

    [Fact]
    public void PathOutsidePlansDirIsNeedsReviewNotAbandoned()
    {
        var plan = PlanReconcilePlanner.Plan(
            [Repo("repo-a", [], [Row("1", "outside", "submitted", "docs/other/x.md")])]);
        var row = BySlug(plan)["outside"];
        Assert.Equal(ReconcileClassification.NeedsReview, row.Classification);
        Assert.Equal(ReconcileActionKind.None, row.Action);
        Assert.Equal("path outside plans dir", row.Reason);
        Assert.Empty(plan.Actions);
    }
}

/// <summary>Temp git checkout for reconcile integration tests (no network; origin/main is a local ref).</summary>
internal sealed class ReconcileGitRepo : IDisposable
{
    public string Root { get; }

    public ReconcileGitRepo()
    {
        Root = Path.Combine(Path.GetTempPath(), "agenthq-reconcile-git-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Git("init", "-q");
        Git("config", "user.email", "test@example.com");
        Git("config", "user.name", "Reconcile Test");
        Git("config", "commit.gpgsign", "false");
        Git("checkout", "-q", "-b", "main");
    }

    public void Write(string rel, string content)
    {
        var path = Path.Combine(Root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public void DeleteWorking(string rel) => File.Delete(Path.Combine(Root, rel));

    public void Commit(string message = "commit")
    {
        Git("add", "-A");
        Git("commit", "-q", "-m", message);
    }

    public void SetOriginMain() => Git("update-ref", "refs/remotes/origin/main", "HEAD");

    public string GitOut(params string[] args) => Run(args).Stdout.Trim();

    public (int Exit, string Stdout, string Stderr) Run(params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(10_000);
        return (p.ExitCode, stdout, stderr);
    }

    private void Git(params string[] args)
    {
        var result = Run(args);
        if (result.Exit != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {result.Stderr}");
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

internal sealed class ReconcileTempStore : IDisposable
{
    public string DbPath { get; }
    public AgentHqDb Db { get; }
    public EventStore Events { get; }
    public RepositoryStore Repos { get; }
    public PlanStore Plans { get; }
    public PlanService Service { get; }
    public PlanReconcileService Reconcile { get; }

    public ReconcileTempStore()
    {
        DbPath = Path.Combine(Path.GetTempPath(), "agenthq-reconcile-db-" + Guid.NewGuid().ToString("N") + ".sqlite");
        Db = new AgentHqDb(DbPath);
        Db.Migrate();
        Events = new EventStore(Db);
        Repos = new RepositoryStore(Db);
        Plans = new PlanStore(Db);
        Service = new PlanService(Plans, Repos, Events);
        Reconcile = new PlanReconcileService(Plans, Repos, Events, Service);
    }

    public async Task<RepositoryRow> RegisterAsync(string rootPath, string? plansDir = null) =>
        await Repos.RegisterAsync(rootPath, "zcode", null, plansDir: plansDir ?? "docs/plans");

    public async Task<PlanRow> SeedAsync(RepositoryRow repo, string slug, string status, string relPath,
        long priority = 0, string? name = null, string? contentHash = null, long createdAt = 1000)
    {
        var row = new PlanRow
        {
            Id = Guid.NewGuid().ToString("N"),
            Slug = slug,
            Name = name ?? slug,
            RepositoryId = repo.Id,
            FilePath = Path.Combine(repo.RootPath, relPath),
            Status = status,
            Priority = priority,
            ContentHash = contentHash ?? ("hash-" + slug),
            Checked = 0,
            Total = 0,
            Version = 1,
            CreatedAt = createdAt,
            UpdatedAt = createdAt
        };
        await Plans.InsertAsync(row);
        return row;
    }

    public async Task<JsonElement> EventsOfTypeAsync(string type) =>
        JsonSerializer.SerializeToElement(
            (await Events.ReadSinceAsync(0, [type])).Select(e => e.Payload).ToList(),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

    public void Dispose()
    {
        try { File.Delete(DbPath); }
        catch (IOException) { }
    }
}

public class PlanReconcileIntegrationTests
{
    [Fact]
    public async Task OriginMainBoundaryClassificationAndSkippedRepos()
    {
        using var git = new ReconcileGitRepo();
        git.Write("docs/plans/live.md", "# Live\n");
        git.Write("docs/plans/done/moved.md", "# Moved\n");
        git.Write("docs/plans/done/absent-local.md", "# Absent\n");
        git.Commit("init");
        git.SetOriginMain();
        git.DeleteWorking("docs/plans/live.md");            // on origin/main, absent from working tree
        git.DeleteWorking("docs/plans/done/absent-local.md"); // ditto
        git.Write("docs/plans/worktree-only.md", "# Only local\n"); // not committed
        git.Write("docs/plans/head-only.md", "# Ahead of origin/main\n");
        git.Commit("head-only commit"); // HEAD is ahead of origin/main

        using var store = new ReconcileTempStore();
        var repo = await store.RegisterAsync(git.Root);
        var live = await store.SeedAsync(repo, "live-on-origin", "submitted", "docs/plans/live.md");
        var worktreeOnly = await store.SeedAsync(repo, "worktree-only", "submitted", "docs/plans/worktree-only.md");
        var moved = await store.SeedAsync(repo, "moved-done", "done", "docs/plans/moved.md");
        var absent = await store.SeedAsync(repo, "absent-done", "done", "docs/plans/absent-local.md");
        var headOnly = await store.SeedAsync(repo, "head-only", "submitted", "docs/plans/head-only.md");

        // A repo without origin/main and a repo with a missing root are skipped, untouched.
        using var noOrigin = new ReconcileGitRepo();
        noOrigin.Write("docs/plans/x.md", "# X\n");
        noOrigin.Commit("init");
        var noOriginRepo = await store.RegisterAsync(noOrigin.Root);
        var noOriginRow = await store.SeedAsync(noOriginRepo, "x", "submitted", "docs/plans/x.md", priority: 88);

        var missingRootPath = Path.Combine(Path.GetTempPath(), "agenthq-reconcile-missing-" + Guid.NewGuid().ToString("N"));
        var missingRootRepo = await store.RegisterAsync(missingRootPath);
        var missingRow = await store.SeedAsync(missingRootRepo, "missing", "submitted", "docs/plans/missing.md", priority: 77);

        var plan = await store.Reconcile.BuildReportAsync();
        var rows = plan.Rows.ToDictionary(r => r.Slug, StringComparer.Ordinal);

        // origin/main is the source, never the working tree:
        Assert.Equal(ReconcileClassification.RealOutstanding, rows["live-on-origin"].Classification);
        Assert.Equal(ReconcileClassification.StaleNoFile, rows["worktree-only"].Classification);
        Assert.Equal(ReconcileActionKind.Abandon, rows["worktree-only"].Action);
        // HEAD is ahead of origin/main: a committed file not on origin/main is still stale.
        Assert.Equal(ReconcileClassification.StaleNoFile, rows["head-only"].Classification);
        Assert.Equal(ReconcileActionKind.Abandon, rows["head-only"].Action);

        // resolves on origin/main even without a local file; re-point needs the local target.
        Assert.Equal(ReconcileClassification.ShouldBeDone, rows["moved-done"].Classification);
        Assert.Equal(ReconcileActionKind.Repoint, rows["moved-done"].Action);
        Assert.Contains(plan.Actions, a => a.RowId == moved.Id && a.NewFilePath == "docs/plans/done/moved.md");

        Assert.Equal(ReconcileClassification.ShouldBeDone, rows["absent-done"].Classification);
        Assert.Equal(ReconcileActionKind.None, rows["absent-done"].Action);
        Assert.Equal("destination not present in working tree; path left unchanged", rows["absent-done"].Reason);
        Assert.Contains(plan.Warnings, w => w.Contains("absent-done") && w.Contains("destination docs/plans/done/absent-local.md not present"));

        // skipped repositories: no actions, priorities untouched.
        Assert.Equal(ReconcileClassification.Skipped, rows["x"].Classification);
        Assert.Equal("no origin/main", rows["x"].Reason);
        Assert.Equal(ReconcileClassification.Skipped, rows["missing"].Classification);
        Assert.Equal("root missing", rows["missing"].Reason);
        Assert.DoesNotContain(plan.Actions, a => a.RowId == noOriginRow.Id || a.RowId == missingRow.Id);
        Assert.Contains(plan.Warnings, w => w.Contains(noOriginRepo.Id) && w.Contains("no origin/main"));
        Assert.Contains(plan.Warnings, w => w.Contains(missingRootRepo.Id) && w.Contains("root missing"));
        await store.Reconcile.ApplyAsync(plan);
        Assert.Equal("submitted", (await store.Plans.GetAsync(noOriginRow.Id))!.Status);
        Assert.Equal(88, (await store.Plans.GetAsync(noOriginRow.Id))!.Priority);
        Assert.Equal("submitted", (await store.Plans.GetAsync(missingRow.Id))!.Status);
        Assert.Equal(77, (await store.Plans.GetAsync(missingRow.Id))!.Priority);
        _ = live; _ = worktreeOnly; _ = absent; _ = headOnly;
    }

    [Fact]
    public async Task UnreadableOutstandingQueueSkipsRepoAndLeavesPrioritiesUntouched()
    {
        using var git = new ReconcileGitRepo();
        git.Write("docs/plans/live.md", "# Live\n");
        git.Write("docs/outstanding-work/item.md", "---\nstatus: open\npriority: P0\nslug: live\n---\n");
        git.Commit("init");
        git.SetOriginMain();
        var blob = git.GitOut("rev-parse", "origin/main:docs/outstanding-work/item.md");
        var objectPath = Path.Combine(git.Root, ".git", "objects", blob[..2], blob[2..]);
        File.Delete(objectPath); // corrupt only the blob: ls-tree still works, git show fails

        using var store = new ReconcileTempStore();
        var repo = await store.RegisterAsync(git.Root);
        var row = await store.SeedAsync(repo, "live", "submitted", "docs/plans/live.md", priority: 123);

        var plan = await store.Reconcile.BuildReportAsync();
        var result = plan.Rows.Single(r => r.Slug == "live");
        Assert.Equal(ReconcileClassification.Skipped, result.Classification);
        Assert.StartsWith("git error:", result.Reason);
        Assert.Empty(plan.Actions);
        Assert.Contains(plan.Warnings, w => w.Contains(repo.Id) && w.Contains("skipped:"));

        var apply = await store.Reconcile.ApplyAsync(plan);
        Assert.Equal(0, apply.Applied);
        Assert.Equal(0, apply.Failed);
        var after = (await store.Plans.GetAsync(row.Id))!;
        Assert.Equal("submitted", after.Status);
        Assert.Equal(123, after.Priority);
    }

    [Fact]
    public async Task AbsentOutstandingDirZeroesPrioritiesWithEvent()
    {
        using var git = new ReconcileGitRepo();
        git.Write("docs/plans/live.md", "# Live\n");
        git.Commit("init");
        git.SetOriginMain();

        using var store = new ReconcileTempStore();
        var repo = await store.RegisterAsync(git.Root);
        var row = await store.SeedAsync(repo, "live", "submitted", "docs/plans/live.md", priority: 250);

        var plan = await store.Reconcile.BuildReportAsync();
        var result = plan.Rows.Single(r => r.Slug == "live");
        Assert.Equal(ReconcileClassification.RealOutstanding, result.Classification);
        Assert.Equal(0, result.Priority);
        Assert.True(result.SetsPriority);
        Assert.Equal("set-priority", result.ActionLabel);
        Assert.Equal("no open outstanding-work match", result.PriorityReason);
        var action = Assert.Single(plan.Actions, a => a.Kind == ReconcileActionKind.SetPriority);
        Assert.Equal("no open outstanding-work match", action.Reason);
        Assert.Null(action.MatchedOutstanding);

        var apply = await store.Reconcile.ApplyAsync(plan);
        Assert.Equal(1, apply.Applied);
        Assert.Equal(0, apply.Failed);
        Assert.Equal(0, (await store.Plans.GetAsync(row.Id))!.Priority);

        var events = await store.EventsOfTypeAsync(EventTypes.PlanReconciled);
        var evt = Assert.Single(events.EnumerateArray());
        Assert.Equal(row.Id, evt.GetProperty("planId").GetString());
        Assert.Equal("live", evt.GetProperty("slug").GetString());
        Assert.Equal(repo.Id, evt.GetProperty("repositoryId").GetString());
        Assert.Equal(0, evt.GetProperty("priority").GetInt64());
        Assert.Equal(250, evt.GetProperty("previousPriority").GetInt64());
        Assert.False(evt.TryGetProperty("matchedOutstanding", out _)); // null omitted
        Assert.Equal("no open outstanding-work match", evt.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task ApplyCorrectsLedgerThroughPlanServiceAndIsIdempotent()
    {
        using var git = new ReconcileGitRepo();
        git.Write("docs/plans/dup.md", "# Dup\n");
        git.Write("docs/plans/done/moved-plan.md", "# Moved plan\nUser impact: moved work lands\nOrigin: reconcile test\n\n## Steps\n- [x] one\n");
        git.Write("docs/plans/done/epg-matcher-p3-p5.md", "# Epg\n");
        git.Write("docs/plans/done/to-move-target.md", "# To move\n");
        git.Write("docs/outstanding-work/epg/matcher-p3-p5.md",
            "---\nstatus: open\npriority: P1\nslug: epg/matcher-p3-p5\n---\n");
        git.Commit("init");
        git.SetOriginMain();

        using var store = new ReconcileTempStore();
        var repo = await store.RegisterAsync(git.Root);
        var dupA = await store.SeedAsync(repo, "dup-a", "submitted", "docs/plans/dup.md",
            name: "dup plan", createdAt: 100);
        var dupB = await store.SeedAsync(repo, "dup-b", "submitted", "docs/plans/dup.md",
            name: "dup plan", createdAt: 200);
        var moved = await store.SeedAsync(repo, "moved-plan", "submitted", "docs/plans/moved-plan.md",
            createdAt: 100);
        var stale = await store.SeedAsync(repo, "stale", "submitted", "docs/plans/stale.md", createdAt: 100);
        var epg = await store.SeedAsync(repo, "epg-matcher-p3-p5", "done",
            "docs/plans/done/epg-matcher-p3-p5.md", createdAt: 100);
        var toMove = await store.SeedAsync(repo, "to-move", "done", "docs/plans/to-move-target.md",
            createdAt: 100, contentHash: "old-hash");

        var snapshotBefore = await SnapshotAsync(store);
        var plan = await store.Reconcile.BuildReportAsync();
        var snapshotAfterReport = await SnapshotAsync(store);
        Assert.Equal(snapshotBefore, snapshotAfterReport); // dry-run report mutates nothing

        var rows = plan.Rows.ToDictionary(r => r.Slug, StringComparer.Ordinal);
        Assert.Equal(ReconcileClassification.RealOutstanding, rows["dup-a"].Classification);
        Assert.Equal(ReconcileClassification.Duplicate, rows["dup-b"].Classification);
        Assert.Equal(ReconcileClassification.ShouldBeDone, rows["moved-plan"].Classification);
        Assert.Equal(ReconcileClassification.StaleNoFile, rows["stale"].Classification);
        Assert.Equal(ReconcileClassification.Consistent, rows["epg-matcher-p3-p5"].Classification);
        Assert.Equal(ReconcileClassification.ShouldBeDone, rows["to-move"].Classification);
        Assert.Equal(ReconcileActionKind.Repoint, rows["to-move"].Action);

        var apply = await store.Reconcile.ApplyAsync(plan);
        Assert.Equal(0, apply.Failed);
        Assert.True(apply.Applied >= 5);

        // Statuses through the real state machine.
        Assert.Equal("abandoned", (await store.Plans.GetAsync(dupB.Id))!.Status);
        Assert.Equal("abandoned", (await store.Plans.GetAsync(stale.Id))!.Status);
        var movedAfter = (await store.Plans.GetAsync(moved.Id))!;
        Assert.Equal("done", movedAfter.Status);
        Assert.EndsWith("docs/plans/done/moved-plan.md", movedAfter.FilePath);
        Assert.Equal(1, movedAfter.Checked);
        Assert.Equal("submitted", (await store.Plans.GetAsync(dupA.Id))!.Status);
        Assert.Equal(200, (await store.Plans.GetAsync(epg.Id))!.Priority);
        var toMoveAfter = (await store.Plans.GetAsync(toMove.Id))!;
        Assert.Equal("done", toMoveAfter.Status);
        Assert.EndsWith("docs/plans/done/to-move-target.md", toMoveAfter.FilePath);
        Assert.NotEqual("old-hash", toMoveAfter.ContentHash);
        Assert.Empty(await store.Plans.HistoryAsync(toMove.Id)); // re-point only, no status move

        // History rows: abandons via /plan abandon; mark-done via reconcile; actor type reconcile.
        // A duplicate-cluster abandon also records the supersession edge (metadata row) to its
        // canonical successor (R3 abandon-sweep supersession).
        var dupHistory = await store.Plans.HistoryAsync(dupB.Id);
        Assert.Equal(2, dupHistory.Count);
        var dupH = dupHistory.Single(h => h.Command == "/plan abandon");
        Assert.Equal("submitted", dupH.FromStatus);
        Assert.Equal("abandoned", dupH.ToStatus);
        Assert.Equal("reconcile", dupH.ActorType);
        Assert.Null(dupH.ActorSessionId);
        Assert.Equal("/plan abandon", dupH.Command);
        Assert.Null(dupH.GitHead);
        Assert.Equal("reconcile: duplicate of dup-a", dupH.Note);
        var dupLinkH = dupHistory.Single(h => h.Command == "metadata");
        Assert.Equal("abandoned", dupLinkH.FromStatus);
        Assert.Equal("abandoned", dupLinkH.ToStatus);
        Assert.Equal("reconcile", dupLinkH.ActorType);
        Assert.Equal("reconcile: duplicate of dup-a", dupLinkH.Note);
        var supersededBy = await store.Plans.SupersededByAsync(dupB.Id);
        Assert.Equal(dupA.Id, Assert.Single(supersededBy).Id);
        Assert.Empty(await store.Plans.SupersededByAsync(dupA.Id));

        var staleH = Assert.Single(await store.Plans.HistoryAsync(stale.Id));
        Assert.Equal("/plan abandon", staleH.Command);
        Assert.Equal("reconcile", staleH.ActorType);
        Assert.Equal("reconcile: no file on origin/main", staleH.Note);

        var movedH = Assert.Single(await store.Plans.HistoryAsync(moved.Id));
        Assert.Equal("submitted", movedH.FromStatus);
        Assert.Equal("done", movedH.ToStatus);
        Assert.Equal("reconcile", movedH.ActorType);
        Assert.Null(movedH.ActorSessionId);
        Assert.Equal("reconcile", movedH.Command);
        Assert.Null(movedH.GitHead);
        Assert.Equal("file on origin/main is under done/", movedH.Note);

        // Events: reconciliation status corrections are bulk housekeeping events
        // (plan.bulk_status_changed), never fake plan.status_changed stamps; exact
        // actor/command preserved. file_changed and plan.reconciled stay as before.
        var statusChanges = (await store.EventsOfTypeAsync(EventTypes.PlanBulkStatusChanged))
            .EnumerateArray().ToList();
        Assert.Empty((await store.EventsOfTypeAsync(EventTypes.PlanStatusChanged)).EnumerateArray());
        var dupEvt = statusChanges.Single(e => e.GetProperty("slug").GetString() == "dup-b");
        Assert.Equal("abandoned", dupEvt.GetProperty("to").GetString());
        Assert.Equal("reconcile", dupEvt.GetProperty("actor").GetString());
        Assert.Equal("reconcile", dupEvt.GetProperty("actorType").GetString());
        Assert.Equal("/plan abandon", dupEvt.GetProperty("command").GetString());
        var staleEvt = statusChanges.Single(e => e.GetProperty("slug").GetString() == "stale");
        Assert.Equal("/plan abandon", staleEvt.GetProperty("command").GetString());
        Assert.Equal("reconcile", staleEvt.GetProperty("actorType").GetString());
        // R3: duplicate abandons emit plan.superseded housekeeping naming the successor;
        // stale-no-file abandons have no identifiable successor and emit none.
        var supersededEvents = (await store.EventsOfTypeAsync(EventTypes.PlanSuperseded))
            .EnumerateArray().ToList();
        var supEvt = Assert.Single(supersededEvents);
        Assert.Equal(dupB.Id, supEvt.GetProperty("planId").GetString());
        Assert.Equal(dupA.Id, supEvt.GetProperty("supersededBy").GetProperty("id").GetString());
        Assert.True(supEvt.GetProperty("bulk").GetBoolean());
        Assert.Equal("reconcile", supEvt.GetProperty("actorType").GetString());

        var movedEvt = statusChanges.Single(e => e.GetProperty("slug").GetString() == "moved-plan");
        Assert.Equal("submitted", movedEvt.GetProperty("from").GetString());
        Assert.Equal("done", movedEvt.GetProperty("to").GetString());
        Assert.Equal("reconcile", movedEvt.GetProperty("actor").GetString());
        Assert.Equal("reconcile", movedEvt.GetProperty("actorType").GetString());
        Assert.Equal("reconcile", movedEvt.GetProperty("command").GetString());
        Assert.False(movedEvt.TryGetProperty("gitHead", out _)); // null omitted

        var fileChanges = (await store.EventsOfTypeAsync(EventTypes.PlanFileChanged))
            .EnumerateArray().ToList();
        var movedFile = fileChanges.Single(e => e.GetProperty("slug").GetString() == "moved-plan");
        Assert.Equal("reconcile", movedFile.GetProperty("actor").GetString());
        Assert.EndsWith("docs/plans/moved-plan.md", movedFile.GetProperty("from").GetString());
        Assert.EndsWith("docs/plans/done/moved-plan.md", movedFile.GetProperty("to").GetString());
        var toMoveFile = fileChanges.Single(e => e.GetProperty("slug").GetString() == "to-move");
        Assert.EndsWith("docs/plans/done/to-move-target.md", toMoveFile.GetProperty("to").GetString());

        var reconciled = (await store.EventsOfTypeAsync(EventTypes.PlanReconciled))
            .EnumerateArray().ToList();
        var recon = Assert.Single(reconciled);
        Assert.Equal(epg.Id, recon.GetProperty("planId").GetString());
        Assert.Equal("epg-matcher-p3-p5", recon.GetProperty("slug").GetString());
        Assert.Equal(repo.Id, recon.GetProperty("repositoryId").GetString());
        Assert.Equal(200, recon.GetProperty("priority").GetInt64());
        Assert.Equal(0, recon.GetProperty("previousPriority").GetInt64());
        Assert.Equal("epg/matcher-p3-p5", recon.GetProperty("matchedOutstanding").GetString());
        Assert.Equal("outstanding-work P1=200: epg/matcher-p3-p5",
            recon.GetProperty("reason").GetString());

        // Second dry-run and apply: zero actions, nothing changes, no new history or events.
        var snapshotAfterApply = await SnapshotAsync(store);
        var second = await store.Reconcile.BuildReportAsync();
        Assert.Empty(second.Actions);
        Assert.All(second.Rows, r => Assert.Equal("none",
            r.SetsPriority ? r.ActionLabel.Replace("set-priority", "none") : r.ActionLabel));
        Assert.Equal(snapshotAfterApply, await SnapshotAsync(store));
        var secondApply = await store.Reconcile.ApplyAsync(second);
        Assert.Equal(0, secondApply.Applied);
        Assert.Equal(0, secondApply.Failed);
        Assert.Equal(snapshotAfterApply, await SnapshotAsync(store));
    }

    [Fact]
    public async Task ReconcileApplyAsyncRefusesActiveAbandonedAndAlreadyDoneRowsWithNoWrites()
    {
        using var git = new ReconcileGitRepo();
        git.Write("docs/plans/live.md", "# Live\n");
        git.Write("docs/plans/done/target.md", "# Target\nUser impact: target work lands\nOrigin: reconcile test\n");
        git.Commit("init");
        git.SetOriginMain();

        using var store = new ReconcileTempStore();
        var repo = await store.RegisterAsync(git.Root);
        var live = await store.SeedAsync(repo, "live-row", "submitted", "docs/plans/live.md");
        var active = new List<PlanRow>();
        foreach (var status in new[] { "implementing", "implemented", "verifying", "fixing", "verified" })
            active.Add(await store.SeedAsync(repo, "active-" + status, status, "docs/plans/live.md",
                name: "active " + status));
        var abandoned = await store.SeedAsync(repo, "abandoned-row", "abandoned", "docs/plans/live.md");
        var done = await store.SeedAsync(repo, "done-row", "done", "docs/plans/live.md");

        var snap = await SnapshotAsync(store);
        foreach (var row in active)
        {
            var mark = await store.Service.ReconcileApplyAsync(row, markDone: true, newFilePath: null, "x");
            Assert.False(mark.Ok);
            var repoint = await store.Service.ReconcileApplyAsync(row, markDone: false,
                newFilePath: "docs/plans/done/target.md", "x");
            Assert.False(repoint.Ok);
        }
        var abandonedOutcome = await store.Service.ReconcileApplyAsync(abandoned, markDone: true,
            newFilePath: "docs/plans/done/target.md", "x");
        Assert.False(abandonedOutcome.Ok);
        var alreadyDone = await store.Service.ReconcileApplyAsync(done, markDone: true,
            newFilePath: "docs/plans/done/target.md", "x");
        Assert.False(alreadyDone.Ok);
        Assert.Contains("already done", alreadyDone.Error);
        Assert.Equal(snap, await SnapshotAsync(store)); // refusals write nothing

        // Non-abandoned holder at the destination blocks the re-point.
        var holder = await store.SeedAsync(repo, "holder", "submitted", "docs/plans/done/target.md");
        var withHolder = await SnapshotAsync(store);
        var blocked = await store.Service.ReconcileApplyAsync(live, markDone: true,
            newFilePath: "docs/plans/done/target.md", "move it");
        Assert.False(blocked.Ok);
        Assert.Contains("holder", blocked.Error);
        Assert.Equal(withHolder, await SnapshotAsync(store));

        // An abandoned holder is allowed: ownership of the path transfers.
        await store.Plans.SetStatusAsync(holder.Id, "abandoned");
        var allowed = await store.Service.ReconcileApplyAsync(live, markDone: true,
            newFilePath: "docs/plans/done/target.md", "move it");
        Assert.True(allowed.Ok, allowed.Error);
        var liveAfter = (await store.Plans.GetAsync(live.Id))!;
        Assert.Equal("done", liveAfter.Status);
        Assert.EndsWith("docs/plans/done/target.md", liveAfter.FilePath);
        var hist = Assert.Single(await store.Plans.HistoryAsync(live.Id));
        Assert.Equal("submitted", hist.FromStatus);
        Assert.Equal("done", hist.ToStatus);
        Assert.Equal("reconcile", hist.ActorType);
        Assert.Null(hist.ActorSessionId);
        Assert.Equal("reconcile", hist.Command);
        Assert.Null(hist.GitHead);
        Assert.Equal("move it", hist.Note);
        var fileEvents = (await store.EventsOfTypeAsync(EventTypes.PlanFileChanged)).EnumerateArray().ToList();
        var fileEvt = Assert.Single(fileEvents, e => e.GetProperty("planId").GetString() == live.Id);
        Assert.Equal("reconcile", fileEvt.GetProperty("actor").GetString());
        var statusEvents = (await store.EventsOfTypeAsync(EventTypes.PlanBulkStatusChanged)).EnumerateArray().ToList();
        Assert.Contains(statusEvents, e => e.GetProperty("planId").GetString() == live.Id
            && e.GetProperty("to").GetString() == "done"
            && e.GetProperty("actorType").GetString() == "reconcile");
        Assert.Empty((await store.EventsOfTypeAsync(EventTypes.PlanStatusChanged)).EnumerateArray());

        // Local target absent: refused with a clear message and no writes.
        var missing = await store.Service.ReconcileApplyAsync(
            await store.SeedAsync(repo, "missing-target", "submitted", "docs/plans/live.md"),
            markDone: false, newFilePath: "docs/plans/done/nope.md", "x");
        Assert.False(missing.Ok);
        Assert.Contains("destination not present in working tree", missing.Error);
    }

    [Fact]
    public async Task FailedActionWarnsSkipsThatRowsPriorityAndContinues()
    {
        using var git = new ReconcileGitRepo();
        git.Write("docs/plans/live.md", "# Live\n");
        git.Write("docs/plans/done/moved-plan.md", "# Moved\nUser impact: moved work lands\nOrigin: reconcile test\n");
        git.Write("docs/outstanding-work/moved-plan.md",
            "---\nstatus: open\npriority: P0\nslug: moved-plan\n---\n");
        git.Commit("init");
        git.SetOriginMain();

        using var store = new ReconcileTempStore();
        var repo = await store.RegisterAsync(git.Root);
        var moved = await store.SeedAsync(repo, "moved-plan", "submitted", "docs/plans/moved-plan.md",
            priority: 0);
        var other = await store.SeedAsync(repo, "other", "submitted", "docs/plans/live.md", priority: 50);

        var plan = await store.Reconcile.BuildReportAsync();
        Assert.Contains(plan.Actions, a => a.RowId == moved.Id && a.Kind == ReconcileActionKind.MarkDone);
        Assert.Contains(plan.Actions, a => a.RowId == moved.Id && a.Kind == ReconcileActionKind.SetPriority);

        // Make the re-point fail at apply time: the target disappears after the report.
        git.DeleteWorking("docs/plans/done/moved-plan.md");
        var result = await store.Reconcile.ApplyAsync(plan);
        Assert.Equal(1, result.Failed);
        Assert.Equal(1, result.Applied);
        Assert.Contains(moved.Id, result.FailedRowIds);
        Assert.Contains(result.Warnings, w => w.Contains("moved-plan") && w.Contains("failed"));

        var movedAfter = (await store.Plans.GetAsync(moved.Id))!;
        Assert.Equal("submitted", movedAfter.Status);
        Assert.Equal(0, movedAfter.Priority);
        Assert.Empty(await store.Plans.HistoryAsync(moved.Id));
        var reconciled = (await store.EventsOfTypeAsync(EventTypes.PlanReconciled))
            .EnumerateArray().ToList();
        Assert.DoesNotContain(reconciled, e => e.GetProperty("planId").GetString() == moved.Id);
        Assert.Equal(0, (await store.Plans.GetAsync(other.Id))!.Priority);
    }

    [Fact]
    public async Task CliDryRunApplyRepoScopingAndErrorPaths()
    {
        using var gitA = new ReconcileGitRepo();
        gitA.Write("docs/plans/alpha.md", "# Alpha\n");
        gitA.Write("docs/plans/done/moved.md", "# Moved\nUser impact: moved work lands\nOrigin: reconcile test\n");
        gitA.Write("docs/outstanding-work/moved.md",
            "---\nstatus: open\npriority: P2\nslug: moved\n---\n");
        gitA.Commit("init");
        gitA.SetOriginMain();

        using var gitB = new ReconcileGitRepo();
        gitB.Write("docs/plans/beta.md", "# Beta\n");
        gitB.Commit("init");
        gitB.SetOriginMain();

        using var store = new ReconcileTempStore();
        var repoA = await store.RegisterAsync(gitA.Root);
        var repoB = await store.RegisterAsync(gitB.Root);
        var alpha = await store.SeedAsync(repoA, "alpha", "submitted", "docs/plans/alpha.md", priority: 50);
        var moved = await store.SeedAsync(repoA, "moved", "submitted", "docs/plans/moved.md");
        var beta = await store.SeedAsync(repoB, "beta", "submitted", "docs/plans/beta.md");

        // Dry-run: table printed, exit 0, nothing mutated.
        var before = await SnapshotAsync(store);
        var dryOut = new StringWriter();
        var dryCode = await ReconcilePlans.RunAsync([], dryOut, store.DbPath);
        Assert.Equal(0, dryCode);
        var dryText = dryOut.ToString();
        Assert.Contains("origin/main=", dryText);
        Assert.Contains("repository | slug | status | classification | action | target | priority | reason", dryText);
        Assert.Contains("moved | submitted | should-be-done | mark-done+repoint", dryText);
        Assert.Contains("set-priority", dryText);
        Assert.Contains("summary: total=3", dryText);
        Assert.Equal(before, await SnapshotAsync(store));

        // --repo by id and by root path scope the report to that repository.
        var scopeOut = new StringWriter();
        Assert.Equal(0, await ReconcilePlans.RunAsync(["--repo", repoA.Id], scopeOut, store.DbPath));
        Assert.Contains("alpha", scopeOut.ToString());
        Assert.DoesNotContain("| beta |", scopeOut.ToString());
        Assert.Equal(before, await SnapshotAsync(store));

        var rootOut = new StringWriter();
        Assert.Equal(0, await ReconcilePlans.RunAsync(["--repo", gitA.Root], rootOut, store.DbPath));
        Assert.Contains("moved", rootOut.ToString());
        Assert.DoesNotContain("| beta |", rootOut.ToString());

        // --apply --repo mutates only the selected repository.
        var applyOut = new StringWriter();
        var applyCode = await ReconcilePlans.RunAsync(["--apply", "--repo", repoA.Id], applyOut, store.DbPath);
        Assert.Equal(0, applyCode);
        Assert.Contains("apply: applied=", applyOut.ToString());
        Assert.Contains("failed=0", applyOut.ToString());
        Assert.Equal("done", (await store.Plans.GetAsync(moved.Id))!.Status);
        Assert.Equal(100, (await store.Plans.GetAsync(moved.Id))!.Priority);
        Assert.Equal(0, (await store.Plans.GetAsync(alpha.Id))!.Priority);
        Assert.Equal("submitted", (await store.Plans.GetAsync(beta.Id))!.Status);
        Assert.Equal(1000, (await store.Plans.GetAsync(beta.Id))!.UpdatedAt);

        // Second apply: zero actions, applied=0 failed=0, no new history/events.
        var afterFirst = await SnapshotAsync(store);
        var secondOut = new StringWriter();
        Assert.Equal(0, await ReconcilePlans.RunAsync(["--apply", "--repo", repoA.Id], secondOut, store.DbPath));
        Assert.Contains("actions=0", secondOut.ToString());
        Assert.Contains("apply: applied=0 failed=0", secondOut.ToString());
        Assert.Equal(afterFirst, await SnapshotAsync(store));

        // Error paths: bad flag, missing --repo value, unknown repo, missing DB (never created).
        var badFlag = new StringWriter();
        Assert.Equal(1, await ReconcilePlans.RunAsync(["--bogus"], badFlag, store.DbPath));
        Assert.Contains("usage:", badFlag.ToString());

        var badRepoArg = new StringWriter();
        Assert.Equal(1, await ReconcilePlans.RunAsync(["--repo"], badRepoArg, store.DbPath));
        Assert.Contains("usage:", badRepoArg.ToString());

        var unknownRepo = new StringWriter();
        Assert.Equal(1, await ReconcilePlans.RunAsync(["--repo", "does-not-exist"], unknownRepo, store.DbPath));
        Assert.Contains("unknown repository 'does-not-exist'", unknownRepo.ToString());
        Assert.Equal(afterFirst, await SnapshotAsync(store));

        var missingDbPath = Path.Combine(Path.GetTempPath(), "agenthq-reconcile-missing-db-" + Guid.NewGuid().ToString("N") + ".sqlite");
        var missingDb = new StringWriter();
        Assert.Equal(1, await ReconcilePlans.RunAsync([], missingDb, missingDbPath));
        Assert.Contains("database not found", missingDb.ToString());
        Assert.False(File.Exists(missingDbPath));

        var serverProvider = new StringWriter();
        Assert.Equal(1, await ReconcilePlans.RunAsync([], serverProvider, store.DbPath,
            name => name == "AGENTHQ_DB_PROVIDER" ? "postgres" : null));
        Assert.Contains("only operates on local SQLite", serverProvider.ToString());
        Assert.Equal(afterFirst, await SnapshotAsync(store));

        // A failing action exits 1 (apply warning, failed=1). The failure must NOT depend on file
        // permissions: CI runs the suite as root, which reads a mode-000 file fine (the original
        // chmod-000 setup passed locally and failed in CI). Seed a second non-abandoned row at the
        // resolved done/ path instead — the file is present in the working tree so the planner
        // still emits the moved row's mark-done + re-point, and the re-point refuses
        // deterministically (root or not) because the target is still owned by a non-abandoned row.
        using var gitC = new ReconcileGitRepo();
        gitC.Write("docs/plans/done/chmod.md", "# Chmod\nUser impact: chmod work lands\nOrigin: reconcile test\n");
        gitC.Commit("init");
        gitC.SetOriginMain();
        var repoC = await store.RegisterAsync(gitC.Root);
        var chmodRow = await store.SeedAsync(repoC, "chmod", "submitted", "docs/plans/chmod.md");
        var holderRow = await store.SeedAsync(repoC, "chmod-holder", "submitted",
            "docs/plans/done/chmod.md", name: "Chmod holder", contentHash: "hash-chmod-holder");

        var failOut = new StringWriter();
        var failCode = await ReconcilePlans.RunAsync(["--apply", "--repo", repoC.Id], failOut, store.DbPath);
        Assert.Equal(1, failCode);
        Assert.Contains("failed=1", failOut.ToString());
        Assert.Contains("still registered to non-abandoned plan 'chmod-holder'", failOut.ToString());
        Assert.Equal("submitted", (await store.Plans.GetAsync(chmodRow.Id))!.Status);
        // The other planned correction (the holder, already at its finished path) still applied.
        Assert.Equal("done", (await store.Plans.GetAsync(holderRow.Id))!.Status);
    }

    private static async Task<string> SnapshotAsync(ReconcileTempStore store)
    {
        var plans = (await store.Plans.ListAsync()).OrderBy(p => p.Id, StringComparer.Ordinal).ToList();
        var history = new List<HistoryRow>();
        foreach (var p in plans)
            history.AddRange(await store.Plans.HistoryAsync(p.Id));
        var events = await store.Events.ReadSinceAsync(0);
        return JsonSerializer.Serialize(new
        {
            plans = plans.Select(p => new
            {
                p.Id, p.Slug, p.Status, p.Priority, p.FilePath, p.ContentHash, p.UpdatedAt, p.Version
            }),
            history = history.Select(h => new
            {
                h.PlanId, h.FromStatus, h.ToStatus, h.ActorType, h.ActorSessionId, h.Command,
                h.GitHead, h.Note, h.At
            }),
            events = events.Select(e => new { e.Seq, e.Type, payload = e.Payload.ToString(), e.At })
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    }
}
