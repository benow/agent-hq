using Dapper;
using AgentHQ.Models;

namespace AgentHQ.Infrastructure.Stores;

/// <summary>SQLite fleet-health report store. Latest per source, bounded to the most recent
/// sources so a misbehaving reporter cannot grow the table without limit.</summary>
public sealed class FleetHealthStore : IFleetHealthStore
{
    /// <summary>Most distinct sources retained. The fleet has one authoritative reporter today
    /// (nastv-build-health); the cap is a retention bound, not a feature limit.</summary>
    public const int KeepSources = 50;

    private const string Columns =
        "source AS Source, reported_at AS ReportedAt, received_at AS ReceivedAt, payload AS Payload";

    private readonly AgentHqDb _db;

    public FleetHealthStore(AgentHqDb db) => _db = db;

    public async Task UpsertAsync(FleetHealthReportRow row)
    {
        await using var conn = _db.Open();
        await conn.ExecuteAsync(
            """
            INSERT INTO fleet_health_reports (source, reported_at, received_at, payload)
            VALUES (@Source, @ReportedAt, @ReceivedAt, @Payload)
            ON CONFLICT(source) DO UPDATE SET
                reported_at = excluded.reported_at,
                received_at = excluded.received_at,
                payload = excluded.payload
            """, row);
        await conn.ExecuteAsync(
            """
            DELETE FROM fleet_health_reports
            WHERE source NOT IN (
                SELECT source FROM fleet_health_reports
                ORDER BY reported_at DESC, received_at DESC
                LIMIT @Keep
            )
            """, new { Keep = KeepSources });
    }

    public async Task<FleetHealthReportRow?> GetLatestAsync()
    {
        await using var conn = _db.Open();
        return await conn.QuerySingleOrDefaultAsync<FleetHealthReportRow>(
            "SELECT " + Columns + " FROM fleet_health_reports " +
            "ORDER BY reported_at DESC, received_at DESC LIMIT 1");
    }

    public async Task<IReadOnlyList<FleetHealthReportRow>> ListLatestAsync(int limit)
    {
        await using var conn = _db.Open();
        return (await conn.QueryAsync<FleetHealthReportRow>(
            "SELECT " + Columns + " FROM fleet_health_reports " +
            "ORDER BY reported_at DESC, received_at DESC LIMIT @Limit",
            new { Limit = Math.Clamp(limit, 1, KeepSources) })).ToList();
    }
}
