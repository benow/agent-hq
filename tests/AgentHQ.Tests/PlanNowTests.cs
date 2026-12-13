using AgentHQ.Core.Plans;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// The Now rule (sessions-now-truth-cluster, V1): named tests, not prose. Regression
/// 2026-12-12 — the old 14-day client-side staleness arm counted 275/292 board items as
/// "now", inverting the chip's meaning.
/// </summary>
public class PlanNowTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("implementing")]
    [InlineData("verifying")]
    [InlineData("fixing")]
    [InlineData("in_review")]
    public void ActiveStatusIsNowEvenWhenQuietForWeeks(string status) =>
        Assert.True(PlanNow.IsNow(status, blocked: false,
            updated: Now.AddDays(-30), now: Now));

    [Fact]
    public void RecentTouchedPlannedPlanIsNow() =>
        Assert.True(PlanNow.IsNow("submitted", blocked: false,
            updated: Now.AddDays(-6), now: Now));

    [Fact]
    public void EightDayOldPlannedPlanIsNotNow() =>
        Assert.False(PlanNow.IsNow("submitted", blocked: false,
            updated: Now.AddDays(-8), now: Now));

    [Theory]
    [InlineData("done")]
    [InlineData("verified")]
    public void TerminalStatusIsNeverNowEvenWhenTouchedToday(string status) =>
        Assert.False(PlanNow.IsNow(status, blocked: false,
            updated: Now, now: Now));

    [Fact]
    public void BlockedIsAlwaysNowUnlessTerminal() =>
        Assert.True(PlanNow.IsNow("submitted", blocked: true,
            updated: Now.AddDays(-60), now: Now));

    [Fact]
    public void BoundaryExactlySevenDaysIsStillNow() =>
        Assert.True(PlanNow.IsNow("submitted", blocked: false,
            updated: Now - PlanNow.RecentWindow, now: Now));
}
