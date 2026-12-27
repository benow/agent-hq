using AgentHQ.Core.Plans;
using AgentHQ.Infrastructure.FeatureWriteups;
using AgentHQ.Infrastructure.Stores;

namespace AgentHQ.Infrastructure.Services;

/// <summary>
/// Record / publish / notify for Andy's feature digest, plus seen state and video retention.
/// Listing unseen never marks an item seen. Opening the summary list never marks seen.
/// </summary>
public sealed class FeatureWriteupService
{
    public const int MaxBodyChars = 800;
    public const int MaxHowToViewChars = 400;
    public const string AudienceAndy = "andy";
    private static readonly TimeZoneInfo Regina = ResolveRegina();

    private readonly IFeatureWriteupStore _store;
    private readonly FeatureVideoStore _videos;
    private readonly FeatureWriteupOptions _options;
    private readonly IPlanStore _plans;
    private readonly IWorkerStore _workers;
    private readonly Serilog.ILogger _logger;
    private readonly TimeProvider _time;

    public FeatureWriteupService(IFeatureWriteupStore store, FeatureVideoStore videos,
        FeatureWriteupOptions options, IPlanStore plans, IWorkerStore workers,
        Serilog.ILogger? logger = null, TimeProvider? time = null)
    {
        _store = store;
        _videos = videos;
        _options = options;
        _plans = plans;
        _workers = workers;
        _logger = logger ?? Serilog.Log.ForContext<FeatureWriteupService>();
        _time = time ?? TimeProvider.System;
    }

    public FeatureWriteupOptions Options => _options;
    public FeatureVideoStore Videos => _videos;

    public async Task EnsureReadyAsync(CancellationToken ct = default)
    {
        _videos.EnsureDirectory();
        if (Path.GetFullPath(_videos.Dir).StartsWith(Path.GetFullPath(_options.BlobDir), StringComparison.Ordinal))
            throw new InvalidOperationException("feature videos must not live under the exchange blob directory");
        await SweepIfDueAsync(ct);
    }

    public async Task<FeatureWriteupRow> RecordAsync(string title, string body, string? createdBy,
        string? planId = null, string? howToView = null)
    {
        title = (title ?? "").Trim();
        body = (body ?? "").Trim();
        if (title.Length == 0) throw new ArgumentException("title is required");
        if (body.Length == 0) throw new ArgumentException("body is required");
        if (body.Length > MaxBodyChars)
            throw new ArgumentException($"body must be at most {MaxBodyChars} characters");
        var linkedPlanId = string.IsNullOrWhiteSpace(planId) ? null : planId.Trim();
        if (linkedPlanId is not null && !await PlanExistsAsync(linkedPlanId))
            throw new ArgumentException($"planId '{linkedPlanId}' does not match a known plan");
        var how = string.IsNullOrWhiteSpace(howToView) ? null : howToView.Trim();
        if (how is not null && how.Length > MaxHowToViewChars)
            throw new ArgumentException($"howToView must be at most {MaxHowToViewChars} characters");
        var row = new FeatureWriteupRow
        {
            Id = Guid.NewGuid().ToString("D"),
            Title = title,
            Body = body,
            Audience = AudienceAndy,
            RecordedAt = NowMs(),
            CreatedBy = createdBy,
            PlanId = linkedPlanId,
            HowToView = how
        };
        await _store.InsertAsync(row);
        _logger.Information(
            "feature write-up recorded id={Id} title={Title} by={By} planId={PlanId} howToView={HasHowToView}",
            row.Id, row.Title, createdBy, row.PlanId, row.HowToView is not null);
        return row;
    }

