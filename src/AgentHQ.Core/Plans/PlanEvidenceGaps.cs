using System.Text.RegularExpressions;

namespace AgentHQ.Core.Plans;

/// <summary>A deterministic evidence gap detected at done time (report-evidence). Pure data;
/// PlanService stores it as a first-class row.</summary>
public sealed record PlanEvidenceGapInfo(string Kind, string Reason, string? Detail);

public static class PlanEvidenceGapKinds
{
    public const string WriteupCaptureUnreachable = "writeup-capture-unreachable";
    public const string WriteupMissing = "writeup-missing";
}

/// <summary>
/// Deterministic write-up evidence-gap detection from the plan's Status Log tokens
/// (report-evidence). The verify/done workflow records either
/// <c>FEATURE_WRITEUP: published id=… link=…</c> / <c>FEATURE_WRITEUP: sent link=…</c>
/// (evidence exists) or <c>FEATURE_WRITEUP: skip reason=…</c> (deliberate skips
/// <c>not-user-visible</c> / <c>tools-missing</c>; <c>capture-unreachable</c> is a gap).
/// Rules:
/// - a linked write-up or a logged published/sent-link token = no gap;
/// - <c>capture-unreachable</c> skip = gap <c>writeup-capture-unreachable</c>;
/// - a deliberate skip (<c>not-user-visible</c>, <c>tools-missing</c>) = no gap;
/// - otherwise = gap <c>writeup-missing</c>.
/// Parsing is literal and deterministic; only the Status Log section is scanned when the
/// document has one (tokens quoted in the body are not evidence).
/// </summary>
public static partial class PlanEvidenceGapDetector
{
    public const string TokenPrefix = "FEATURE_WRITEUP:";
    public const string CaptureUnreachable = "capture-unreachable";
    public const string MissingReason = "no-writeup";

    public static readonly IReadOnlyList<string> DeliberateSkipReasons = new[]
    {
        "not-user-visible", "tools-missing"
    };

    public const string CaptureUnreachableDetail =
        "Status Log records FEATURE_WRITEUP: skip reason=capture-unreachable";
    public const string MissingDetail =
        "done with no linked write-up and no deliberate skip token";

    [GeneratedRegex(@"skip\s+reason\s*=\s*([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex SkipReason();

    // Anchored to the token form after "FEATURE_WRITEUP:" so prose such as "not published"
    // or "unpublished" in a skip line cannot suppress a capture-unreachable gap.
    [GeneratedRegex(@"^\s*published\b", RegexOptions.IgnoreCase)]
    private static partial Regex PublishedToken();

    [GeneratedRegex(@"^\s*sent\s+link\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex SentLinkToken();

    public static IReadOnlyList<PlanEvidenceGapInfo> Detect(string? markdown, bool hasLinkedWriteup)
    {
        var body = PlanDocument.Section(markdown ?? "", "Status Log") ?? (markdown ?? "");
        var evidence = false;
        string? lastSkip = null;
        foreach (var raw in body.Replace("\r\n", "\n").Split('\n'))
        {
            var idx = raw.IndexOf(TokenPrefix, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) continue;
            var tail = raw[(idx + TokenPrefix.Length)..];
            // Published/sent-link evidence anywhere suppresses a gap (a recovered plan must
            // not carry a stale capture-unreachable gap).
            if (PublishedToken().IsMatch(tail) || SentLinkToken().IsMatch(tail)) evidence = true;
            foreach (Match match in SkipReason().Matches(tail))
                lastSkip = match.Groups[1].Value.Trim().ToLowerInvariant();
        }

        if (hasLinkedWriteup || evidence)
            return Array.Empty<PlanEvidenceGapInfo>();
        // Latest skip token wins.
        if (lastSkip == CaptureUnreachable)
            return new[]
            {
                new PlanEvidenceGapInfo(PlanEvidenceGapKinds.WriteupCaptureUnreachable,
                    CaptureUnreachable, CaptureUnreachableDetail)
            };
        if (lastSkip is not null && DeliberateSkipReasons.Contains(lastSkip, StringComparer.Ordinal))
            return Array.Empty<PlanEvidenceGapInfo>();
        return new[]
        {
            new PlanEvidenceGapInfo(PlanEvidenceGapKinds.WriteupMissing, MissingReason, MissingDetail)
        };
    }
}
