using AgentHQ.Models;

namespace AgentHQ.Infrastructure.Stores;

/// <summary>
/// Latest fleet-health report per reporter. Implemented for SQLite (laptop/spoke) and
/// PostgreSQL (hub on builds). One row per source keeps the store bounded; UpsertAsync
/// also prunes sources beyond <see cref="FleetHealthStore.KeepSources"/>.
/// </summary>
public interface IFleetHealthStore
{
    Task UpsertAsync(FleetHealthReportRow row);
    Task<FleetHealthReportRow?> GetLatestAsync();
    Task<IReadOnlyList<FleetHealthReportRow>> ListLatestAsync(int limit);
}
