using System.Text.Json;
using AgentHQ.Api.Auth;
using AgentHQ.Api.Services;
using AgentHQ.Client;
using AgentHQ.Core.Domain;
using AgentHQ.Core.Digest;
using AgentHQ.Core.Plans;
using AgentHQ.Core.Events;
using AgentHQ.Infrastructure.Events;
using AgentHQ.Infrastructure.Services;
// BuildService is the operator picture for leases, UAT, and slow steps.
using AgentHQ.Infrastructure.Stores;
using AgentHQ.Models;

namespace AgentHQ.Api.Endpoints;

/// <summary>All REST endpoints except SSE (/events lives in SseEndpoints).</summary>
public static class ApiEndpoints
{
    public static async Task<IResult> Overview(
        IRepositoryStore repos, IPlanStore plans, ISessionStore sessions, IEventStore events,
        IWorkerStore workers, BuildService build)
    {
        var repositories = await repos.ListAsync();
        var gapRows = await plans.EvidenceGapsAsync();
        object[] HubGaps(string planId) => gapRows.Where(g => g.PlanId == planId)
            .Select(g => (object)new
            {
                kind = g.Kind, reason = g.Reason, detail = g.Detail, recordedAt = g.Recorded,
                recordedBy = g.RecordedBy, actorHarness = g.ActorHarness
            }).ToArray();
        bool HubHasGap(string planId) => gapRows.Any(g => g.PlanId == planId);
        var byStatus = new Dictionary<string, object>();
        foreach (var status in PlanStatusCodes.AllCodes)
        {
            var rows = await plans.ListAsync(status: status);
            if (rows.Count == 0) continue;
            byStatus[status] = rows.Select(p => new
            {
                p.Id, p.Slug, p.Name, title = string.IsNullOrWhiteSpace(p.Title) ? p.Name : p.Title,
                description = p.Description ?? "", summary = p.Summary ?? "",
                userImpact = p.UserImpact ?? "", origin = p.Origin ?? "",
                priority = p.Priority,
                blocked = p.IsBlockedBool, blockedReason = p.BlockedReason, waitingOn = p.WaitingOn,
                landedSha = p.LandedSha, deployedSha = p.DeployedSha, deployRunId = p.DeployRunId,
                verifiedBy = p.VerifiedBy, verifiedAt = p.Verified,
                doneAt = p.Done, factsBackfilled = p.FactsBackfilledBool,
                evidenceGaps = HubGaps(p.Id), hasEvidenceGap = HubHasGap(p.Id),
                progress = new { checkedCount = p.Checked, total = p.Total },
                session = p.SessionExternalId
            }).ToList();
        }
        var allRows = await plans.ListAsync();
        var blocked = allRows.Where(p => p.IsBlockedBool)
            .Select(p => new
            {
                p.Id, p.Slug, title = string.IsNullOrWhiteSpace(p.Title) ? p.Name : p.Title,
                summary = p.Summary ?? "", userImpact = p.UserImpact ?? "",
                description = p.Description ?? "", reason = p.BlockedReason,
                blockedReason = p.BlockedReason, waitingOn = p.WaitingOn, status = p.Status,
                factsBackfilled = p.FactsBackfilledBool,
                evidenceGaps = HubGaps(p.Id), hasEvidenceGap = HubHasGap(p.Id)
            }).ToList();
        var waitingOn = new
        {
            andy = allRows.Count(p => p.IsBlockedBool && p.WaitingOn == "andy"),
            agent = allRows.Count(p => p.IsBlockedBool && p.WaitingOn == "agent"),
            external = allRows.Count(p => p.IsBlockedBool && p.WaitingOn == "external")
        };
        var verificationQueue = (await plans.ListAsync(status: "implemented"))
            .Select(p => new
            {
                p.Id, p.Slug, title = string.IsNullOrWhiteSpace(p.Title) ? p.Name : p.Title,
                description = p.Description ?? "", summary = p.Summary ?? "",
                userImpact = p.UserImpact ?? "", implementedBy = p.ImplementedBySessionId,
                factsBackfilled = p.FactsBackfilledBool,
                evidenceGaps = HubGaps(p.Id), hasEvidenceGap = HubHasGap(p.Id)
            }).ToList();
        // The fleet's motion: spoke session projections joined with the hub's own, the
        // worker named so "who's working on what, since when" is one glance.
        var spokeSessions = new List<(string ExternalId, string Title, string Worker, string Repository,
            DateTimeOffset Updated, DateTimeOffset Started, string TaskType, string? LastOutcome)>();
        foreach (var w in await workers.ListAsync())
        {
            if (!WorkerService.IsOnline(w)) continue;
            foreach (var sess in await workers.ListSessionsAsync(w.Id))
            {
                var claims = (await workers.ListReposAsync(w.Id)).Select(r => r.RepoName).ToList();
                spokeSessions.Add((sess.ExternalId, sess.Title, w.Name,
                    claims.FirstOrDefault(c =>
                        (sess.RepositoryId ?? "").EndsWith(c, StringComparison.Ordinal)
                        || (sess.RepositoryId ?? "").EndsWith("-" + c, StringComparison.Ordinal)) ?? sess.RepositoryId ?? "",
                    DateTimeOffset.FromUnixTimeMilliseconds(sess.ExternalTimeUpdated),
                    DateTimeOffset.FromUnixTimeMilliseconds(sess.ExternalTimeCreated),
                    sess.TaskType, sess.LastOutcome));
            }
        }
        // Spoke plan projections join on session id too (the projection carries the session
        // that owns the plan) — build the spokes first, then the registry, so the
        // session→plan link is one map over both stores.
        var planBySession = (await plans.ListAsync()).Where(p => p.SessionExternalId is not null)
            .GroupBy(p => p.SessionExternalId!)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(p => p.Version).First().Slug);
        var spokes = new List<object>();
        foreach (var w in await workers.ListAsync())
        {
            var wPlans = await workers.ListPlansAsync(w.Id);
            if (wPlans.Count == 0) continue;
            var claims = (await workers.ListReposAsync(w.Id)).Select(r => r.RepoName).ToList();
            foreach (var p in wPlans.Where(p => p.SessionExternalId is not null))
                planBySession[p.SessionExternalId!] = p.Slug;
            spokes.Add(new
            {
                workerId = w.Id, name = w.Name, online = WorkerService.IsOnline(w),
                plans = wPlans.Select(p =>
                {
                    var gaps = ProjectedGaps(p.EvidenceGaps);
                    return new
                    {
                        p.Id, p.Slug, p.Name, title = string.IsNullOrWhiteSpace(p.Title) ? p.Name : p.Title,
                        description = p.Description ?? "", summary = p.Summary ?? "",
                        userImpact = p.UserImpact ?? "", origin = p.Origin ?? "",
                        status = p.Status, priority = p.Priority,
                        blocked = p.IsBlocked != 0, blockedReason = p.BlockedReason, waitingOn = p.WaitingOn,
                        landedSha = p.LandedSha, deployedSha = p.DeployedSha, deployRunId = p.DeployRunId,
                        verifiedBy = p.VerifiedBy,
                        verifiedAt = p.VerifiedAt is { } va ? DateTimeOffset.FromUnixTimeMilliseconds(va) : (DateTimeOffset?)null,
                        doneAt = p.DoneAt is { } da ? DateTimeOffset.FromUnixTimeMilliseconds(da) : (DateTimeOffset?)null,
                        factsBackfilled = p.FactsBackfilled != 0,
                        evidenceGaps = gaps,
                        hasEvidenceGap = gaps.Count > 0,
                        progress = new { checkedCount = p.Checked, total = p.Total },
                        repository = claims.FirstOrDefault(c =>
                            p.RepositoryId.EndsWith(c, StringComparison.Ordinal)
                            || p.RepositoryId.EndsWith("-" + c, StringComparison.Ordinal)) ?? p.RepositoryId,
                        markdown = p.Markdown, routed = true, updated = p.UpdatedAt, version = p.Version,
                        session = p.SessionExternalId
                    };
                })
            });
        }
        // The sessions registry (sessions-now-truth-cluster): ONE recency-ordered pulse,
        // hub and spokes interleaved, each entry self-describing — who, what, since when,
        // derived activity status, and the plan it is working (joined from the plan side,
        // the only direction the link exists in). The panel is a pulse, not an archive.
        var now = DateTimeOffset.UtcNow;
        var hubEntries = (await sessions.ListAsync()).Select(s => new
        {
            externalId = s.ExternalId, title = s.Title, worker = (string?)null,
            repository = s.RepositoryId, updated = s.Updated, started = (DateTimeOffset?)s.Created,
            status = SessionStore.DeriveStatus(s, now),
            taskType = s.TaskType, lastOutcome = s.LastOutcome ?? "",
            planSlug = planBySession.TryGetValue(s.ExternalId, out var slug) ? slug : null
        });
        var spokeEntries = spokeSessions.Select(s => new
        {
            externalId = s.ExternalId, title = s.Title, worker = (string?)s.Worker,
            repository = (string?)s.Repository, updated = s.Updated, started = (DateTimeOffset?)s.Started,
            status = now - s.Updated <= TimeSpan.FromMinutes(30) ? "active" : "idle",
            taskType = s.TaskType, lastOutcome = s.LastOutcome ?? "",
            planSlug = planBySession.TryGetValue(s.ExternalId, out var slug) ? slug : null
        });
        var recentSessions = hubEntries.Concat(spokeEntries)
            .OrderByDescending(s => s.updated).Take(15).ToList();
        return Results.Json(new
        {
            repositories = repositories.Select(r => new { r.Id, r.RootPath, r.IsDefaultBool }),
            plans = byStatus,
            spokes,
            blocked,
            waitingOn,
            verificationQueue,
            recentSessions,
            lastEventSeq = await events.LastSeqAsync(),
            build = await build.StatusAsync()
        });
    }

    public static WebApplication MapRepositories(this WebApplication app)
    {
        app.MapGet("/repositories", async (FleetService fleet) =>
            Results.Json((await fleet.ListRepositoriesAsync()).Select(r => new
            {
                r.Id, r.RootPath, r.Provider, r.ExternalId, r.PlansDir, @default = r.IsDefault,
                firstSeen = r.FirstSeen, worker = r.Worker
            })));

        app.MapPost("/repositories", async (RegisterRepoRequest req, IRepositoryStore store, PlanService plans) =>
        {
            if (string.IsNullOrWhiteSpace(req.RootPath) || !Directory.Exists(Path.GetFullPath(req.RootPath)))
                return Results.BadRequest(new { error = "rootPath must be an existing directory" });
            var repo = await store.RegisterAsync(req.RootPath, "zcode", externalId: null, req.IsDefault == true);
            plans.StartWatcher(repo);
            await plans.IndexLessonsAsync(repo);
            return Results.Created($"/repositories/{repo.Id}", new { repo.Id, repo.RootPath });
        });
        return app;
    }

    public static WebApplication MapSessions(this WebApplication app)
    {
        app.MapGet("/sessions", async (string? repo, string? status, DateTimeOffset? updatedSince,
            string? repoRootPath, IRepositoryStore repositories, ISessionStore sessions, IAgentProvider provider) =>
        {
            // Read-through list: the provider is authoritative for filtering by freshness.
            var repoRef = repo ?? repoRootPath;
            string? rootPath = null;
            if (repoRef is not null)
            {
                var row = await repositories.GetAsync(repoRef);
                if (row is null) return Results.BadRequest(new { error = $"unknown repository '{repoRef}'" });
                rootPath = row.RootPath;
            }
            var result = await provider.ListSessionsAsync(new SessionQuery(rootPath, updatedSince, status));
            return Results.Json(result.Select(s => new
            {
                s.Id, s.Title, rootPath = s.RootPath, s.TaskType, s.LastOutcome,
                s.TimeCreated, s.TimeUpdated, status = s.Status(DateTimeOffset.UtcNow)
            }));
        });

        app.MapGet("/sessions/{id}", async (string id, IAgentProvider provider, ISessionStore sessions) =>
        {
            var detail = await provider.GetSessionAsync(id);
            var mirror = await sessions.GetAsync(id);
            return detail is null && mirror is null
                ? Results.NotFound()
                : Results.Json(new
                {
                    detail?.Info,
                    mirror?.RepositoryId,
                    firstUserMessage = detail?.FirstUserMessageExcerpt ?? mirror?.FirstUserMessageExcerpt
                });
        });

        app.MapGet("/sessions/{id}/digest", async (string id, int? budget, IAgentProvider provider) =>
        {
            var detail = await provider.GetSessionAsync(id);
            if (detail is null) return Results.NotFound();
            var delta = await provider.GetMessagesAsync(id, new SessionMessageQuery());
            return Results.Text(DigestBuilder.Render(detail.Info, delta.Messages, budget ?? DigestBuilder.DefaultBudget),
                "text/markdown");
        });

        app.MapGet("/sessions/{id}/messages", async (string id, long? after, string? include, IAgentProvider provider) =>
        {
            var includeSet = (include ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var delta = await provider.GetMessagesAsync(id, new SessionMessageQuery(
                after,
                IncludeReasoning: includeSet.Contains("reasoning"),
                IncludeTool: includeSet.Contains("tool"),
                IncludeSteps: includeSet.Contains("steps")));
            return Results.Json(new { id, messages = delta.Messages, maxSequence = delta.MaxSequence });
        });
        return app;
    }

    public static WebApplication MapPlans(this WebApplication app)
    {
        // Activity dashboard (activity-dashboard plan): mapped from the ApiEndpoints group
        // Program.cs already calls, so the composition root stays untouched.
        app.MapDashboard();

        app.MapPost("/plans", async (SubmitPlanRequest req, FleetService fleet) =>
        {
            // One path for REST and MCP: hub-local write/adopt or downward routing to the
            // owning spoke (the tree lives there). Status-code semantics live in FleetService.
            // An optional declared write scope (collision-guards R2) validates on both routes.
            // Authors should write the plan complete at the start: the Title as the first H1,
            // plus Summary:, User impact:, Origin: and relationship lines (Depends on: /
            // Supersedes: / Superseded by:) — the metadata is parsed from the markdown.
            var outcome = await fleet.SubmitAsync(req.Repo ?? "", req.Name, req.Markdown, req.Slug,
                req.FilePath, "submittal", description: req.Description, writeScope: req.WriteScope);
            if (!outcome.Ok)
                return outcome.StatusCode == 422
                    ? Results.Json(new { ok = false, error = outcome.Error, detail = outcome.Detail }, statusCode: 422)
                    : Results.Json(new { error = outcome.Error, detail = outcome.Detail }, statusCode: outcome.StatusCode);
            if (outcome.Routed)
                return Results.Accepted(null, new
                {
                    routed = true, workerId = outcome.WorkerId, commandId = outcome.CommandId,
                    warnings = outcome.Warnings
                });
            var plan = outcome.Plan!;
            if (outcome.Adopted)
                return Results.Json(
                    new { plan.Id, plan.Slug, plan.Name, Title = PlanTitle(plan), plan.Status,
                        description = plan.Description ?? "", summary = plan.Summary ?? "",
                        userImpact = plan.UserImpact ?? "", origin = plan.Origin ?? "",
                        waitingOn = plan.WaitingOn,
                        adopted = true, existing = outcome.Existing,
                        warnings = outcome.Warnings, file = plan.FilePath },
                    statusCode: outcome.StatusCode);
            return Results.Created($"/plans/{plan.Id}",
                new { plan.Id, plan.Slug, plan.Name, Title = PlanTitle(plan), plan.Status,
                    description = plan.Description ?? "", summary = plan.Summary ?? "",
                    userImpact = plan.UserImpact ?? "", origin = plan.Origin ?? "",
                    waitingOn = plan.WaitingOn,
                    warnings = outcome.Warnings, file = plan.FilePath });
        });

        app.MapGet("/plans", async (string? repo, string? status, bool? ready, bool? blocked, bool? now,
            bool? includeClaimed, FleetService fleet) =>
        {
            var rows = await fleet.ListPlansAsync(repo, status, ready, blocked, now, includeClaimed);
            return Results.Json(rows.Select(PlanListItemJson));
        });

        app.MapGet("/plans/{id}", async (string id, FleetService fleet, FeatureWriteupService writeups) =>
        {
            var detail = await fleet.GetPlanAsync(id);
            if (detail is null)
                return Results.NotFound(new { ok = false, error = "not_found", detail = $"no plan {id}" });
            var plan = detail.Plan;
            // R2 completion evidence: write-ups linked to this plan (hub-side store, including
            // spoke-projected plan ids) feed the drawer's Evidence tab.
            var linkedWriteups = await writeups.ListByPlanAsync(plan.Id);
            // dependsOn and the compatibility alias `dependencies` agree for hub-local and
            // spoke-projected plans alike (the snapshot carries the same relation list).
            var effectiveDependsOn = detail.Dependencies.Count > 0
                ? detail.Dependencies
                : (plan.DependsOn ?? Array.Empty<PlanDependencyView>());
            // D12: a registration whose file is gone is reported, not thrown. The registration
            // itself is still readable — it names the missing path and the remedy.
            return Results.Json(new
            {
                plan.Id, plan.Slug, plan.Name, title = PlanTitle(plan), plan.Description,
                summary = plan.Summary ?? "", userImpact = plan.UserImpact ?? "",
                origin = plan.Origin ?? "", plan.Status, priority = plan.Priority,
                plan.RepositoryId, worker = plan.Worker,
                blocked = plan.IsBlocked, blockedReason = plan.BlockedReason,
                waitingOn = plan.WaitingOn,
                landedSha = plan.LandedSha, deployedSha = plan.DeployedSha,
                deployRunId = plan.DeployRunId, verifiedBy = plan.VerifiedBy,
                verifiedAt = plan.VerifiedAt, doneAt = plan.DoneAt,
                factsBackfilled = plan.FactsBackfilled,
                evidenceGaps = GapsJson(plan.EvidenceGaps),
                hasEvidenceGap = plan.HasEvidenceGap,
                dependsOn = LinksOf(effectiveDependsOn), unblocks = LinksOf(plan.Unblocks),
                supersedes = LinksOf(plan.Supersedes), supersededBy = LinksOf(plan.SupersededBy),
                session = plan.SessionExternalId, implementedBy = plan.ImplementedBySessionId,
                claimedBy = plan.ClaimedBy, claimedAt = plan.ClaimedAt,
                claimWorktree = plan.ClaimWorktree, claimBranch = plan.ClaimBranch,
                writeScope = plan.WriteScope,
                clashes = plan.Clashes,
                progress = new { checkedCount = plan.Checked, total = plan.Total },
                plan.Version, updated = plan.Updated, file = plan.FilePath,
                fileMissing = detail.FileMissing ? (bool?)true : null,
                fileError = detail.ContentError,
                dependencies = effectiveDependsOn.Select(d => new { d.Id, d.Slug, d.Status }),
                history = detail.History.Select(h => new
                {
                    h.FromStatus, h.ToStatus, h.ActorType, h.ActorSessionId, h.ActorHarness, h.Command,
                    h.GitHead, h.Note, separationOfDutiesWarning = h.SeparationOfDutiesWarning,
                    viaShortcut = h.ViaShortcut, at = h.At
                }),
                writeups = linkedWriteups,
                derived = ProjectionWire.Derived(plan.Derived)
            });
        });

        app.MapGet("/plans/{id}/content", async (string id, FleetService fleet) =>
        {
            var detail = await fleet.GetPlanAsync(id);
            if (detail is null)
                return Results.NotFound(new { ok = false, error = "not_found", detail = $"no plan {id}" });
            return detail.Content is not null
                ? Results.Text(detail.Content, "text/markdown")
                : Results.NotFound(new { ok = false, error = "not_found", detail = detail.ContentError });
        });

        // D11: re-point a registration at another file (admin: andy from the browser, openclaw
        // from MCP). The file must live under this repository's own plans directory.
        app.MapPatch("/plans/{id}/file", async (string id, RepointRequest req, IPlanStore store,
            PlanService svc) =>
        {
            var plan = await store.GetAsync(id);
            if (plan is null) return Results.NotFound(new { ok = false, error = "not_found", detail = $"no plan {id}" });
            var outcome = await svc.RepointFileAsync(plan, req.Path ?? "", req.By ?? "andy");
            return outcome.Ok
                ? Results.Ok(new { id = outcome.Plan!.Id, file = outcome.Plan.FilePath })
                : Results.UnprocessableEntity(new { ok = false, error = "scope_denied", detail = outcome.Error });
        });

        // D11: delete the registration, never the file. 404 when unknown.
        app.MapDelete("/plans/{id}", async (string id, string? by, IPlanStore store, PlanService svc) =>
        {
            var plan = await store.GetAsync(id);
            if (plan is null) return Results.NotFound(new { ok = false, error = "not_found", detail = $"no plan {id}" });
            var outcome = await svc.DeleteAsync(plan, by ?? "andy");
            return Results.Ok(new
            {
                ok = true, id = plan.Id, slug = plan.Slug, file = plan.FilePath, fileKept = true,
                warnings = outcome.Warnings
            });
        });

        app.MapPut("/plans/{id}/content", async (string id, UpdateContentRequest req, IPlanStore store, PlanService svc) =>
        {
            var plan = await store.GetAsync(id);
            if (plan is null) return Results.NotFound(new { ok = false, error = "not_found", detail = $"no plan {id}" });
            var updated = await svc.WriteContentAsync(plan, req.Markdown ?? "");
            return Results.Ok(new { updated.Id, updated.Version, progress = new { checkedCount = updated.Checked, total = updated.Total } });
        });


        app.MapPatch("/plans/{id}", async (string id, PatchPlanRequest req, IPlanStore store,
            PlanService svc, IEventStore events, FleetService fleet) =>
        {
            var plan = await store.GetAsync(id);
            if (plan is null)
            {
                // Spoke-projected plan: route the metadata update to its owning spoke.
                var projection = await fleet.GetProjectionAsync(id);
                if (projection is null) return Results.NotFound();
                var claim = await fleet.FindClaimAsync(projection.WorkerId, projection.RepositoryId);
                if (claim is null)
                    return Results.UnprocessableEntity(new { ok = false,
                        error = $"repository for plan '{projection.Slug}' is not claimed by a spoke" });
                var commandId = await fleet.RouteMetaAsync(claim, projection.Slug, req.Priority,
                    req.SessionId, "andy", "andy");
                return Results.Accepted(null, new
                {
                    ok = true, routed = true, workerId = projection.WorkerId, commandId
                });
            }
            await store.UpdateMetaAsync(id, req.Priority, req.SessionId);
            if (req.SessionId is not null && plan.SessionExternalId is null)
                await events.AppendAsync(EventTypes.PlanSessionLinked, new
                {
                    planId = id, slug = plan.Slug, sessionId = req.SessionId, via = "PATCH"
                });
            return Results.Ok(new { ok = true });
        });

        // Archived-plan close: mark done only when the file is already in done/ or archive/,
        // and re-point the registration. Same service as MCP close_archived_plan.
        app.MapPost("/plans/{id}/close-archived", async (string id, CloseArchivedRequest req,
            FleetService fleet, ISessionStore sessions, Microsoft.AspNetCore.Http.IHttpContextAccessor accessor) =>
        {
            var principal = accessor.HttpContext?.GetPrincipal();
            var by = string.IsNullOrWhiteSpace(req.By)
                ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name)
                    ? name : "andy"
                : req.By;
            var harness = await CallerHarness.ResolveAsync(accessor.HttpContext, sessions,
                string.IsNullOrWhiteSpace(req.SessionId) ? null : req.SessionId);
            var facts = new PlanOutcomeFacts
            {
                VerifiedBy = string.IsNullOrWhiteSpace(req.VerifiedBy) ? null : req.VerifiedBy.Trim(),
                VerifiedAt = req.VerifiedAt,
                LandedSha = string.IsNullOrWhiteSpace(req.LandedSha) ? null : req.LandedSha.Trim(),
                DeployedSha = string.IsNullOrWhiteSpace(req.DeployedSha) ? null : req.DeployedSha.Trim(),
                DeployRunId = string.IsNullOrWhiteSpace(req.DeployRunId) ? null : req.DeployRunId.Trim(),
                DoneAt = req.DoneAt
            };
            var outcome = await fleet.CloseArchivedAsync(id,
                string.IsNullOrWhiteSpace(req.ArchivedPath) ? null : req.ArchivedPath,
                by!, string.IsNullOrWhiteSpace(req.SessionId) ? null : req.SessionId,
                string.IsNullOrWhiteSpace(req.Note) ? null : req.Note,
                facts.HasAny ? facts : null, harness);
            if (!outcome.Ok)
                return outcome.StatusCode == 404
                    ? Results.NotFound(new { ok = false, error = "not_found", detail = outcome.Error })
                    : Results.UnprocessableEntity(new { ok = false, error = outcome.Error });
            if (outcome.Routed)
                return Results.Accepted(null, new
                {
                    ok = true, routed = true, workerId = outcome.WorkerId, commandId = outcome.CommandId
                });
            return Results.Ok(new
            {
                ok = true, status = outcome.Plan!.Status, file = outcome.Plan.FilePath,
                landedSha = outcome.Plan.LandedSha, deployedSha = outcome.Plan.DeployedSha,
                deployRunId = outcome.Plan.DeployRunId, verifiedBy = outcome.Plan.VerifiedBy,
                verifiedAt = outcome.Plan.Verified, doneAt = outcome.Plan.Done, warnings = outcome.Warnings
            });
        });

        // Duplicate-holder retire: delete the extra registration that holds an archive
        // path so close-archived can finish the canonical row. Same service as MCP.
        app.MapPost("/plans/{id}/retire-duplicate", async (string id, RetireDuplicateRequest req,
            FleetService fleet, Microsoft.AspNetCore.Http.IHttpContextAccessor accessor) =>
        {
            var principal = accessor.HttpContext?.GetPrincipal();
            var by = string.IsNullOrWhiteSpace(req.By)
                ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name)
                    ? name : "andy"
                : req.By;
            var outcome = await fleet.RetireDuplicateHolderAsync(id,
                string.IsNullOrWhiteSpace(req.CanonicalPlanId) ? null : req.CanonicalPlanId,
                by!, string.IsNullOrWhiteSpace(req.Note) ? null : req.Note);
            if (!outcome.Ok)
                return outcome.StatusCode == 404
                    ? Results.NotFound(new { ok = false, error = "not_found", detail = outcome.Error })
                    : Results.UnprocessableEntity(new { ok = false, error = outcome.Error });
            if (outcome.Routed)
                return Results.Accepted(null, new
                {
                    ok = true, routed = true, workerId = outcome.WorkerId, commandId = outcome.CommandId
                });
            return Results.Ok(new
            {
                ok = true, slug = outcome.Plan!.Slug, file = outcome.Plan.FilePath, fileKept = true,
                warnings = outcome.Warnings
            });
        });

        // Audited abandoned-plan restore (the explicit repair path): only an abandoned row,
        // only to the state-machine allowlist (never done/submitted), actor + reason recorded
        // as command restore_plan. Same service as MCP restore_plan.
        app.MapPost("/plans/{id}/restore", async (string id, RestorePlanRequest req,
            FleetService fleet, ISessionStore sessions, Microsoft.AspNetCore.Http.IHttpContextAccessor accessor) =>
        {
            var principal = accessor.HttpContext?.GetPrincipal();
            var by = string.IsNullOrWhiteSpace(req.By)
                ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name)
                    ? name : "andy"
                : req.By;
            var harness = await CallerHarness.ResolveAsync(accessor.HttpContext, sessions, req.SessionId);
            var note = string.IsNullOrWhiteSpace(req.Note) ? null : req.Note.Trim();
            if (note is null)
                return Results.UnprocessableEntity(new { ok = false, error = "restore_plan requires a reason (note)" });
            PlanStatus target;
            try { target = PlanStatusCodes.FromCode((req.Status ?? "").Trim()); }
            catch (ArgumentException) { return Results.BadRequest(new { error = $"unknown status '{req.Status}'" }); }
            var outcome = await fleet.RestoreAbandonedAsync(id, target, by!, req.SessionId, note, harness);
            if (!outcome.Ok)
                return outcome.StatusCode == 404
                    ? Results.NotFound(new { ok = false, error = "not_found", detail = outcome.Error })
                    : Results.UnprocessableEntity(new { ok = false, error = outcome.Error });
            if (outcome.Routed)
                return Results.Accepted(null, new
                {
                    ok = true, routed = true, workerId = outcome.WorkerId,
                    commandId = outcome.CommandId, status = target.Code()
                });
            return Results.Ok(new
            {
                ok = true, status = outcome.Plan!.Status, slug = outcome.Plan.Slug,
                file = outcome.Plan.FilePath, warnings = outcome.Warnings
            });
        });

        // Implement-claim (collision-guards R1): first writer wins. A foreign live claim is
        // refused (422) naming the holder, claim time and release path; the holder's own
        // re-claim refreshes; a stale claim may be taken over. Spoke-projected plans route.
        app.MapPost("/plans/{id}/claim", async (string id, ClaimPlanRequest req, FleetService fleet,
            ISessionStore sessions, Microsoft.AspNetCore.Http.IHttpContextAccessor accessor) =>
        {
            var principal = accessor.HttpContext?.GetPrincipal();
            var harness = await CallerHarness.ResolveAsync(accessor.HttpContext, sessions,
                string.IsNullOrWhiteSpace(req.SessionId) ? req.Holder : req.SessionId);
            var holder = !string.IsNullOrWhiteSpace(req.Holder)
                ? req.Holder
                : !string.IsNullOrWhiteSpace(req.SessionId)
                    ? req.SessionId
                    : principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name)
                        ? name
                        : "andy";
            var outcome = await fleet.ClaimPlanAsync(id, holder,
                string.IsNullOrWhiteSpace(req.Worktree) ? null : req.Worktree,
                string.IsNullOrWhiteSpace(req.Branch) ? null : req.Branch,
                string.IsNullOrWhiteSpace(req.Note) ? null : req.Note,
                req.By ?? holder, harness);
            return OutcomeResult(outcome, routedNote:
                "the owning spoke records the claim on its own row; the projection refreshes with it");
        });

        // Claim release (collision-guards R1): the holder always may; anyone may release a
        // claim older than the TTL with a note. Spoke-projected plans route.
        app.MapPost("/plans/{id}/release", async (string id, ReleasePlanRequest req, FleetService fleet,
            ISessionStore sessions, Microsoft.AspNetCore.Http.IHttpContextAccessor accessor) =>
        {
            var principal = accessor.HttpContext?.GetPrincipal();
            var harness = await CallerHarness.ResolveAsync(accessor.HttpContext, sessions,
                string.IsNullOrWhiteSpace(req.SessionId) ? null : req.SessionId);
            var by = string.IsNullOrWhiteSpace(req.By)
                ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name)
                    ? name : "andy"
                : req.By;
            var outcome = await fleet.ReleasePlanAsync(id,
                string.IsNullOrWhiteSpace(req.SessionId) ? null : req.SessionId,
                string.IsNullOrWhiteSpace(req.Note) ? null : req.Note,
                by!, harness);
            return OutcomeResult(outcome, routedNote:
                "the owning spoke releases the claim on its own row; the projection refreshes with it");
        });

        // Declared write scope (collision-guards R2): replaces the whole list (an empty list
        // clears it). Validated in Core; only the live claimant may change a claimed plan's
        // scope. Spoke-projected plans route.
        app.MapPut("/plans/{id}/write-scope", async (string id, WriteScopeRequest req, FleetService fleet,
            ISessionStore sessions, Microsoft.AspNetCore.Http.IHttpContextAccessor accessor) =>
        {
            var principal = accessor.HttpContext?.GetPrincipal();
            var harness = await CallerHarness.ResolveAsync(accessor.HttpContext, sessions,
                string.IsNullOrWhiteSpace(req.SessionId) ? null : req.SessionId);
            var by = string.IsNullOrWhiteSpace(req.By)
                ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name)
                    ? name : "andy"
                : req.By;
            var outcome = await fleet.SetWriteScopeAsync(id, req.WriteScope,
                string.IsNullOrWhiteSpace(req.SessionId) ? null : req.SessionId, by!, harness);
            return OutcomeResult(outcome, routedNote:
                "the owning spoke applies the write scope to its own row; the projection refreshes with it");
        });

        // Explicit author metadata patch (plan-report-metadata R2-R4): title, summary,
        // userImpact, origin, waitingOn and structured relationships (blockedReason is set
        // through PATCH /plans/{id}/status's blocked path, not this endpoint). Null / omitted
        // fields are untouched; an empty string (or empty list) clears the field.
        // Validation refusals are 422; spoke-projected plans route to the owning spoke.
        app.MapPatch("/plans/{id}/metadata", async (string id, MetadataRequest req, FleetService fleet,
            ISessionStore sessions, Microsoft.AspNetCore.Http.IHttpContextAccessor accessor) =>
        {
            var principal = accessor.HttpContext?.GetPrincipal();
            var harness = await CallerHarness.ResolveAsync(accessor.HttpContext, sessions,
                string.IsNullOrWhiteSpace(req.SessionId) ? null : req.SessionId);
            var by = string.IsNullOrWhiteSpace(req.By)
                ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name)
                    ? name : "andy"
                : req.By;
            var patch = new PlanMetadataPatch();
            if (req.Title is not null) { patch.HasTitle = true; patch.Title = req.Title; }
            if (req.Summary is not null) { patch.HasSummary = true; patch.Summary = req.Summary; }
            if (req.UserImpact is not null) { patch.HasUserImpact = true; patch.UserImpact = req.UserImpact; }
            if (req.Origin is not null) { patch.HasOrigin = true; patch.Origin = req.Origin; }
            if (req.WaitingOn is not null) { patch.HasWaitingOn = true; patch.WaitingOn = req.WaitingOn; }
            if (req.DependsOn is not null) { patch.HasDependsOn = true; patch.DependsOn = req.DependsOn; }
            if (req.Supersedes is not null) { patch.HasSupersedes = true; patch.Supersedes = req.Supersedes; }
            if (req.SupersededBy is not null) { patch.HasSupersededBy = true; patch.SupersededBy = req.SupersededBy; }
            if (!patch.HasAny)
                return Results.Json(new { ok = false, error = "no metadata fields supplied" }, statusCode: 422);
            var outcome = await fleet.SetPlanMetadataAsync(id, patch, by!, req.SessionId,
                harness, req.Note);
            if (!outcome.Ok)
                return outcome.StatusCode == 404
                    ? Results.NotFound(new { ok = false, error = "not_found", detail = outcome.Error })
                    : Results.UnprocessableEntity(new { ok = false, error = outcome.Error });
            if (outcome.Routed)
                return Results.Accepted(null, new
                {
                    ok = true, routed = true, workerId = outcome.WorkerId, commandId = outcome.CommandId,
                    note = "the owning spoke applies the metadata patch to its own row; the projection refreshes with it"
                });
            return Results.Ok(new
            {
                ok = true, plan = PlanListItemJson(PlanViewOf(outcome.Plan!)),
                warnings = outcome.Warnings
            });
        });

        // Outcome facts (plan-report-metadata R5): optionally transitions through the same
        // state machine while recording supplied verified/done facts; never inferred.
        app.MapPost("/plans/{id}/outcome", async (string id, OutcomeRequest req, FleetService fleet,
            ISessionStore sessions, Microsoft.AspNetCore.Http.IHttpContextAccessor accessor) =>
        {
            var principal = accessor.HttpContext?.GetPrincipal();
            var harness = await CallerHarness.ResolveAsync(accessor.HttpContext, sessions,
                string.IsNullOrWhiteSpace(req.SessionId) ? null : req.SessionId);
            var by = string.IsNullOrWhiteSpace(req.By)
                ? principal is { FromLoopback: false, Username: var name } && !string.IsNullOrEmpty(name)
                    ? name : "andy"
                : req.By;
            var facts = new PlanOutcomeFacts
            {
                VerifiedBy = string.IsNullOrWhiteSpace(req.VerifiedBy) ? null : req.VerifiedBy.Trim(),
                VerifiedAt = req.VerifiedAt,
                LandedSha = string.IsNullOrWhiteSpace(req.LandedSha) ? null : req.LandedSha.Trim(),
                DeployedSha = string.IsNullOrWhiteSpace(req.DeployedSha) ? null : req.DeployedSha.Trim(),
                DeployRunId = string.IsNullOrWhiteSpace(req.DeployRunId) ? null : req.DeployRunId.Trim(),
                DoneAt = req.DoneAt
            };
            if (!string.IsNullOrWhiteSpace(req.Status) && !PlanStatusCodes.AllCodes.Contains(req.Status.Trim()))
                return Results.BadRequest(new { ok = false, error = $"unknown status '{req.Status}'" });
            var outcome = await fleet.RecordPlanOutcomeAsync(id,
                string.IsNullOrWhiteSpace(req.Status) ? null : req.Status.Trim(), facts, by!,
                string.IsNullOrWhiteSpace(req.SessionId) ? null : req.SessionId, harness, req.Note);
            if (!outcome.Ok)
                return outcome.StatusCode == 404
                    ? Results.NotFound(new { ok = false, error = "not_found", detail = outcome.Error })
                    : Results.UnprocessableEntity(new { ok = false, error = outcome.Error });
            if (outcome.Routed)
                return Results.Accepted(null, new
                {
                    ok = true, routed = true, workerId = outcome.WorkerId, commandId = outcome.CommandId
                });
            return Results.Ok(new
            {
                ok = true, status = outcome.Plan!.Status, landedSha = outcome.Plan.LandedSha,
                deployedSha = outcome.Plan.DeployedSha, deployRunId = outcome.Plan.DeployRunId,
                verifiedBy = outcome.Plan.VerifiedBy,
                verifiedAt = outcome.Plan.Verified, doneAt = outcome.Plan.Done, warnings = outcome.Warnings
            });
        });

        app.MapPatch("/plans/{id}/status", async (string id, PatchStatusRequest req, IPlanStore store,
            PlanService svc, FleetService fleet, ISessionStore sessions,
            Microsoft.AspNetCore.Http.IHttpContextAccessor accessor) =>
        {
            var harness = await CallerHarness.ResolveAsync(accessor.HttpContext, sessions,
                string.IsNullOrWhiteSpace(req.SessionId) ? null : req.SessionId);
            var plan = await store.GetAsync(id);
            if (plan is null)
            {
                var projection = await fleet.GetProjectionAsync(id);
                if (projection is null) return Results.NotFound();
                var claim = await fleet.FindClaimAsync(projection.WorkerId, projection.RepositoryId);
                if (claim is null)
                    return Results.UnprocessableEntity(new { ok = false,
                        error = $"repository for plan '{projection.Slug}' is not claimed by a spoke" });
                var by = req.By ?? "andy";
                if (req.Blocked is not null)
                {
                    if (req.Blocked.Value && string.IsNullOrWhiteSpace(req.BlockedReason ?? req.Note))
                        return Results.UnprocessableEntity(new { ok = false, error = "'block' requires a reason." });
                    var blockOutcome = await fleet.SetPlanBlockedAsync(id, req.Blocked.Value,
                        req.BlockedReason ?? req.Note, req.WaitingOn, by,
                        string.IsNullOrWhiteSpace(req.SessionId) ? null : req.SessionId, harness, req.Note);
                    if (!blockOutcome.Ok)
                        return Results.UnprocessableEntity(new { ok = false, error = blockOutcome.Error });
                    return Results.Accepted(null, new
                    {
                        ok = true, routed = true, workerId = blockOutcome.WorkerId, commandId = blockOutcome.CommandId
                    });
                }
                PlanStatus target;
                try { target = PlanStatusCodes.FromCode(req.Status ?? ""); }
                catch (ArgumentException) { return Results.BadRequest(new { error = $"unknown status '{req.Status}'" }); }
                var from = PlanStatusCodes.FromCode(projection.Status);
                var validation = PlanStateMachine.Validate(from, target);
                if (!validation.IsAllowed)
                    return Results.UnprocessableEntity(new { ok = false, error = validation.Error });
                var facts = OutcomeFactsOf(req);
                if (facts.HasAny)
                {
                    var outcomeResult = await fleet.RecordPlanOutcomeAsync(id, target.Code(), facts, by,
                        string.IsNullOrWhiteSpace(req.SessionId) ? null : req.SessionId, harness, req.Note);
                    if (!outcomeResult.Ok)
                        return Results.UnprocessableEntity(new { ok = false, error = outcomeResult.Error });
                    return Results.Accepted(null, new
                    {
                        ok = true, routed = true, workerId = outcomeResult.WorkerId, commandId = outcomeResult.CommandId,
                        status = target.Code(), warnings = validation.Warnings
                    });
                }
                var command = PlanStateMachine.CommandFor(from, target);
                if (command is null)
                    return Results.UnprocessableEntity(new { ok = false,
                        error = $"no /plan command moves {from.Code()} to {target.Code()}" });
                // Surfaced routing (hq-close-stall): a spoke-side refusal returns 422 here
                // instead of a 202 the caller polls against forever.
                var routed = await fleet.RoutePlanCommandSurfacedAsync(claim, projection, command,
                    req.Note, by, by, harness, req.SessionId);
                if (!routed.Ok)
                    return Results.UnprocessableEntity(new { ok = false, error = routed.Error });
                return Results.Accepted(null, new
                {
                    ok = true, routed = true, workerId = projection.WorkerId, commandId = routed.CommandId,
                    status = target.Code(), warnings = validation.Warnings
                });
            }

            // Blocking is the orthogonal flag, not a lifecycle move: {blocked: true|false}.
            if (req.Blocked is not null)
            {
                var blockOutcome = await svc.SetBlockedAsync(plan, req.Blocked.Value,
                    req.BlockedReason ?? req.Note, req.WaitingOn, req.By ?? "andy",
                    req.SessionId, harness, req.Note);
                return blockOutcome.Ok
                    ? Results.Ok(new
                    {
                        ok = true, status = blockOutcome.Plan!.Status,
                        blocked = blockOutcome.Plan.IsBlockedBool,
                        blockedReason = blockOutcome.Plan.BlockedReason,
                        waitingOn = blockOutcome.Plan.WaitingOn
                    })
                    : Results.UnprocessableEntity(new { ok = false, error = blockOutcome.Error });
            }

            PlanStatus to;
            try { to = PlanStatusCodes.FromCode(req.Status ?? ""); }
            catch (ArgumentException) { return Results.BadRequest(new { error = $"unknown status '{req.Status}'" }); }
            var factsForTransition = OutcomeFactsOf(req);
            var outcome = await svc.ApplyManualTransitionAsync(plan, to, req.By ?? "andy", req.SessionId,
                command: null, note: req.Note, harness: harness,
                outcome: factsForTransition.HasAny ? factsForTransition : null);
            return outcome.Ok
                ? Results.Ok(new
                {
                    ok = true, status = outcome.Plan!.Status,
                    landedSha = outcome.Plan.LandedSha, deployedSha = outcome.Plan.DeployedSha,
                    deployRunId = outcome.Plan.DeployRunId, verifiedBy = outcome.Plan.VerifiedBy,
                    verifiedAt = outcome.Plan.Verified, doneAt = outcome.Plan.Done,
                    warnings = outcome.Warnings
                })
                : Results.UnprocessableEntity(new { ok = false, error = outcome.Error });
        });

        // The web UI records human actions as /plan commands with attribution (same path as the
        // hook feed), so history shows one vocabulary regardless of where the action came from.
        // Distributed routing (part 4): when the plan's repository is claimed by a spoke, the
        // command queues downward instead — the spoke's engine owns the files, the hub is the
        // lens. Same vocabulary, same attribution, applied where the files live.
        app.MapPost("/plans/{id}/commands", async (string id, PlanCommandRequest req, IPlanStore store,
            IRepositoryStore repos, PlanService svc, IWorkerStore workers, CommandQueueService queue,
            Microsoft.AspNetCore.Http.IHttpContextAccessor accessor) =>
        {
            // Server-resolved harness (report-evidence): cookie -> human, bearer -> identity
            // harness/username, loopback -> local (or the session provider when a session is
            // named). Carried in routed payloads so the spoke applies the hub-resolved value.
            var harness = CallerHarness.FromPrincipal(accessor.HttpContext?.GetPrincipal());
            var plan = await store.GetAsync(id);
            // Lens routing (part 4): a spoke-projected plan is not in the hub store — resolve
            // it through the projection and route the command to the owning spoke, with the
            // SPOKE's plan id in the prompt so the spoke resolves it locally.
            if (plan is null)
            {
                var projection = (await workers.ListPlansAsync()).FirstOrDefault(p => p.Id == id);
                if (projection is null) return Results.NotFound();
                var spokeRepoName = (await workers.ListReposAsync(projection.WorkerId))
                    .FirstOrDefault(c => projection.RepositoryId.EndsWith(c.RepoName, StringComparison.Ordinal)
                                         || projection.RepositoryId.EndsWith("-" + c.RepoName, StringComparison.Ordinal))
                    ?.RepoName ?? "";
                var spokePrompt = $"/plan {req.Command} {projection.Slug}{(string.IsNullOrWhiteSpace(req.Note) ? "" : " " + req.Note)}";
                var commandId = await queue.EnqueueAsync(AgentHqContract.CommandKindPlan, spokeRepoName,
                    req.By ?? "andy", JsonSerializer.SerializeToElement(new
                    {
                        prompt = spokePrompt, repoName = spokeRepoName, slug = projection.Slug, actor = req.By ?? "andy",
                        actorType = req.By == "openclaw" ? "openclaw" : "andy",
                        note = string.IsNullOrWhiteSpace(req.Note) ? null : req.Note,
                        harness
                    }, Dtos.Json));
                return Results.Accepted(null, new { ok = true, routed = true,
                    workerId = projection.WorkerId, commandId });
            }
            if (string.IsNullOrWhiteSpace(req.Command))
                return Results.BadRequest(new { error = "command is required" });
            var repo = await repos.GetAsync(plan.RepositoryId);
            if (repo is null) return Results.BadRequest(new { error = $"repository {plan.RepositoryId} not found" });

            var prompt = $"/plan {req.Command} {plan.Slug}{(string.IsNullOrWhiteSpace(req.Note) ? "" : " " + req.Note)}";
            var parsed = PlanCommand.TryParse(prompt);
            if (parsed is null) return Results.BadRequest(new { error = $"unparseable command '{req.Command}'" });
            var actorType = req.By == "openclaw" ? "openclaw" : "andy";
            var repoName = Path.GetFileName(repo.RootPath.TrimEnd('/'));
            var ownerId = await workers.RouteByRepoAsync(repoName);
            if (ownerId is not null)
            {
                var commandId = await queue.EnqueueAsync(AgentHqContract.CommandKindPlan, repoName, req.By ?? "andy",
                    JsonSerializer.SerializeToElement(
                        new
                        {
                            prompt, repoName, slug = plan.Slug, actor = req.By ?? "andy", actorType,
                            note = string.IsNullOrWhiteSpace(req.Note) ? null : req.Note,
                            harness
                        },
                        Dtos.Json));
                return Results.Accepted(null, new { ok = true, routed = true, workerId = ownerId, commandId });
            }
            var actor = req.By == "openclaw"
                ? new Infrastructure.Services.TransitionActor("openclaw", "ui", harness)
                : Infrastructure.Services.TransitionActor.Human("ui", harness);
            var outcome = await svc.ApplyCommandAsync(plan, parsed, actor, note: req.Note);
            return outcome.Ok
                ? Results.Ok(new { ok = true, status = outcome.Plan!.Status, blocked = outcome.Plan.IsBlockedBool, warnings = outcome.Warnings })
                : Results.UnprocessableEntity(new { ok = false, error = outcome.Error, warnings = outcome.Warnings });
        });

        // The agent channel (part 6, stage 4): plan-anchored messages, async, attributed.
        // Written here, routed to the owning spoke, delivered into the agent's next prompt
        // by the harness injection; the thread is readable in the drawer and the delivery
        // is evidence. API-first by design — this is Linda's verb.
        app.MapPost("/plans/{id}/messages", async (string id, MessageRequest req, IPlanStore store,
            IMessageStore messages, IWorkerStore workers, HttpContext ctx) =>
        {
            if (string.IsNullOrWhiteSpace(req.Body))
                return Results.BadRequest(new { ok = false, error = "body is required" });
            var principal = ctx.GetPrincipal();
            var author = principal?.Username ?? req.By ?? "anonymous";
            var plan = await store.GetAsync(id);
            string repoKey;
            if (plan is not null)
            {
                var repo = await (ctx.RequestServices.GetRequiredService<IRepositoryStore>()).GetAsync(plan.RepositoryId);
                repoKey = repo is null ? "" : Path.GetFileName(repo.RootPath.TrimEnd('/'));
            }
            else
            {
                // Spoke-projected plan: the projection names the repository.
                var projection = (await workers.ListPlansAsync()).FirstOrDefault(p => p.Id == id);
                if (projection is null) return Results.NotFound();
                var claims = await workers.ListReposAsync(projection.WorkerId);
                repoKey = claims.FirstOrDefault(c =>
                    projection.RepositoryId.EndsWith(c.RepoName, StringComparison.Ordinal)
                    || projection.RepositoryId.EndsWith("-" + c.RepoName, StringComparison.Ordinal))
                    ?.RepoName ?? "";
                // The projection's id IS the spoke's plan id — routing by repository only.
                id = projection.Id;
            }
            var message = await messages.InsertAsync(new AgentHQ.Models.PlanMessageRow
            {
                Id = Guid.NewGuid().ToString(),
                PlanId = id, RepositoryId = repoKey,
                AuthorType = principal?.Role ?? "human", Author = author,
                Body = req.Body.Trim(),
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            var ownerId = await workers.RouteByRepoAsync(repoKey);
            return ownerId is not null
                ? Results.Accepted(null, new { ok = true, routed = true, workerId = ownerId,
                    messageId = message.Id, planId = id })
                : Results.Ok(new { ok = true, routed = false, messageId = message.Id, planId = id });
        });

        app.MapGet("/plans/{id}/messages", async (string id, IMessageStore messages) =>
            Results.Json((await messages.ThreadForPlanAsync(id)).Select(m => new
            {
                m.Id, m.PlanId, authorType = m.AuthorType, author = m.Author, body = m.Body,
                createdAt = DateTimeOffset.FromUnixTimeMilliseconds(m.CreatedAt),
                delivered = m.DeliveredAt is not null,
                deliveredVia = m.DeliveredVia,
                repliedAt = m.RepliedAt is null ? null : (DateTimeOffset?)DateTimeOffset.FromUnixTimeMilliseconds(m.RepliedAt.Value)
            })));

        app.MapPost("/plans/{id}/dependencies", async (string id, DependencyRequest req, IPlanStore store) =>
        {
            var plan = await store.GetAsync(id);
            if (plan is null) return Results.NotFound();
            if (await store.GetAsync(req.RequiresPlanId ?? "") is null)
                return Results.BadRequest(new { error = "unknown requiresPlanId" });
            var added = await store.AddDependencyAsync(id, req.RequiresPlanId!);
            return added
                ? Results.Ok(new { ok = true })
                : Results.UnprocessableEntity(new { ok = false, error = "dependency rejected: self-reference or cycle" });
        });

        app.MapGet("/repositories/{id}/lessons", async (string id, FleetService fleet) =>
            Results.Json((await fleet.ListLessonsAsync(id)).Select(l => new
            {
                repositoryId = l.RepositoryId, l.EntryId, l.Title, l.Category, l.SourcePlanId,
                l.ContentHash, firstSeenAt = DateTimeOffset.FromUnixTimeMilliseconds(l.FirstSeenAt)
            })));
        return app;
    }

    public record RegisterRepoRequest(string? RootPath, bool? IsDefault);
    public record SubmitPlanRequest(string? Repo, string? Name, string? Markdown, string? Slug,
        string? FilePath, string? Description = null, IReadOnlyList<string>? WriteScope = null);
    public record RepointRequest(string? Path, string? By);
    public record UpdateContentRequest(string? Markdown);
    public record PatchPlanRequest(long? Priority, string? SessionId);
    public record PatchStatusRequest(string? Status, string? SessionId, string? By, string? Note, bool? Blocked,
        string? BlockedReason = null, string? WaitingOn = null,
        string? VerifiedBy = null, DateTimeOffset? VerifiedAt = null, string? LandedSha = null,
        string? DeployedSha = null, string? DeployRunId = null, DateTimeOffset? DoneAt = null);
    public record MetadataRequest(string? Title = null, string? Summary = null, string? UserImpact = null,
        string? Origin = null, string? WaitingOn = null, IReadOnlyList<string>? DependsOn = null,
        IReadOnlyList<string>? Supersedes = null, IReadOnlyList<string>? SupersededBy = null,
        string? SessionId = null, string? By = null, string? Note = null);
    public record OutcomeRequest(string? Status = null, string? VerifiedBy = null,
        DateTimeOffset? VerifiedAt = null, string? LandedSha = null, string? DeployedSha = null,
        string? DeployRunId = null, DateTimeOffset? DoneAt = null, string? SessionId = null,
        string? By = null, string? Note = null);
    public record CloseArchivedRequest(string? ArchivedPath, string? SessionId, string? By, string? Note,
        string? VerifiedBy = null, DateTimeOffset? VerifiedAt = null,
        string? LandedSha = null, string? DeployedSha = null, string? DeployRunId = null,
        DateTimeOffset? DoneAt = null);
    public record RestorePlanRequest(string? Status, string? SessionId, string? By, string? Note);
    public record RetireDuplicateRequest(string? CanonicalPlanId, string? SessionId, string? By, string? Note);
    public record PlanCommandRequest(string? Command, string? Note, string? By);
    public record MessageRequest(string Body, string? By);
    public record ClaimPlanRequest(string? Holder, string? SessionId, string? Worktree, string? Branch,
        string? Note, string? By);
    public record ReleasePlanRequest(string? SessionId, string? Note, string? By);
    public record WriteScopeRequest(IReadOnlyList<string>? WriteScope, string? SessionId, string? By);

    public record DependencyRequest(string? RequiresPlanId);

    /// <summary>Shared mapping for GET /plans rows (and the MCP list_plans shape): the fields
    /// the table and the filters read, plus the claim (collision-guards R1), the declared
    /// write scope and the advisory clash list (R2). Nulls are omitted by the host's JSON
    /// policy, so an unclaimed/undeclared plan serializes exactly as before.</summary>
    public static object PlanListItemJson(PlanView p) => new
    {
        p.Id, p.Slug, p.Name, title = PlanTitle(p), p.Description, p.Status, priority = p.Priority,
        summary = p.Summary ?? "", userImpact = p.UserImpact ?? "", origin = p.Origin ?? "",
        blocked = p.IsBlocked, blockedReason = p.BlockedReason, waitingOn = p.WaitingOn,
        landedSha = p.LandedSha, deployedSha = p.DeployedSha, deployRunId = p.DeployRunId,
        verifiedBy = p.VerifiedBy, verifiedAt = p.VerifiedAt, doneAt = p.DoneAt,
        factsBackfilled = p.FactsBackfilled,
        evidenceGaps = GapsJson(p.EvidenceGaps), hasEvidenceGap = p.HasEvidenceGap,
        dependsOn = LinksOf(p.DependsOn), unblocks = LinksOf(p.Unblocks),
        supersedes = LinksOf(p.Supersedes), supersededBy = LinksOf(p.SupersededBy),
        session = p.SessionExternalId, implementedBy = p.ImplementedBySessionId,
        claimedBy = p.ClaimedBy, claimedAt = p.ClaimedAt,
        claimWorktree = p.ClaimWorktree, claimBranch = p.ClaimBranch,
        writeScope = p.WriteScope, clashes = p.Clashes,
        progress = new { checkedCount = p.Checked, total = p.Total },
        p.Version, updated = p.Updated, repositoryId = p.RepositoryId, worker = p.Worker,
        derived = ProjectionWire.Derived(p.Derived)
    };

    private static string PlanTitle(PlanRow p) => string.IsNullOrWhiteSpace(p.Title) ? p.Name : p.Title!;
    private static string PlanTitle(PlanView p) => string.IsNullOrWhiteSpace(p.Title) ? p.Name : p.Title;

    private static object LinksOf(IReadOnlyList<PlanDependencyView>? links) =>
        (links ?? Array.Empty<PlanDependencyView>())
            .Select(d => new { id = d.Id, slug = d.Slug, status = d.Status }).ToList();

    private static PlanView PlanViewOf(PlanRow p) => new(
        p.Id, p.Slug, p.Name, p.RepositoryId, p.FilePath, p.Status, p.Priority, p.IsBlockedBool,
        p.BlockedReason, p.SessionExternalId, p.ImplementedBySessionId, p.Checked, p.Total,
        p.Version, p.Created, p.Updated, p.Finished, Worker: null, Description: p.Description ?? "",
        ClaimedBy: p.ClaimedBy, ClaimedAt: p.Claimed, ClaimWorktree: p.ClaimWorktree,
        ClaimBranch: p.ClaimBranch, WriteScope: WriteScope.Parse(p.WriteScope),
        Title: string.IsNullOrWhiteSpace(p.Title) ? p.Name : p.Title!, Summary: p.Summary ?? "",
        UserImpact: p.UserImpact ?? "", Origin: p.Origin ?? "", WaitingOn: p.WaitingOn,
        LandedSha: p.LandedSha, DeployedSha: p.DeployedSha, DeployRunId: p.DeployRunId,
        VerifiedBy: p.VerifiedBy, VerifiedAt: p.Verified, DoneAt: p.Done,
        FactsBackfilled: p.FactsBackfilledBool);

    private static IReadOnlyList<object> GapsJson(IReadOnlyList<PlanEvidenceGapView>? gaps) =>
        (gaps ?? Array.Empty<PlanEvidenceGapView>()).Select(g => (object)new
        {
            kind = g.Kind, reason = g.Reason, detail = g.Detail, recordedAt = g.RecordedAt,
            recordedBy = g.RecordedBy, actorHarness = g.ActorHarness
        }).ToList();

    private static IReadOnlyList<object> ProjectedGaps(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<object>();
        try
        {
            var views = JsonSerializer.Deserialize<List<PlanEvidenceGapView>>(json, Dtos.Json);
            return GapsJson(views);
        }
        catch (JsonException ex)
        {
            Serilog.Log.Warning(ex,
                "overview: projected evidence_gaps JSON is unreadable; showing no gaps for that plan");
            return Array.Empty<object>();
        }
    }

    private static PlanOutcomeFacts OutcomeFactsOf(PatchStatusRequest req) => new()
    {
        VerifiedBy = string.IsNullOrWhiteSpace(req.VerifiedBy) ? null : req.VerifiedBy.Trim(),
        VerifiedAt = req.VerifiedAt,
        LandedSha = string.IsNullOrWhiteSpace(req.LandedSha) ? null : req.LandedSha.Trim(),
        DeployedSha = string.IsNullOrWhiteSpace(req.DeployedSha) ? null : req.DeployedSha.Trim(),
        DeployRunId = string.IsNullOrWhiteSpace(req.DeployRunId) ? null : req.DeployRunId.Trim(),
        DoneAt = req.DoneAt
    };

    /// <summary>One status mapping for the claim/release/write-scope routes: hub-local plans
    /// answer 200 or the rule refusal; routed ones answer 202 naming the owning spoke.</summary>
    private static IResult OutcomeResult(Infrastructure.Services.FleetService.PlanMutationOutcome outcome,
        string routedNote) =>
        outcome.StatusCode switch
        {
            200 => Results.Ok(new
            {
                ok = true,
                plan = outcome.Plan is null
                    ? null
                    : PlanListItemJson(PlanViewOf(outcome.Plan)),
                warnings = outcome.Warnings
            }),
            202 => Results.Accepted(null, new
            {
                ok = true, routed = true, workerId = outcome.WorkerId, commandId = outcome.CommandId,
                note = routedNote
            }),
            404 => Results.NotFound(new { ok = false, error = "not_found", detail = outcome.Error }),
            _ => Results.UnprocessableEntity(new { ok = false, error = outcome.Error })
        };
}