    /// <summary>Admin link: set/update an existing write-up's plan id and/or how-to-view line.
    /// An empty/null planId leaves any existing link untouched (never clears it); a non-empty
    /// planId must match a known hub or spoke plan. A null howToView leaves the line untouched;
    /// an empty/whitespace howToView clears it to null; otherwise it is trimmed and ≤ 400 chars.
    /// Repeating the same values is a no-op (no write). Logs the actor and change.</summary>
    public async Task<FeatureWriteupRow> LinkAsync(string id, string? planId, string? howToView,
        string? actor = null)
    {
        var row = await RequireAsync(id);
        var proposedPlanId = row.PlanId;
        if (!string.IsNullOrWhiteSpace(planId))
        {
            proposedPlanId = planId.Trim();
            if (!await PlanExistsAsync(proposedPlanId))
                throw new ArgumentException($"planId '{proposedPlanId}' does not match a known plan");
        }
        var proposedHowToView = row.HowToView;
        if (howToView is not null)
        {
            proposedHowToView = string.IsNullOrWhiteSpace(howToView) ? null : howToView.Trim();
            if (proposedHowToView is not null && proposedHowToView.Length > MaxHowToViewChars)
                throw new ArgumentException($"howToView must be at most {MaxHowToViewChars} characters");
        }
        if (string.Equals(row.PlanId, proposedPlanId, StringComparison.Ordinal) &&
            string.Equals(row.HowToView, proposedHowToView, StringComparison.Ordinal))
        {
            _logger.Information(
                "feature write-up link unchanged id={Id} planId={PlanId} howToView={HasHowToView} by={Actor} (idempotent)",
                row.Id, row.PlanId, row.HowToView is not null, actor);
            return row;
        }
        await _store.UpdateLinkAsync(row.Id, proposedPlanId, proposedHowToView);
        var updated = (await _store.GetAsync(row.Id))!;
        _logger.Information(
            "feature write-up link updated id={Id} oldPlanId={OldPlanId} newPlanId={NewPlanId} oldHowToView={OldHasHowToView} newHowToView={NewHasHowToView} by={Actor}",
            row.Id, row.PlanId, updated.PlanId, row.HowToView is not null, updated.HowToView is not null, actor);
        return updated;
    }

    private async Task<bool> PlanExistsAsync(string planId)
    {
        if (await _plans.GetAsync(planId) is not null) return true;
        return (await _workers.ListPlansAsync()).Any(p => string.Equals(p.Id, planId, StringComparison.Ordinal));
    }

    public async Task<IReadOnlyList<FeatureWriteupView>> ListByPlanAsync(string planId)
    {
        var rows = await _store.ListByPlanAsync(planId);
        var list = rows.Select(r => ToView(r, seen: false)).ToList();
        _logger.Information("feature write-up list for plan={PlanId} count={Count}", planId, list.Count);
        return list;
    }

    /// <summary>R2 idempotent backfill: links existing write-ups to a plan when the title/body
    /// clearly names exactly one plan (exact slug/name or a keyword unique among plans). Never
    /// guesses on ambiguity; unresolved rows are returned and logged for the operator. Only
    /// rows whose plan_id is empty are considered, so a re-run is a no-op.</summary>
    public async Task<WriteupBackfillReport> BackfillPlanLinksAsync(CancellationToken ct = default)
    {
        var unlinked = await _store.ListUnlinkedAsync();
        var candidates = new Dictionary<string, WriteupPlanCandidate>(StringComparer.Ordinal);
        foreach (var p in await _plans.ListAsync())
            candidates.TryAdd(p.Id, new WriteupPlanCandidate(p.Id, p.Slug, p.Name));
        foreach (var p in await _workers.ListPlansAsync())
            candidates.TryAdd(p.Id, new WriteupPlanCandidate(p.Id, p.Slug, p.Name));
        var plans = candidates.Values.ToList();
        var report = new WriteupBackfillReport { Scanned = unlinked.Count };
        foreach (var row in unlinked)
        {
            ct.ThrowIfCancellationRequested();
            var match = FeatureWriteupMatcher.Match(row.Title, row.Body, plans);
            if (match.PlanId is not null && await _store.SetPlanLinkIfEmptyAsync(row.Id, match.PlanId))
            {
                report.Linked.Add(new WriteupBackfillLink(row.Id, row.Title, match.PlanId));
                _logger.Information(
                    "write-up backfill linked id={Id} title={Title} planId={PlanId} status={Status}",
                    row.Id, row.Title, match.PlanId, match.Status);
            }
            else if (match.Status == FeatureWriteupMatchStatus.Ambiguous)
            {
                report.Ambiguous.Add(new WriteupBackfillUnresolved(row.Id, row.Title, match.CandidatePlanIds));
                _logger.Information(
                    "write-up backfill unresolved id={Id} title={Title} reason=ambiguous candidates={Candidates} — left unlinked",
                    row.Id, row.Title, string.Join(",", match.CandidatePlanIds));
            }
            else
            {
                report.Unmatched.Add(new WriteupBackfillUnresolved(row.Id, row.Title, match.CandidatePlanIds));
                _logger.Information(
                    "write-up backfill unresolved id={Id} title={Title} reason=no-plan-named — left unlinked",
                    row.Id, row.Title);
            }
        }
        _logger.Information(
            "write-up backfill complete scanned={Scanned} linked={Linked} ambiguous={Ambiguous} unmatched={Unmatched}",
            report.Scanned, report.Linked.Count, report.Ambiguous.Count, report.Unmatched.Count);
        return report;
    }

