using AgentHQ.Infrastructure.Services;
using AgentHQ.Infrastructure.Stores;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// FIFO pairing walk shared by SQLite and Postgres stores.
/// Filter: FullyQualifiedName~Build
/// </summary>
public class BuildStartPairingTests
{
    [Fact]
    public void Pairing_Walk_Is_Fifo_And_Resource_Aware()
    {
        var events = new List<BuildStepEventRow>
        {
            Row(1, "lease-acquire", "start", "s", "testdb-budget", 100),
            Row(2, "lease-acquire", "start", "s", "uat-it-2", 110),
            Row(3, "lease-acquire", "end", "s", "uat-it-2", 120),
            Row(4, "lease-wait", "start", "s", "tv", 130),
            Row(5, "lease-wait", "start", "s", "tv", 140),
            Row(6, "lease-wait", "end", "s", "tv", 150)
        };
        var open = BuildStartPairing.OpenStarts(events);
        Assert.Equal(2, open.Count);
        Assert.Contains(open, e => e.Id == 1 && e.Resource == "testdb-budget");
        Assert.Contains(open, e => e.Id == 5 && e.Resource == "tv");
        Assert.DoesNotContain(open, e => e.Id == 4);
    }

    [Fact]
    public void Empty_Resource_Pairs_With_Empty_Resource()
    {
        var events = new List<BuildStepEventRow>
        {
            Row(1, "health", "start", "s", null, 10),
            Row(2, "health", "end", "s", "", 20)
        };
        Assert.Empty(BuildStartPairing.OpenStarts(events));
    }

    private static BuildStepEventRow Row(long id, string step, string phase, string session, string? resource, long ts) =>
        new()
        {
            Id = id,
            Step = step,
            Phase = phase,
            Session = session,
            Resource = resource,
            Ts = ts,
            Payload = "{}"
        };
}
