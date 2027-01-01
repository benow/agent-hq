using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentHQ.Models;

// Engine ⇄ Agent HQ projection contract v1 (task-32, §A/§D.4/§F). This project is I/O-free:
// these are the typed shapes both the SQLite spoke cache and the hub read path share.
// Engine payloads keep their snake_case names in transit; the envelope and hub read view are
// camelCase. Do not rename engine keys here — Agent HQ converts at its own boundary.

/// <summary>The exact v1 per-plan projection emitted by the NASTV engine (`shadow --json`).
/// Every property is present on the wire; arrays are never null and nullable values are
/// explicit nulls. Keep <see cref="ProjectionJson.Options"/> null-inclusive when serializing.</summary>
public sealed class EnginePlanProjection
{
    [JsonPropertyName("stage")] public string Stage { get; set; } = "";
    [JsonPropertyName("display")] public string? Display { get; set; }
    [JsonPropertyName("fixing")] public bool Fixing { get; set; }
    [JsonPropertyName("waiting")] public EngineWait? Waiting { get; set; }
    [JsonPropertyName("waits")] public List<EngineWait> Waits { get; set; } = new();
    [JsonPropertyName("stale_waits")] public List<EngineWait> StaleWaits { get; set; } = new();
    [JsonPropertyName("overlays")] public EngineOverlays Overlays { get; set; } = new();
    [JsonPropertyName("terminal")] public bool Terminal { get; set; }
    [JsonPropertyName("done")] public bool Done { get; set; }
    [JsonPropertyName("abandoned")] public bool Abandoned { get; set; }
    [JsonPropertyName("legacy_terminal")] public bool LegacyTerminal { get; set; }
    [JsonPropertyName("deploy_fact")] public EngineDeployFact? DeployFact { get; set; }
    [JsonPropertyName("archived")] public bool Archived { get; set; }
    [JsonPropertyName("plan_id")] public string PlanId { get; set; } = "";
    [JsonPropertyName("plan_file")] public string PlanFile { get; set; } = "";
    [JsonPropertyName("plan_id_source")] public string PlanIdSource { get; set; } = "";
    [JsonPropertyName("ledger_errors")] public List<EngineLedgerError> LedgerErrors { get; set; } = new();
    [JsonPropertyName("missing_metadata")] public List<string> MissingMetadata { get; set; } = new();
    [JsonPropertyName("freshness")] public string Freshness { get; set; } = "";
    [JsonPropertyName("at")] public string At { get; set; } = "";
    [JsonPropertyName("main")] public string Main { get; set; } = "";
    [JsonPropertyName("error")] public string Error { get; set; } = "";
}

/// <summary>Compact typed wait (§A.3). The raw engine resolution/receipt/path fields are not
/// part of v1. Strings are empty when not applicable; fields are never omitted.</summary>
public sealed class EngineWait
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("state")] public string State { get; set; } = "";
    [JsonPropertyName("link_type")] public string LinkType { get; set; } = "";
    [JsonPropertyName("link")] public string Link { get; set; } = "";
    [JsonPropertyName("reason")] public string Reason { get; set; } = "";
    [JsonPropertyName("owner")] public string Owner { get; set; } = "";
    [JsonPropertyName("deadline")] public string Deadline { get; set; } = "";
    [JsonPropertyName("recheck")] public string Recheck { get; set; } = "";
    [JsonPropertyName("overdue")] public bool Overdue { get; set; }
    [JsonPropertyName("resolved")] public bool Resolved { get; set; }
    [JsonPropertyName("repair_allowed")] public bool RepairAllowed { get; set; }
    [JsonPropertyName("detail")] public string Detail { get; set; } = "";
    [JsonPropertyName("resolver")] public string Resolver { get; set; } = "";
}

public sealed class EngineOverlays
{
    [JsonPropertyName("implementing")] public bool Implementing { get; set; }
    [JsonPropertyName("verifying")] public bool Verifying { get; set; }
    [JsonPropertyName("repair")] public bool Repair { get; set; }
    [JsonPropertyName("fixing")] public bool Fixing { get; set; }
    [JsonPropertyName("wait")] public EngineWait? Wait { get; set; }
    [JsonPropertyName("markers")] public EngineOverlayMarkers Markers { get; set; } = new();
}

public sealed class EngineOverlayMarkers
{
    [JsonPropertyName("implementation-started")] public string? ImplementationStarted { get; set; }
    [JsonPropertyName("verification-started")] public string? VerificationStarted { get; set; }
}