    public async Task<FeatureWriteupRow> AttachVideoAsync(string id, Stream body, string? contentType, CancellationToken ct = default)
    {
        var row = await RequireAsync(id);
        var saved = await _videos.SaveAsync(row.Id, body, contentType, ct);
        await _store.UpdateVideoAsync(row.Id, saved.Key, saved.Bytes, saved.ContentType);
        _logger.Information("feature write-up video attached id={Id} bytes={Bytes} key={Key}", row.Id, saved.Bytes, saved.Key);
        return (await _store.GetAsync(row.Id))!;
    }

    public async Task<(FeatureWriteupRow Row, string Link)> PublishAsync(string id)
    {
        var row = await RequireAsync(id);
        if (string.IsNullOrWhiteSpace(row.Title) || string.IsNullOrWhiteSpace(row.Body))
            throw new InvalidOperationException("publish requires a title and a body");
        if (string.IsNullOrWhiteSpace(row.VideoKey) || _videos.FindExisting(row.Id) is null)
            throw new InvalidOperationException("publish requires a stored video");
        var now = NowMs();
        if (row.PublishedAt is null)
            await _store.SetPublishedAsync(row.Id, now);
        var published = (await _store.GetAsync(row.Id))!;
        _logger.Information("feature write-up published id={Id} title={Title}", published.Id, published.Title);
        var notified = await NotifyAsync(published.Id);
        return notified;
    }

    public async Task<(FeatureWriteupRow Row, string Link)> NotifyAsync(string id)
    {
        var row = await RequireAsync(id);
        if (row.PublishedAt is null)
            throw new InvalidOperationException("notify requires a published write-up");
        var now = NowMs();
        if (row.NotifiedAt is null)
            await _store.SetNotifiedAsync(row.Id, now);
        var updated = (await _store.GetAsync(row.Id))!;
        var (from, to) = await ResolveRangeAsync(null, null, AudienceAndy);
        var link = GeneratedLink(from, to);
        _logger.Information("feature write-up notified id={Id} link={Link}", updated.Id, link);
        return (updated, link);
    }

    public async Task<FeatureWriteupRow?> GetAsync(string id) => await _store.GetAsync(id);

    public async Task<(DateOnly From, DateOnly To)> ResolveRangeAsync(string? fromRaw, string? toRaw, string username)
    {
        if (TryDate(fromRaw, out var from) && TryDate(toRaw, out var to))
        {
            if (to < from) (from, to) = (to, from);
            return (from, to);
        }
        var unseen = await ListUnseenAsync(username);
        var today = TodayLocal();
        if (unseen.Count > 0)
        {
            var dates = unseen.Select(r => ToReginaDate(r.PublishedAt!.Value)).ToList();
            from = dates.Min();
            to = dates.Max();
            if (to < today) to = today;
            if (from > today) from = today;
            _logger.Information("summary range defaulted to unseen span {From}..{To} count={Count}", from, to, unseen.Count);
            return (from, to);
        }
        from = today.AddDays(-13);
        to = today;
        _logger.Information("summary range defaulted to last 14 days {From}..{To} (no unseen items)", from, to);
        return (from, to);
    }

