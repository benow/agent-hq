using Dapper;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;

namespace AgentHQ.Infrastructure.PgStores;

/// <summary>PostgreSQL fleet-health report store — deliberate port of the SQLite store
/// (same bounded latest-per-source contract, separate SQL dialect).</summary>
public sealed class FleetHealthStorePg : IFleetHealthStore
{
    public const int KeepSources = 50;

    private const string Columns =
        "source AS Source, reported_at AS ReportedAt, received_at AS ReceivedAt, payload AS Payload";

    private readonly AgentHqPgDb _db;

    public FleetHealthStorePg(AgentHqPgDb db) => _db = db;

    public async Task UpsertAsync(FleetHealthReportRow row)
    {
        await using var conn = await _db.OpenAsync();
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
        await using var conn = await _db.OpenAsync();
        return await conn.QuerySingleOrDefaultAsync<FleetHealthReportRow>(
            "SELECT " + Columns + " FROM fleet_health_reports " +
            "ORDER BY reported_at DESC, received_at DESC LIMIT 1");
    }

    public async Task<IReadOnlyList<FleetHealthReportRow>> ListLatestAsync(int limit)
    {
        await using var conn = await _db.OpenAsync();
        return (await conn.QueryAsync<FleetHealthReportRow>(
            "SELECT " + Columns + " FROM fleet_health_reports " +
            "ORDER BY reported_at DESC, received_at DESC LIMIT @Limit",
            new { Limit = Math.Clamp(limit, 1, KeepSources) })).ToList();
    }
}