public sealed class EngineDeployFact
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("state")] public string State { get; set; } = "";
    [JsonPropertyName("head")] public string Head { get; set; } = "";
    [JsonPropertyName("run")] public string Run { get; set; } = "";
    [JsonPropertyName("base")] public string Base { get; set; } = "";
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("at")] public string At { get; set; } = "";
    [JsonPropertyName("classification")] public string Classification { get; set; } = "";
    [JsonPropertyName("verdict")] public string Verdict { get; set; } = "";
}

public sealed class EngineLedgerError
{
    [JsonPropertyName("line")] public int Line { get; set; }
    [JsonPropertyName("message")] public string Message { get; set; } = "";
}

/// <summary>The Agent HQ envelope stored in `worker_plans.derived_projection` and
/// `plan_projection.projection_json` (§D.1). The engine block is nested unchanged.</summary>
public sealed class ProjectionEnvelope
{
    [JsonPropertyName("contractVersion")] public int ContractVersion { get; set; } = 1;
    [JsonPropertyName("projection")] public EnginePlanProjection? Projection { get; set; }
}

/// <summary>Json configuration for the envelope and its snake_case engine block. Nulls are
/// written (nullable v1 keys must stay explicit); unknown additive keys are ignored on read.</summary>
public static class ProjectionJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = null,
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public static string SerializeEnvelope(EnginePlanProjection projection) =>
        JsonSerializer.Serialize(new ProjectionEnvelope { ContractVersion = 1, Projection = projection }, Options);

    public static ProjectionEnvelope? TryParseEnvelope(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<ProjectionEnvelope>(json, Options); }
        catch (JsonException) { return null; }
    }
}

/// <summary>Hub read wire shape (§D.4), used by the hub-read slice (G.3). Version 1 of the
/// read shape; capability/envelope validation is separate.</summary>
public sealed class PlanDerivedView
{
    [JsonPropertyName("contractVersion")] public int ContractVersion { get; init; } = 1;
    [JsonPropertyName("freshness")] public string Freshness { get; init; } = "unknown";
    /// <summary>Raw §A.3 engine block held as a <see cref="JsonElement"/> so the hub wire keeps
    /// engine snake_case keys and explicit nulls verbatim (never camelCased or null-stripped).</summary>
    [JsonPropertyName("projection")] public JsonElement? Projection { get; init; }
    [JsonPropertyName("comparison")] public string Comparison { get; init; } = "unknown";
    [JsonPropertyName("matchesStored")] public bool? MatchesStored { get; init; }
    [JsonPropertyName("reason")] public string Reason { get; init; } = "";
    [JsonPropertyName("storedStatus")] public string StoredStatus { get; init; } = "";
    [JsonPropertyName("mappedStatus")] public string? MappedStatus { get; init; }
    [JsonPropertyName("matchedBy")] public string MatchedBy { get; init; } = "";
    [JsonPropertyName("ageSeconds")] public long? AgeSeconds { get; init; }
}

/// <summary>Capability/scope state supplied to the pure comparison (§F.1).</summary>
public enum ProjectionAvailability
{
    InScope,
    CapabilityMissing,
    OutOfScope,
    CapabilityVersionMismatch,
    ContractMismatch,
    NoDerivedRow,
    AmbiguousMatch
}

public sealed record PlanComparisonResult(
    string Comparison, bool? MatchesStored, string? MappedStatus, string Reason);

