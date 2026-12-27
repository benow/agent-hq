using System.Text.RegularExpressions;

namespace AgentHQ.Core.Plans;

/// <summary>Author-facing plan metadata limits and validation (plan-report-metadata R1–R5).
/// Everything here is deterministic and model-free: explicit values are validated (never
/// silently truncated); plan-document values are applied only for fields the document
/// declares.</summary>
public static class PlanMetadataLimits
{
    public const int TitleMax = 200;
    public const int SummaryMax = 240;
    public const int UserImpactMax = 400;
    public const int OriginMax = 240;
}

/// <summary>Explicit actor harness on write tools (plan-report-metadata R6). Never guessed
/// from a session id; omitted means <see cref="Unknown"/>.</summary>
public static class PlanHarness
{
    public const string Unknown = "unknown";
    public const int MaxLength = 40;

    public static string Normalize(string? raw)
    {
        var text = (raw ?? "").Trim().ToLowerInvariant();
        if (text.Length == 0) return Unknown;
        if (text.Length > MaxLength)
            throw new ArgumentException($"harness must be at most {MaxLength} characters (got {text.Length})", nameof(raw));
        return text;
    }
}

/// <summary>Waiting-on vocabulary (plan-report-metadata R4): who the blocked plan waits on.</summary>
public static class PlanWaitingOn
{
    public static readonly IReadOnlyList<string> Allowed = new[] { "andy", "agent", "external" };

    public static string? Normalize(string? raw)
    {
        var text = (raw ?? "").Trim().ToLowerInvariant();
        if (text.Length == 0) return null;
        if (!Allowed.Contains(text))
            throw new ArgumentException(
                $"waitingOn must be one of {string.Join("|", Allowed)} (got '{raw}')", nameof(raw));
        return text;
    }
}

/// <summary>Result of parsing a plan markdown document's metadata declarations. A nullable
/// scalar with its Declares flag false was not declared by the document; true with null means
/// the document explicitly cleared it. Same for relationship lists: null + Declares false =
/// untouched; empty list + Declares true = cleared.</summary>
public sealed record PlanDocumentMetadata(
    string? Title,
    bool DeclaresSummary, string? Summary,
    bool DeclaresUserImpact, string? UserImpact,
    bool DeclaresOrigin, string? Origin,
    bool DeclaresWaitingOn, string? WaitingOn,
    bool DeclaresDependsOn, IReadOnlyList<string>? DependsOn,
    bool DeclaresSupersedes, IReadOnlyList<string>? Supersedes,
    bool DeclaresSupersededBy, IReadOnlyList<string>? SupersededBy);

/// <summary>An explicit metadata patch from the metadata tool / REST endpoint. Has* marks a
/// supplied field; a supplied empty string (or empty list) clears it. Unsupplied fields are
/// left untouched so a later document parse that does not declare a field cannot revert an
/// explicit write.</summary>
public sealed class PlanMetadataPatch
{
    public bool HasTitle { get; set; }
    public string? Title { get; set; }
    public bool HasSummary { get; set; }
    public string? Summary { get; set; }
    public bool HasUserImpact { get; set; }
    public string? UserImpact { get; set; }
    public bool HasOrigin { get; set; }
    public string? Origin { get; set; }
    public bool HasWaitingOn { get; set; }
    public string? WaitingOn { get; set; }
    public bool HasDependsOn { get; set; }
    public IReadOnlyList<string>? DependsOn { get; set; }
    public bool HasSupersedes { get; set; }
    public IReadOnlyList<string>? Supersedes { get; set; }
    public bool HasSupersededBy { get; set; }
    public IReadOnlyList<string>? SupersededBy { get; set; }

    public bool HasAny => HasTitle || HasSummary || HasUserImpact || HasOrigin || HasWaitingOn
                          || HasDependsOn || HasSupersedes || HasSupersededBy;
}

/// <summary>Done-state facts (plan-report-metadata R5). Optional and never inferred by the
/// hub: only values supplied by the caller are recorded.</summary>
public sealed class PlanOutcomeFacts
{
    public string? VerifiedBy { get; set; }
    public DateTimeOffset? VerifiedAt { get; set; }
    public string? LandedSha { get; set; }
    public string? DeployedSha { get; set; }
    public string? DeployRunId { get; set; }
    public DateTimeOffset? DoneAt { get; set; }

    public bool HasAny => !string.IsNullOrWhiteSpace(VerifiedBy) || VerifiedAt is not null
                          || !string.IsNullOrWhiteSpace(LandedSha) || !string.IsNullOrWhiteSpace(DeployedSha)
                          || !string.IsNullOrWhiteSpace(DeployRunId) || DoneAt is not null;
}

/// <summary>Validation for explicit metadata writes: trim, validate length, never truncate.
/// Empty normalizes to null (clear).</summary>
public static class PlanMetadataValidation
{
    public static string? ValidateTitle(string? raw) => ValidateLength(raw, PlanMetadataLimits.TitleMax, "title");
    public static string? ValidateSummary(string? raw) => ValidateLength(raw, PlanMetadataLimits.SummaryMax, "summary");
    public static string? ValidateUserImpact(string? raw) => ValidateLength(raw, PlanMetadataLimits.UserImpactMax, "userImpact");
    public static string? ValidateOrigin(string? raw) => ValidateLength(raw, PlanMetadataLimits.OriginMax, "origin");

    public static string? ValidateLength(string? raw, int max, string field)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return null;
        if (text.Length > max)
            throw new ArgumentException($"{field} must be at most {max} characters (got {text.Length})", field);
        return text;
    }

    public static string? ValidateSha(string? raw, string field)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return null;
        if (text.Length > 200)
            throw new ArgumentException($"{field} must be at most 200 characters (got {text.Length})", field);
        return text;
    }

    public static string? ValidateHarness(string? raw) => PlanHarness.Normalize(raw);

    /// <summary>Document values are applied only when they fit the limit; over-long values are
    /// refused with a warning (never silently truncated) and leave the stored value untouched.</summary>
    public static bool TryValidateDocumentValue(string? raw, int max, out string? value)
    {
        var text = (raw ?? "").Trim();
        value = text.Length == 0 ? null : text;
        return text.Length <= max;
    }
}
