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
    public const string AudienceAndy = "andy";
    private static readonly TimeZoneInfo Regina = ResolveRegina();

    private readonly IFeatureWriteupStore _store;
    private readonly FeatureVideoStore _videos;
    private readonly FeatureWriteupOptions _options;
    private readonly Serilog.ILogger _logger;
    private readonly TimeProvider _time;

    public FeatureWriteupService(IFeatureWriteupStore store, FeatureVideoStore videos,
        FeatureWriteupOptions options, Serilog.ILogger? logger = null, TimeProvider? time = null)
    {
        _store = store;
        _videos = videos;
        _options = options;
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

    public async Task<FeatureWriteupRow> RecordAsync(string title, string body, string? createdBy)
    {
        title = (title ?? "").Trim();
        body = (body ?? "").Trim();
        if (title.Length == 0) throw new ArgumentException("title is required");
        if (body.Length == 0) throw new ArgumentException("body is required");
        if (body.Length > MaxBodyChars)
            throw new ArgumentException($"body must be at most {MaxBodyChars} characters");
        var row = new FeatureWriteupRow
        {
            Id = Guid.NewGuid().ToString("D"),
            Title = title,
            Body = body,
            Audience = AudienceAndy,
            RecordedAt = NowMs(),
            CreatedBy = createdBy
        };
        await _store.InsertAsync(row);
        _logger.Information("feature write-up recorded id={Id} title={Title} by={By}", row.Id, row.Title, createdBy);
        return row;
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
        NotifiedAt = row.NotifiedAt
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
}
