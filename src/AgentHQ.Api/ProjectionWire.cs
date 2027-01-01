using AgentHQ.Models;

namespace AgentHQ.Api;

/// <summary>Shared wire mapping for the hub-read projection slice (§D.4). Keeps the outer
/// derived object camelCase and lets the host/MCP serializer omit nullable outer members,
/// while <see cref="PlanDerivedView.Projection"/> stays the raw snake_case engine block with
/// explicit nulls preserved. Also maps MCP get_overview comparison counts explicitly so the
/// MCP SDK's naming/null policy cannot drift from the REST shape.</summary>
public static class ProjectionWire
{
    public static object? Derived(PlanDerivedView? derived) => derived is null ? null : new
    {
        contractVersion = derived.ContractVersion,
        freshness = derived.Freshness,
        projection = derived.Projection,
        comparison = derived.Comparison,
        matchesStored = derived.MatchesStored,
        reason = derived.Reason,
        storedStatus = derived.StoredStatus,
        mappedStatus = derived.MappedStatus,
        matchedBy = derived.MatchedBy,
        ageSeconds = derived.AgeSeconds
    };

    public static object Counts(DerivedComparisonCounts counts) => new
    {
        total = counts.Total,
        fresh = counts.Fresh,
        matches = counts.Matches,
        mismatches = counts.Mismatches,
        needsBaseline = counts.NeedsBaseline,
        legacyTerminal = counts.LegacyTerminal,
        archivedIncomplete = counts.ArchivedIncomplete,
        unknown = counts.Unknown,
        stale = counts.Stale,
        notProjected = counts.NotProjected
    };
}
