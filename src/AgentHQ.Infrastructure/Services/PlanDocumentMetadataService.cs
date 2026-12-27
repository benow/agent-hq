using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;

namespace AgentHQ.Infrastructure.Services;

/// <summary>
/// Deterministic application of plan-document metadata (plan-report-metadata R1–R4) and
/// resolution of slug/id relationship references. Shared by submit/adopt, the plan-file
/// watcher, content writes and the startup backfill, so every path applies the same merge
/// rule: the document updates only fields it declares; an explicit metadata write for a
/// field the document does not declare is never reverted by a later parse.
/// </summary>
public static class PlanDocumentMetadataService
{
    /// <summary>Scalar metadata for a brand-new registration, computed before the row insert
    /// so the row and its plan.created event carry the declared values without a second
    /// write/await window. Relationships are applied after insert (they need the row id).</summary>
    public static (string Title, string Summary, string? UserImpact, string? Origin, string? WaitingOn)
        InitialScalars(string name, string markdown, string description)
    {
        var parsed = PlanDocument.Metadata(markdown);
        var title = parsed.Title ?? name;
        if (title.Length > PlanMetadataLimits.TitleMax) title = title[..PlanMetadataLimits.TitleMax].TrimEnd();
        string summary;
        if (parsed.DeclaresSummary
            && PlanMetadataValidation.TryValidateDocumentValue(parsed.Summary, PlanMetadataLimits.SummaryMax, out var s)
            && s is not null)
            summary = s;
        else
            summary = string.IsNullOrWhiteSpace(description) ? PlanDescription.Derive(markdown) : description.Trim();
        if (summary.Length > PlanMetadataLimits.SummaryMax) summary = summary[..PlanMetadataLimits.SummaryMax];
        string? userImpact = null;
        if (parsed.DeclaresUserImpact
            && PlanMetadataValidation.TryValidateDocumentValue(parsed.UserImpact, PlanMetadataLimits.UserImpactMax, out var ui))
            userImpact = ui;
        string? origin = null;
        if (parsed.DeclaresOrigin
            && PlanMetadataValidation.TryValidateDocumentValue(parsed.Origin, PlanMetadataLimits.OriginMax, out var o))
            origin = o;
        string? waitingOn = null;
        if (parsed.DeclaresWaitingOn)
        {
            try { waitingOn = PlanWaitingOn.Normalize(parsed.WaitingOn); }
            catch (ArgumentException) { waitingOn = null; }
        }
        return (title, summary, userImpact, origin, waitingOn);
    }

