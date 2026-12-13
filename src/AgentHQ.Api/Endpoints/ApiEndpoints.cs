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
using AgentHQ.Infrastructure.Stores;

namespace AgentHQ.Api.Endpoints;

/// <summary>All REST endpoints except SSE (/events lives in SseEndpoints).</summary>
public static class ApiEndpoints
{
    public static async Task<IResult> Overview(
        IRepositoryStore repos, IPlanStore plans, ISessionStore sessions, IEventStore events,
        IWorkerStore workers)
    {
        var repositories = await repos.ListAsync();
        var byStatus = new Dictionary<string, object>();
        foreach (var status in PlanStatusCodes.AllCodes)
        {
            var rows = await plans.ListAsync(status: status);
            if (rows.Count == 0) continue;
            byStatus[status] = rows.Select(p => new
            {
                p.Id, p.Slug, p.Name, priority = p.Priority,
                blocked = p.IsBlockedBool, blockedReason = p.BlockedReason,
                progress = new { checkedCount = p.Checked, total = p.Total },
                session = p.SessionExternalId
            }).ToList();
        }
        var blocked = (await plans.ListAsync()).Where(p => p.IsBlockedBool)
            .Select(p => new { p.Id, p.Slug, reason = p.BlockedReason, status = p.Status }).ToList();
        var verificationQueue = (await plans.ListAsync(status: "implemented"))
            .Select(p => new { p.Id, p.Slug, implementedBy = p.ImplementedBySessionId }).ToList();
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
                plans = wPlans.Select(p => new
                {
                    p.Id, p.Slug, p.Name, status = p.Status, priority = p.Priority,
                    blocked = p.IsBlocked != 0, blockedReason = p.BlockedReason,
                    progress = new { checkedCount = p.Checked, total = p.Total },
                    repository = claims.FirstOrDefault(c =>
                        p.RepositoryId.EndsWith(c, StringComparison.Ordinal)
                        || p.RepositoryId.EndsWith("-" + c, StringComparison.Ordinal)) ?? p.RepositoryId,
                    markdown = p.Markdown, routed = true, updated = p.UpdatedAt, version = p.Version,
                    session = p.SessionExternalId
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
            verificationQueue,
            recentSessions,
            lastEventSeq = await events.LastSeqAsync()
        });
    }

