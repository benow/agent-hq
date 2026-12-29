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

/// <summary>Actor harness vocabulary (plan-report-metadata R6, report-evidence). The harness
/// is resolved server-side from the authenticated caller (cookie -> <see cref="Human"/>,
/// bearer -> the identity harness or username, loopback session -> its provider, loopback
/// with no session -> <see cref="Local"/>). <see cref="Unknown"/> survives only on legacy
/// stored rows; new writes never store it. An explicit client harness is ignored.</summary>
public static class PlanHarness
{
    public const string Unknown = "unknown";
    public const string Human = "human";
    public const string Local = "local";
    public const int MaxLength = 40;

    public static string Normalize(string? raw)
    {
        var text = (raw ?? "").Trim().ToLowerInvariant();
        if (text.Length == 0) return Unknown;
        if (text.Length > MaxLength)
            throw new ArgumentException($"harness must be at most {MaxLength} characters (got {text.Length})", nameof(raw));
        return text;
    }

    /// <summary>Write-path default (report-evidence): an omitted harness resolves to
    /// <see cref="Local"/> rather than <see cref="Unknown"/>, so no new transition is ever
    /// attributed to "unknown".</summary>
    public static string NormalizeOrDefault(string? raw)
    {
        var text = (raw ?? "").Trim();
        return text.Length == 0 ? Local : Normalize(text);
    }

    /// <summary>An identity's harness as stored by the admin surface: trimmed lowercase,
    /// empty (or the legacy "unknown") means "not set" (null) so the bearer resolver falls
    /// back to the identity username.</summary>
    public static string? NormalizeIdentity(string? raw)
    {
        var text = (raw ?? "").Trim().ToLowerInvariant();
        if (text.Length == 0) return null;
        if (text.Length > MaxLength)
            throw new ArgumentException($"harness must be at most {MaxLength} characters (got {text.Length})", nameof(raw));
        return text == Unknown ? null : text;
    }

    /// <summary>Bearer/cookie resolution for an authenticated identity: the stored identity
    /// harness when usable, else the identity username; <see cref="Local"/> when neither is
    /// available. Never yields <see cref="Unknown"/>.</summary>
    public static string FromIdentity(string? harness, string? username)
    {
        var h = (harness ?? "").Trim().ToLowerInvariant();
        if (h.Length > 0 && h != Unknown)
            return h.Length > MaxLength ? h[..MaxLength] : h;
        var u = (username ?? "").Trim().ToLowerInvariant();
        if (u.Length == 0) return Local;
        return u.Length > MaxLength ? u[..MaxLength] : u;
    }
}

/// <summary>Done gate (report-evidence): a plan may enter <c>done</c> only when its report
/// metadata declares a non-empty user impact and origin. Engineering-only work is explicit:
/// the userImpact value <see cref="EngineeringOnlyUserImpact"/>; origin is always required
/// (provenance is never "no origin"). Pure rule; PlanService applies it to every path into
/// done after applying the plan document's declared metadata.</summary>
public static class PlanDoneGate
{
    public const string EngineeringOnlyUserImpact = "No user impact — engineering only";

    /// <summary>Returns null when the plan is ready for done, else a clear refusal naming the
    /// missing field(s) and the explicit engineering-only value.</summary>
    public static string? Validate(string? userImpact, string? origin)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(userImpact)) missing.Add("userImpact");
        if (string.IsNullOrWhiteSpace(origin)) missing.Add("origin");
        if (missing.Count == 0) return null;
        return "done refused: missing required report metadata: " + string.Join(", ", missing) + ". " +
               "Declare the missing header line(s) (User impact: / Origin:) in the plan file or set them with " +
               "set_plan_metadata before marking done. For engineering-only work set userImpact to " +
               $"\"{EngineeringOnlyUserImpact}\"; origin is always required.";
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
