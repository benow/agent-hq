namespace AgentHQ.Models;

/// <summary>
/// Latest fleet-health report per source. A report is the structured result of the
/// half-hour host check (runner status, deploy queue, ticket/lease alignment, problems).
/// The table is keyed by source so it is bounded by the number of distinct reporters —
/// there is no append-only history and no unbounded artifact growth.
/// </summary>
public sealed class FleetHealthReportRow
{
    public string Source { get; set; } = "";
    public long ReportedAt { get; set; }
    public long ReceivedAt { get; set; }
    public string Payload { get; set; } = "";
}