    public static async Task<(PlanRow Plan, IReadOnlyList<string> Warnings)> ApplyDocumentAsync(
        IPlanStore store, PlanRow plan, string markdown, bool fillFallbacks, Serilog.ILogger log)
    {
        var parsed = PlanDocument.Metadata(markdown);
        var warnings = new List<string>();
        var patch = new PlanMetadataPatch();

        if (parsed.Title is not null)
        {
            if (!string.Equals(plan.Title, parsed.Title, StringComparison.Ordinal))
            {
                patch.HasTitle = true;
                patch.Title = parsed.Title;
            }
        }
        else if (fillFallbacks && string.IsNullOrWhiteSpace(plan.Title))
        {
            patch.HasTitle = true;
            patch.Title = plan.Name;
        }

        if (parsed.DeclaresSummary)
        {
            if (PlanMetadataValidation.TryValidateDocumentValue(parsed.Summary, PlanMetadataLimits.SummaryMax, out var summary))
            {
                if (!string.Equals(plan.Summary ?? "", summary ?? "", StringComparison.Ordinal))
                {
                    patch.HasSummary = true;
                    patch.Summary = summary;
                }
            }
            else
            {
                warnings.Add($"plan-document summary exceeds {PlanMetadataLimits.SummaryMax} characters; stored summary left unchanged");
                log.Warning("plan-document metadata skipped slug={Slug} field=summary reason=over-length",
                    plan.Slug);
            }
        }
        else if (fillFallbacks && string.IsNullOrWhiteSpace(plan.Summary))
        {
            var fallback = !string.IsNullOrWhiteSpace(plan.Description)
                ? plan.Description!.Trim()
                : PlanDescription.Derive(markdown);
            if (fallback.Length > 0)
            {
                var value = fallback.Length <= PlanMetadataLimits.SummaryMax
                    ? fallback
                    : fallback[..PlanMetadataLimits.SummaryMax];
                if (!string.Equals(plan.Summary ?? "", value, StringComparison.Ordinal))
                {
                    patch.HasSummary = true;
                    patch.Summary = value;
                }
            }
        }

        if (parsed.DeclaresUserImpact)
        {
            if (PlanMetadataValidation.TryValidateDocumentValue(parsed.UserImpact, PlanMetadataLimits.UserImpactMax, out var impact))
            {
                if (!string.Equals(plan.UserImpact ?? "", impact ?? "", StringComparison.Ordinal))
                {
                    patch.HasUserImpact = true;
                    patch.UserImpact = impact;
                }
            }
            else
            {
                warnings.Add($"plan-document user impact exceeds {PlanMetadataLimits.UserImpactMax} characters; stored userImpact left unchanged");
                log.Warning("plan-document metadata skipped slug={Slug} field=userImpact reason=over-length",
                    plan.Slug);
            }
        }

        if (parsed.DeclaresOrigin)
        {
            if (PlanMetadataValidation.TryValidateDocumentValue(parsed.Origin, PlanMetadataLimits.OriginMax, out var origin))
            {
                if (!string.Equals(plan.Origin ?? "", origin ?? "", StringComparison.Ordinal))
                {
                    patch.HasOrigin = true;
                    patch.Origin = origin;
                }
            }
            else
            {
                warnings.Add($"plan-document origin exceeds {PlanMetadataLimits.OriginMax} characters; stored origin left unchanged");
                log.Warning("plan-document metadata skipped slug={Slug} field=origin reason=over-length",
                    plan.Slug);
            }
        }

        if (parsed.DeclaresWaitingOn)
        {
            try
            {
                var normalized = PlanWaitingOn.Normalize(parsed.WaitingOn);
                if (!string.Equals(plan.WaitingOn, normalized, StringComparison.Ordinal))
                {
                    patch.HasWaitingOn = true;
                    patch.WaitingOn = normalized;
                }
            }
            catch (ArgumentException ex)
            {
                warnings.Add(ex.Message);
                log.Warning("plan-document metadata skipped slug={Slug} field=waitingOn reason={Reason}",
                    plan.Slug, ex.Message);
            }
        }

        var repoId = plan.RepositoryId;
        if (parsed.DeclaresDependsOn)
        {
            var (ids, depWarnings) = await ResolveLinksAsync(store, repoId, plan.Id,
                parsed.DependsOn ?? Array.Empty<string>(), "dependsOn", log, skipSelf: true);
            warnings.AddRange(depWarnings);
            await store.ClearDependenciesAsync(plan.Id);
            foreach (var id in ids)
            {
                if (!await store.AddDependencyAsync(plan.Id, id))
                {
                    var warning = $"dependsOn: edge to {id} refused (self-reference or cycle)";
                    warnings.Add(warning);
                    log.Warning("plan-document metadata skipped slug={Slug} field=dependsOn target={Target} reason=self-or-cycle",
                        plan.Slug, id);
                }
            }
        }

        if (parsed.DeclaresSupersedes)
        {
            var (ids, supWarnings) = await ResolveLinksAsync(store, repoId, plan.Id,
                parsed.Supersedes ?? Array.Empty<string>(), "supersedes", log, skipSelf: true);
            warnings.AddRange(supWarnings);
            await store.ReplaceSupersessionsAsync(plan.Id, ids);
        }

        if (parsed.DeclaresSupersededBy)
        {
            var (ids, supWarnings) = await ResolveLinksAsync(store, repoId, plan.Id,
                parsed.SupersededBy ?? Array.Empty<string>(), "supersededBy", log, skipSelf: true);
            warnings.AddRange(supWarnings);
            await store.ReplaceSupersededByAsync(plan.Id, ids);
        }

        var updated = patch.HasAny
            ? await store.UpdateMetadataAsync(plan.Id, patch) ?? plan
            : plan;
        foreach (var warning in warnings)
            log.Warning("plan-document metadata warning slug={Slug}: {Warning}", plan.Slug, warning);
        return (updated, warnings);
    }