    public async Task<IReadOnlyList<FeatureWriteupView>> ListForPageAsync(DateOnly from, DateOnly to, string username)
    {
        var published = await _store.ListPublishedAsync();
        var seen = (await _store.ListSeenIdsAsync(username)).ToHashSet(StringComparer.Ordinal);
        var list = new List<FeatureWriteupView>();
        foreach (var row in published)
        {
            var day = ToReginaDate(row.PublishedAt!.Value);
            if (day < from || day > to) continue;
            list.Add(ToView(row, seen.Contains(row.Id)));
        }
        _logger.Information("summary list {From}..{To} user={User} count={Count}", from, to, username, list.Count);
        return list;
    }

    public async Task<IReadOnlyList<FeatureWriteupView>> ListUnseenAsync(string username)
    {
        var published = await _store.ListPublishedAsync();
        var seen = (await _store.ListSeenIdsAsync(username)).ToHashSet(StringComparer.Ordinal);
        var list = published.Where(r => !seen.Contains(r.Id)).Select(r => ToView(r, seen: false)).ToList();
        _logger.Information("unseen list user={User} count={Count} (listing does not mark seen)", username, list.Count);
        return list;
    }

    public async Task<FeatureWriteupView> OpenItemAsync(string id, string username)
    {
        var row = await RequireAsync(id);
        if (row.PublishedAt is null)
            throw new InvalidOperationException("item is not published");
        await _store.MarkSeenAsync(username, row.Id, NowMs());
        _logger.Information("feature write-up seen id={Id} user={User}", row.Id, username);
        return ToView((await _store.GetAsync(row.Id))!, seen: true);
    }

    public async Task<bool> IsSeenAsync(string username, string id) => await _store.IsSeenAsync(username, id);

    public string GeneratedLink(DateOnly from, DateOnly to) =>
        $"{_options.PublicOrigin}/summary?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}";

    public string MediaUrl(string id) => $"/feature-videos/{FeatureVideoStore.SafeId(id)}";

    /// <summary>Absolute playback URL for reports/digests (existing view fields keep the
    /// relative same-origin path; callers outside the browser need a usable URL).</summary>
    public string AbsoluteMediaUrl(string id) =>
        $"{_options.PublicOrigin.TrimEnd('/')}{MediaUrl(id)}";

    /// <summary>Absolute link to one published write-up's summary page.</summary>
    public string SummaryItemUrl(string id) =>
        $"{_options.PublicOrigin.TrimEnd('/')}/summary/{FeatureVideoStore.SafeId(id)}";

    public async Task<object> RetentionAsync()
    {
        var bytes = _videos.DirectoryBytes();
        var lastSweepRaw = await _store.GetMetaAsync("last_sweep_at");
        long? lastSweep = long.TryParse(lastSweepRaw, out var parsed) ? parsed : null;
        var now = NowMs();
        var staleMs = _options.SweepStaleDays * 24L * 60 * 60 * 1000;
        var missed = lastSweep is null || now - lastSweep.Value > staleMs;
        var over = bytes > (long)(_options.MaxDirBytes * _options.AlarmDirFraction);
        var alarm = missed || over;
        string? reason = missed && over ? "missed-sweep-and-directory-over-80pct"
            : missed ? "missed-sweep"
            : over ? "directory-over-80pct"
            : null;
        if (alarm)
            _logger.Warning("feature-video retention alarm reason={Reason} bytes={Bytes} lastSweep={LastSweep}", reason, bytes, lastSweep);
        return new
        {
            videoDir = _videos.Dir,
            bytes,
            maxDirBytes = _options.MaxDirBytes,
            maxVideoBytes = _options.MaxVideoBytes,
            retentionDays = _options.RetentionDays,
            lastSweepAt = lastSweep,
            alarm,
            alarmReason = reason
        };
    }

    public async Task SweepIfDueAsync(CancellationToken ct = default)
    {
        var lastSweepRaw = await _store.GetMetaAsync("last_sweep_at");
        if (long.TryParse(lastSweepRaw, out var last) && NowMs() - last < (long)_options.SweepInterval.TotalMilliseconds)
        {
            _logger.Debug("feature-video sweep skipped; last sweep still fresh");
            return;
        }
        await SweepAsync(ct);
    }