    public static WebApplication MapRepositories(this WebApplication app)
    {
        app.MapGet("/repositories", async (IRepositoryStore store) =>
            Results.Json((await store.ListAsync()).Select(r => new
            {
                r.Id, r.RootPath, r.Provider, r.ExternalId, r.PlansDir, @default = r.IsDefaultBool, firstSeen = r.FirstSeen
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
        app.MapPost("/plans", async (SubmitPlanRequest req, IRepositoryStore repos, PlanService plans,
            IWorkerStore workers, CommandQueueService queue) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name))
                return Results.BadRequest(new { error = "name is required" });
            var repo = await repos.GetAsync(req.Repo);
            if (repo is null) return Results.BadRequest(new { error = $"unknown repository '{req.Repo}'" });
            // Submit routing (part 4): for a spoke-owned repository the hub cannot write the
            // file — the spoke's engine owns the tree. A markdown submit queues downward and
            // the spoke creates the file + registration; an adopt has nothing to adopt here.
            var ownerId = await workers.RouteByRepoAsync(Path.GetFileName(repo.RootPath.TrimEnd('/')));
            if (ownerId is not null)
            {
                if (!string.IsNullOrWhiteSpace(req.FilePath))
                    return Results.UnprocessableEntity(new
                    {
                        error = "adopt is spoke-side for spoke-owned repositories: draft the file on the spoke, " +
                                "then adopt it there (or submit markdown here to have the spoke create it)"
                    });
                if (string.IsNullOrWhiteSpace(req.Markdown))
                    return Results.BadRequest(new { error = "markdown is required" });
                var repoName = Path.GetFileName(repo.RootPath.TrimEnd('/'));
                var commandId = await queue.EnqueueAsync(AgentHqContract.CommandKindPlan, repoName,
                    "submittal", JsonSerializer.SerializeToElement(new
                    {
                        submit = true, repoName, req.Name, slug = req.Slug, markdown = req.Markdown,
                        actor = "submittal", actorType = "submittal"
                    }, Dtos.Json));
                return Results.Accepted(null, new { routed = true, workerId = ownerId, commandId });
            }
            try
            {
                // Two entry shapes, deliberately one endpoint: filePath adopts an existing
                // drafted file (single- or multi-file plan) without writing anything; markdown
                // submits and the hub writes docs/plans/<slug>.md.
                if (!string.IsNullOrWhiteSpace(req.FilePath))
                {
                    var warnings = new List<string>();
                    if (!string.IsNullOrWhiteSpace(req.Markdown))
                        warnings.Add("markdown ignored: an existing file was adopted (filePath)");
                    var (plan, adoptWarnings, existing) =
                        await plans.RegisterExistingAsync(repo, req.FilePath.Trim(), req.Name, req.Slug);
                    warnings.AddRange(adoptWarnings);
                    return Results.Json(
                        new { plan.Id, plan.Slug, plan.Status, adopted = true, existing, warnings, file = plan.FilePath },
                        statusCode: existing ? 200 : 201);
                }
                if (string.IsNullOrWhiteSpace(req.Markdown))
                    return Results.BadRequest(new { error = "markdown is required when filePath is not supplied" });
                var (created, createWarnings) = await plans.SubmitAsync(repo, req.Name, req.Markdown, req.Slug);
                return Results.Created($"/plans/{created.Id}",
                    new { created.Id, created.Slug, created.Status, warnings = createWarnings, file = created.FilePath });
            }
            catch (PlanService.SlugTakenException ex)
            {
                // D10: a chosen slug is refused, never suffixed — the author asked for that name.
                return Results.UnprocessableEntity(new
                {
                    ok = false,
                    error = $"slug '{ex.Slug}' is already used by plan '{(await plans.FindBySlugAsync(repo.Id, ex.Slug))?.Id}'"
                });
            }
            catch (ArgumentException ex)
            {
                return Results.UnprocessableEntity(new { ok = false, error = ex.Message });
            }
        });

        app.MapGet("/plans", async (string? repo, string? status, bool? ready, bool? blocked, bool? now, IPlanStore store) =>
        {
            var repoId = repo; // callers pass the repository id
            var rows = await store.ListAsync(repoId, status, ready, blocked, now);
            return Results.Json(rows.Select(p => new
            {
                p.Id, p.Slug, p.Name, p.Status, priority = p.Priority,
                blocked = p.IsBlockedBool, blockedReason = p.BlockedReason,
                session = p.SessionExternalId, implementedBy = p.ImplementedBySessionId,
                progress = new { checkedCount = p.Checked, total = p.Total },
                p.Version, updated = p.Updated
            }));
        });

        app.MapGet("/plans/{id}", async (string id, IPlanStore store, PlanService svc) =>
        {
            var plan = await store.GetAsync(id);
            if (plan is null) return Results.NotFound(new { ok = false, error = "not_found", detail = $"no plan {id}" });
            // D12: a registration whose file is gone is reported, not thrown. The registration
            // itself is still readable — it names the missing path and the remedy.
            var content = await svc.TryReadContentAsync(plan);
            var history = await store.HistoryAsync(id);
            var deps = await store.DependenciesAsync(id);
            return Results.Json(new
            {
                plan.Id, plan.Slug, plan.Name, plan.Status, priority = plan.Priority,
                plan.RepositoryId,
                blocked = plan.IsBlockedBool, blockedReason = plan.BlockedReason,
                session = plan.SessionExternalId, implementedBy = plan.ImplementedBySessionId,
                progress = new { checkedCount = plan.Checked, total = plan.Total },
                plan.Version, updated = plan.Updated, file = plan.FilePath,
                fileMissing = content.IsFound ? (bool?)null : true,
                fileError = content.IsFound ? null : content.Detail,
                dependencies = deps.Select(d => new { d.Id, d.Slug, d.Status }),
                history = history.Select(h => new
                {
                    h.FromStatus, h.ToStatus, h.ActorType, h.ActorSessionId, h.Command,
                    h.GitHead, h.Note, separationOfDutiesWarning = h.SodWarning,
                    viaShortcut = h.ViaShortcutBool, at = h.At
                })
            });
        });

        app.MapGet("/plans/{id}/content", async (string id, IPlanStore store, PlanService svc) =>
        {
            var plan = await store.GetAsync(id);
            if (plan is null) return Results.NotFound(new { ok = false, error = "not_found", detail = $"no plan {id}" });
            var content = await svc.TryReadContentAsync(plan);
            return content.IsFound
                ? Results.Text(content.Markdown, "text/markdown")
                : Results.NotFound(new { ok = false, error = "not_found", detail = content.Detail });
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


        app.MapPatch("/plans/{id}", async (string id, PatchPlanRequest req, IPlanStore store, PlanService svc, IEventStore events) =>
        {
            var plan = await store.GetAsync(id);
            if (plan is null) return Results.NotFound();
            await store.UpdateMetaAsync(id, req.Priority, req.SessionId);
            if (req.SessionId is not null && plan.SessionExternalId is null)
                await events.AppendAsync(EventTypes.PlanSessionLinked, new
                {
                    planId = id, slug = plan.Slug, sessionId = req.SessionId, via = "PATCH"
                });
            return Results.Ok(new { ok = true });
        });

        app.MapPatch("/plans/{id}/status", async (string id, PatchStatusRequest req, IPlanStore store, PlanService svc) =>
        {
            var plan = await store.GetAsync(id);
            if (plan is null) return Results.NotFound();

            // Blocking is the orthogonal flag, not a lifecycle move: {blocked: true|false}.
            if (req.Blocked is not null)
            {
                var blockOutcome = await svc.ApplyManualTransitionAsync(plan, null, req.By ?? "andy",
                    req.SessionId, command: null, note: req.Note, blocked: req.Blocked);
                return blockOutcome.Ok
                    ? Results.Ok(new { ok = true, status = blockOutcome.Plan!.Status, blocked = blockOutcome.Plan.IsBlockedBool })
                    : Results.UnprocessableEntity(new { ok = false, error = blockOutcome.Error });
            }

            PlanStatus to;
            try { to = PlanStatusCodes.FromCode(req.Status ?? ""); }
            catch (ArgumentException) { return Results.BadRequest(new { error = $"unknown status '{req.Status}'" }); }
            var outcome = await svc.ApplyManualTransitionAsync(plan, to, req.By ?? "andy", req.SessionId,
                command: null, note: req.Note);
            return outcome.Ok
                ? Results.Ok(new { ok = true, status = outcome.Plan!.Status, warnings = outcome.Warnings })
                : Results.UnprocessableEntity(new { ok = false, error = outcome.Error });
        });

        // The web UI records human actions as /plan commands with attribution (same path as the
        // hook feed), so history shows one vocabulary regardless of where the action came from.
        // Distributed routing (part 4): when the plan's repository is claimed by a spoke, the
        // command queues downward instead — the spoke's engine owns the files, the hub is the
        // lens. Same vocabulary, same attribution, applied where the files live.
        app.MapPost("/plans/{id}/commands", async (string id, PlanCommandRequest req, IPlanStore store,
            IRepositoryStore repos, PlanService svc, IWorkerStore workers, CommandQueueService queue) =>
        {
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
                        actorType = req.By == "openclaw" ? "openclaw" : "andy"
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
                        new { prompt, repoName, slug = plan.Slug, actor = req.By ?? "andy", actorType },
                        Dtos.Json));
                return Results.Accepted(null, new { ok = true, routed = true, workerId = ownerId, commandId });
            }
            var actor = req.By == "openclaw"
                ? new Infrastructure.Services.TransitionActor("openclaw", "ui")
                : Infrastructure.Services.TransitionActor.Human("ui");
            var outcome = await svc.ApplyCommandAsync(plan, parsed, actor);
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

        app.MapGet("/repositories/{id}/lessons", async (string id, IPlanStore store) =>
            Results.Json((await store.LessonsAsync(id)).Select(l => new
            {
                l.EntryId, l.Title, l.Category, l.SourcePlanId, l.ContentHash,
                firstSeenAt = DateTimeOffset.FromUnixTimeMilliseconds(l.FirstSeenAt)
            })));
        return app;
    }

    public record RegisterRepoRequest(string? RootPath, bool? IsDefault);
    public record SubmitPlanRequest(string? Repo, string? Name, string? Markdown, string? Slug, string? FilePath);
    public record RepointRequest(string? Path, string? By);
    public record UpdateContentRequest(string? Markdown);
    public record PatchPlanRequest(long? Priority, string? SessionId);
    public record PatchStatusRequest(string? Status, string? SessionId, string? By, string? Note, bool? Blocked);
    public record PlanCommandRequest(string? Command, string? Note, string? By);
    public record MessageRequest(string Body, string? By);

    public record DependencyRequest(string? RequiresPlanId);
}