    /// <summary>Hub-side preflight for a routed submit: computes the document-metadata warnings
    /// (over-length scalars, invalid waitingOn, unresolved relationship tokens) before the plan
    /// row exists on the spoke, using the same parser and warning shapes as ApplyDocumentAsync.
    /// Relationship tokens resolve against the supplied fleet-known plans (id or slug,
    /// case-insensitive slug); an unknown token is a warning, never a silent drop or a link.</summary>
    public static IReadOnlyList<string> PreflightDocumentWarnings(string? markdown, string repositoryId,
        IReadOnlyCollection<(string Id, string Slug)> knownPlans)
    {
        var parsed = PlanDocument.Metadata(markdown);
        var warnings = new List<string>();
        if (parsed.DeclaresSummary
            && !PlanMetadataValidation.TryValidateDocumentValue(parsed.Summary, PlanMetadataLimits.SummaryMax, out _))
            warnings.Add($"plan-document summary exceeds {PlanMetadataLimits.SummaryMax} characters; stored summary left unchanged");
        if (parsed.DeclaresUserImpact
            && !PlanMetadataValidation.TryValidateDocumentValue(parsed.UserImpact, PlanMetadataLimits.UserImpactMax, out _))
            warnings.Add($"plan-document user impact exceeds {PlanMetadataLimits.UserImpactMax} characters; stored userImpact left unchanged");
        if (parsed.DeclaresOrigin
            && !PlanMetadataValidation.TryValidateDocumentValue(parsed.Origin, PlanMetadataLimits.OriginMax, out _))
            warnings.Add($"plan-document origin exceeds {PlanMetadataLimits.OriginMax} characters; stored origin left unchanged");
        if (parsed.DeclaresWaitingOn)
        {
            try { PlanWaitingOn.Normalize(parsed.WaitingOn); }
            catch (ArgumentException ex) { warnings.Add(ex.Message); }
        }

        void CheckLinks(string field, IReadOnlyList<string>? tokens)
        {
            foreach (var raw in tokens ?? Array.Empty<string>())
            {
                var token = (raw ?? "").Trim().Trim('`', '"', '\'');
                if (token.Length == 0) continue;
                var found = false;
                foreach (var known in knownPlans)
                {
                    if (string.Equals(known.Id, token, StringComparison.Ordinal)
                        || string.Equals(known.Slug, token, StringComparison.OrdinalIgnoreCase))
                    {
                        found = true;
                        break;
                    }
                }
                if (!found)
                    warnings.Add($"{field}: unresolved plan '{token}' (no plan with that id or slug in repository {repositoryId})");
            }
        }

        if (parsed.DeclaresDependsOn) CheckLinks("dependsOn", parsed.DependsOn);
        if (parsed.DeclaresSupersedes) CheckLinks("supersedes", parsed.Supersedes);
        if (parsed.DeclaresSupersededBy) CheckLinks("supersededBy", parsed.SupersededBy);
        return warnings;
    }

    /// <summary>Resolves relationship tokens (plan ids or slugs within the repository). Every
    /// unresolved token produces a warning — never a silent drop.</summary>
    public static async Task<(IReadOnlyList<string> Ids, IReadOnlyList<string> Warnings)> ResolveLinksAsync(
        IPlanStore store, string repositoryId, string currentPlanId, IReadOnlyList<string> tokens,
        string field, Serilog.ILogger? log, bool skipSelf)
    {
        var ids = new List<string>();
        var warnings = new List<string>();
        var plans = await store.ListAsync(repoId: repositoryId);
        foreach (var raw in tokens)
        {
            var token = (raw ?? "").Trim().Trim('`', '"', '\'');
            if (token.Length == 0) continue;
            var match = plans.FirstOrDefault(p =>
                string.Equals(p.Id, token, StringComparison.Ordinal)
                || string.Equals(p.Slug, token, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                var warning = $"{field}: unresolved plan '{token}' (no plan with that id or slug in repository {repositoryId})";
                warnings.Add(warning);
                log?.Warning("plan metadata relation unresolved field={Field} token={Token} repository={Repo}",
                    field, token, repositoryId);
                continue;
            }
            if (match.Id == currentPlanId)
            {
                if (skipSelf)
                {
                    var warning = $"{field}: plan cannot reference itself ('{token}' ignored)";
                    warnings.Add(warning);
                    log?.Warning("plan metadata relation skipped field={Field} token={Token} reason=self",
                        field, token);
                }
                continue;
            }
            if (!ids.Contains(match.Id, StringComparer.Ordinal)) ids.Add(match.Id);
        }
        return (ids, warnings);
    }
}