    public async Task SweepAsync(CancellationToken ct = default)
    {
        _videos.EnsureDirectory();
        var cutoff = NowMs() - _options.RetentionDays * 24L * 60 * 60 * 1000;
        var published = (await _store.ListPublishedAsync())
            .Where(r => r.PublishedAt is not null && !string.IsNullOrEmpty(r.VideoKey))
            .OrderBy(r => r.PublishedAt)
            .ToList();
        var pruned = 0;
        foreach (var row in published)
        {
            ct.ThrowIfCancellationRequested();
            var tooOld = row.PublishedAt < cutoff;
            var tooBig = _videos.DirectoryBytes() > _options.MaxDirBytes;
            if (!tooOld && !tooBig) continue;
            _videos.Delete(row.Id);
            await _store.ClearVideoAsync(row.Id);
            pruned++;
            _logger.Information("feature video pruned id={Id} publishedAt={PublishedAt} tooOld={TooOld} tooBig={TooBig}",
                row.Id, row.PublishedAt, tooOld, tooBig);
        }
        await _store.SetMetaAsync("last_sweep_at", NowMs().ToString());
        _logger.Information("feature-video sweep complete pruned={Pruned} bytes={Bytes}", pruned, _videos.DirectoryBytes());
    }

    /// <summary>Test hook: pretend the last successful sweep is older than the alarm window.</summary>
    public Task SetLastSweepAtAsync(long atMs) => _store.SetMetaAsync("last_sweep_at", atMs.ToString());

    private async Task<FeatureWriteupRow> RequireAsync(string id)
    {
        FeatureVideoStore.SafeId(id);
        var row = await _store.GetAsync(id);
        if (row is null) throw new KeyNotFoundException("write-up not found");
        return row;
    }

    private FeatureWriteupView ToView(FeatureWriteupRow row, bool seen) => new()
    {
        Id = row.Id,
        Title = row.Title,
        Body = row.Body,
        PublishedAt = row.PublishedAt,
        PublishedDate = row.PublishedAt is long ms ? ToReginaDate(ms).ToString("yyyy-MM-dd") : null,
        VideoUrl = string.IsNullOrEmpty(row.VideoKey) ? null : MediaUrl(row.Id),
        Unseen = !seen,
        RecordedAt = row.RecordedAt,
        NotifiedAt = row.NotifiedAt,
        PlanId = row.PlanId,
        HowToView = row.HowToView
    };

    private long NowMs() => _time.GetUtcNow().ToUnixTimeMilliseconds();

    private DateOnly TodayLocal() =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), Regina).DateTime);

    public static DateOnly ToReginaDate(long unixMs)
    {
        var utc = DateTimeOffset.FromUnixTimeMilliseconds(unixMs);
        var local = TimeZoneInfo.ConvertTime(utc, Regina);
        return DateOnly.FromDateTime(local.DateTime);
    }

    public static long ReginaDateStartMs(DateOnly day)
    {
        var local = day.ToDateTime(TimeOnly.MinValue);
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        var utc = TimeZoneInfo.ConvertTimeToUtc(unspecified, Regina);
        return new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds();
    }

    private static bool TryDate(string? raw, out DateOnly day)
    {
        day = default;
        return !string.IsNullOrWhiteSpace(raw) && DateOnly.TryParse(raw.Trim(), out day);
    }

    private static TimeZoneInfo ResolveRegina()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("America/Regina"); }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Canada/Saskatchewan");
        }
    }
}

public sealed class FeatureWriteupView
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public long RecordedAt { get; set; }
    public long? PublishedAt { get; set; }
    public string? PublishedDate { get; set; }
    public long? NotifiedAt { get; set; }
    public string? VideoUrl { get; set; }
    public bool Unseen { get; set; }
    public string? PlanId { get; set; }
    public string? HowToView { get; set; }
}

public sealed record WriteupBackfillLink(string WriteupId, string Title, string PlanId);
public sealed record WriteupBackfillUnresolved(string WriteupId, string Title,
    IReadOnlyList<string> CandidatePlanIds);

public sealed class WriteupBackfillReport
{
    public int Scanned { get; set; }
    public List<WriteupBackfillLink> Linked { get; } = new();
    public List<WriteupBackfillUnresolved> Ambiguous { get; } = new();
    public List<WriteupBackfillUnresolved> Unmatched { get; } = new();
}
