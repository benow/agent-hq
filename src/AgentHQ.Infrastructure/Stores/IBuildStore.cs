namespace AgentHQ.Infrastructure.Stores;

public sealed class BuildSnapshotRow
{
    public string Payload { get; set; } = "";
    public long CollectedAt { get; set; }
}

public sealed class BuildStepEventRow
{
    public long Id { get; set; }
    public string Step { get; set; } = "";
    public string Phase { get; set; } = "";
    public string? Session { get; set; }
    public string? Sha { get; set; }
    public string? Host { get; set; }
    public string? Resource { get; set; }
    public long Ts { get; set; }
    public long? DurationMs { get; set; }
    public int Skipped { get; set; }
    public string Payload { get; set; } = "";
}

public sealed class BuildSessionActivityRow
{
    public string Session { get; set; } = "";
    public long LastTs { get; set; }
}

public sealed class BuildProblemRow
{
    public string Fingerprint { get; set; } = "";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public int Seen { get; set; }
    public long FirstSeen { get; set; }
    public long LastSeen { get; set; }
    public long? ResolvedAt { get; set; }
}

/// <summary>Build-system snapshot, step events, and HQ-local problems. SQLite and PostgreSQL.</summary>
public interface IBuildStore
{
    Task UpsertSnapshotAsync(string payload, long collectedAt);
    Task<BuildSnapshotRow?> GetSnapshotAsync();
    Task InsertEventAsync(BuildStepEventRow row);
    Task<IReadOnlyList<BuildStepEventRow>> ListEventsAsync(string? step = null, int limit = 2000);
    Task<IReadOnlyList<BuildStepEventRow>> ListOpenStartsAsync();
    Task ResolveFingerprintAsync(string fingerprint, long now);
    Task<IReadOnlyList<long>> SuccessfulDurationsAsync(string step, int take);
    Task<int> CountEventsForStepAsync(string step);
    Task PruneEventsAsync(long olderThanMs, int keepPerStep);
    /// <summary>Latest build-step event timestamp per session at or after <paramref name="sinceMs"/>.</summary>
    Task<IReadOnlyList<BuildSessionActivityRow>> ListSessionActivitySinceAsync(long sinceMs);
    /// <summary>Upserts the problem and returns true when its build.problem event should be
    /// appended: the problem is newly opened (no row, or an open row was resolved) or its title
    /// changed. seen/detail/last_seen always update.</summary>
    Task<bool> UpsertProblemAsync(string fingerprint, string title, string detail, long now);
    Task ResolveMissingAsync(IReadOnlyCollection<string> liveFingerprints, long now);
    Task<IReadOnlyList<BuildProblemRow>> ListProblemsAsync(bool openOnly);
    Task PruneResolvedProblemsAsync(long olderThanMs);
    Task SetMetaAsync(string key, string value);
    Task<string?> GetMetaAsync(string key);
    Task<(int Events, int Problems, int OpenProblems)> CountsAsync();
}