/// <summary>Pure comparison mapping (§F). No I/O, no clock; the caller supplies effective
/// freshness and the coarse reason where aging/offline/startup applied.</summary>
public static class PlanProjectionComparison
{
    public static PlanComparisonResult Compare(
        string storedStatus,
        string? effectiveFreshness,
        EnginePlanProjection? projection,
        ProjectionAvailability availability = ProjectionAvailability.InScope,
        string? effectiveReason = null)
    {
        if (availability != ProjectionAvailability.InScope)
            return NotProjected(availability);
        if (projection is null)
        {
            // A version-1 envelope can fail validation / parse before a typed projection
            // exists; the hub still classifies that row unknown (projection-error or another
            // supplied coarse reason). A fresh row with no projection is the ordinary
            // no-derived-row not-projected case (also pinned by the transport tests).
            if (string.Equals(effectiveFreshness, "fresh", StringComparison.Ordinal))
                return NotProjected(ProjectionAvailability.NoDerivedRow);
            return new PlanComparisonResult("unknown", null, null,
                string.IsNullOrEmpty(effectiveReason) ? "projection-unknown" : effectiveReason);
        }

        if (EffectiveIsUnknown(effectiveFreshness, projection))
            return new PlanComparisonResult("unknown", null, null,
                string.IsNullOrEmpty(effectiveReason) ? UnknownReason(projection) : effectiveReason);
        if (string.Equals(effectiveFreshness, "stale", StringComparison.Ordinal))
            return new PlanComparisonResult("stale", null, null,
                string.IsNullOrEmpty(effectiveReason) ? "engine-stale" : effectiveReason);
        if (!string.Equals(effectiveFreshness, "fresh", StringComparison.Ordinal))
            return new PlanComparisonResult("unknown", null, null,
                string.IsNullOrEmpty(effectiveReason) ? "projection-unknown" : effectiveReason);

        if (string.Equals(projection.Stage, "none", StringComparison.Ordinal))
            return new PlanComparisonResult("needs-baseline", null, null, "");
        if (projection.LegacyTerminal)
            return new PlanComparisonResult("legacy-terminal", null, null, "");
        if (string.Equals(projection.Stage, "archived-incomplete", StringComparison.Ordinal))
            return new PlanComparisonResult("archived-incomplete", null, null, "");

        var mapped = MapStatus(projection);
        if (mapped is null)
            return new PlanComparisonResult("unknown", null, null, "projection-unknown");
        var match = string.Equals(mapped, storedStatus, StringComparison.Ordinal);
        return new PlanComparisonResult(match ? "match" : "mismatch", match, mapped, "");
    }

    private static bool EffectiveIsUnknown(string? freshness, EnginePlanProjection projection) =>
        string.Equals(freshness, "unknown", StringComparison.Ordinal)
        || UnknownTrigger(projection) is not null;

    /// <summary>§E.5 step 5 per-plan unknown trigger (first match wins), or null when the
    /// projection is not engine-declared unknown (freshness/staleness and aging are the
    /// caller's concern).</summary>
    public static string? UnknownTrigger(EnginePlanProjection projection)
    {
        if (string.Equals(projection.Stage, "error", StringComparison.Ordinal)) return "projection-error";
        if (string.Equals(projection.Stage, "ledger-invalid", StringComparison.Ordinal)
            || projection.LedgerErrors.Count > 0) return "ledger-invalid";
        if (projection.Error.StartsWith("deploy-facts-invalid", StringComparison.Ordinal)) return "deploy-facts-invalid";
        if (projection.Error.StartsWith("engine-head-unknown", StringComparison.Ordinal)) return "engine-head-unknown";
        if (!CanMapFreshProjection(projection)) return "projection-unknown";
        if (string.Equals(projection.Freshness, "unknown", StringComparison.Ordinal)) return "projection-unknown";
        return null;
    }

    /// <summary>Coarse reason for a row already classified unknown; a valid but unknown-
    /// freshness row falls back to projection-unknown.</summary>
    public static string UnknownReason(EnginePlanProjection projection) =>
        UnknownTrigger(projection) ?? "projection-unknown";

    private static bool CanMapFreshProjection(EnginePlanProjection projection) =>
        string.Equals(projection.Stage, "none", StringComparison.Ordinal)
        || projection.LegacyTerminal
        || string.Equals(projection.Stage, "archived-incomplete", StringComparison.Ordinal)
        || MapStatus(projection) is not null;

    private static PlanComparisonResult NotProjected(ProjectionAvailability availability) => new(
        "not-projected", null, null, availability switch
        {
            ProjectionAvailability.CapabilityMissing => "capability-missing",
            ProjectionAvailability.OutOfScope => "out-of-scope",
            ProjectionAvailability.CapabilityVersionMismatch => "capability-version-mismatch",
            ProjectionAvailability.ContractMismatch => "contract-mismatch",
            ProjectionAvailability.AmbiguousMatch => "ambiguous-match",
            _ => "no-derived-row"
        });

    /// <summary>§F.2 status mapping. Returns null for an unmapped combination.</summary>
    public static string? MapStatus(EnginePlanProjection p)
    {
        if (string.Equals(p.Stage, "abandoned", StringComparison.Ordinal) || p.Abandoned) return "abandoned";
        if (string.Equals(p.Stage, "archived", StringComparison.Ordinal) && p.Done) return "done";

        if (!p.Terminal)
        {
            switch (p.Display)
            {
                case "fixing":
                case "verifying (repair)":
                    return "fixing";
                case "verifying":
                    return "verifying";
                case "implementing":
                    return "implementing";
                case "deferred":
                    return "deferred";
                // blocked is orthogonal: compare the chain stage instead.
            }
        }
        return p.Stage switch
        {
            "started" or "reviewed" => "in_review",
            "implemented" => "implemented",
            "verified" or "landed" or "deployed" => "verified",
            "archived" => p.Done ? "done" : "verified",
            _ => null
        };
    }
}

/// <summary>Fresh-only comparison counts for MCP `get_overview` (§F.4). No separate
/// derivation: callers pass the same effective derived views the read path returns.</summary>
public sealed class DerivedComparisonCounts
{
    [JsonPropertyName("total")] public int Total { get; init; }
    [JsonPropertyName("fresh")] public int Fresh { get; init; }
    [JsonPropertyName("matches")] public int Matches { get; init; }
    [JsonPropertyName("mismatches")] public int Mismatches { get; init; }
    [JsonPropertyName("needsBaseline")] public int NeedsBaseline { get; init; }
    [JsonPropertyName("legacyTerminal")] public int LegacyTerminal { get; init; }
    [JsonPropertyName("archivedIncomplete")] public int ArchivedIncomplete { get; init; }
    [JsonPropertyName("unknown")] public int Unknown { get; init; }
    [JsonPropertyName("stale")] public int Stale { get; init; }
    [JsonPropertyName("notProjected")] public int NotProjected { get; init; }

    public static DerivedComparisonCounts From(IEnumerable<PlanDerivedView> rows)
    {
        var list = rows.ToList();
        int matches = list.Count(r => r.Comparison == "match");
        int mismatches = list.Count(r => r.Comparison == "mismatch");
        int needsBaseline = list.Count(r => r.Comparison == "needs-baseline");
        int legacy = list.Count(r => r.Comparison == "legacy-terminal");
        int archivedIncomplete = list.Count(r => r.Comparison == "archived-incomplete");
        int unknown = list.Count(r => r.Comparison == "unknown");
        int stale = list.Count(r => r.Comparison == "stale");
        int notProjected = list.Count(r => r.Comparison == "not-projected");
        return new DerivedComparisonCounts
        {
            Total = list.Count,
            Fresh = matches + mismatches + needsBaseline + legacy + archivedIncomplete,
            Matches = matches,
            Mismatches = mismatches,
            NeedsBaseline = needsBaseline,
            LegacyTerminal = legacy,
            ArchivedIncomplete = archivedIncomplete,
            Unknown = unknown,
            Stale = stale,
            NotProjected = notProjected
        };
    }
}

// ---- spoke-local cache-of-record rows (SQLite tables plan_projection / plan_projection_run) ----

/// <summary>One row of the spoke-local `plan_projection` table. `ProjectionJson` is the
/// Agent HQ envelope (contractVersion + engine projection), never a raw per-plan snapshot.</summary>
public sealed class PlanProjectionCacheRow
{
    public string RepositoryId { get; set; } = "";
    public string PlanId { get; set; } = "";
    public string PlanFile { get; set; } = "";
    public string ProjectionJson { get; set; } = "";
    public long UpdatedAt { get; set; }
}

/// <summary>One row of the spoke-local `plan_projection_run` table (one per repository).</summary>
public sealed class PlanProjectionRunRow
{
    public string RepositoryId { get; set; } = "";
    public int ContractVersion { get; set; } = 1;
    public string LastAttemptAt { get; set; } = "";
    public string LastSuccessAt { get; set; } = "";
    public string LastEngineHead { get; set; } = "";
    public string LastFetchState { get; set; } = "";
    public long LastOk { get; set; }
    public string LastError { get; set; } = "";
    public long UpdatedAt { get; set; }
}

/// <summary>An effective envelope row handed to the snapshot builder. PlanFile/PlanId come
/// from the engine block; the envelope may have been runtime-downgraded to stale (§E.4).</summary>
public sealed class PlanProjectionEffectiveRow
{
    public string RepositoryId { get; set; } = "";
    public string PlanId { get; set; } = "";
    public string PlanFile { get; set; } = "";
    public string ProjectionJson { get; set; } = "";
}

/// <summary>Result of one engine refresh (the public test/operations return; not a wire shape
/// and never a source for the hub read model).</summary>
public sealed record PlanProjectionRunResult(
    bool Ok, string Error, int ExitCode, string FetchState, string EngineHead,
    int PlanCount, bool TimedOut, long DurationMilliseconds);
