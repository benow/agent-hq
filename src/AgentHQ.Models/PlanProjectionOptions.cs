namespace AgentHQ.Models;

/// <summary>
/// Phase 2b projection options (§E.1). Defaults are the contract's; enabled is off unless
/// explicitly set. Environment parsing is done through an injected reader so tests never
/// touch process-wide variables.
/// </summary>
public sealed record PlanProjectionOptions
{
    public bool Enabled { get; init; } = false;
    /// <summary>Repo id or repo name (root directory basename); Phase 2 projects one repo.</summary>
    public string Repository { get; init; } = "";
    /// <summary>Relative to the repo root, or absolute. Must exist and be executable.</summary>
    public string EnginePath { get; init; } = "scripts/nastv-plan-state.sh";
    public int TimeoutSeconds { get; init; } = 300;
    public bool Fetch { get; init; } = true;
    public bool FetchBranches { get; init; } = true;
    public int QuietSeconds { get; init; } = 5;
    public int MinRefreshIntervalSeconds { get; init; } = 60;
    public int WatchDebounceMilliseconds { get; init; } = 500;
    public int MaxEnvelopeBytes { get; init; } = 65536;
    public int MaxCacheBytes { get; init; } = 4194304;

    public static PlanProjectionOptions FromEnvironment(Func<string, string?> env) => new()
    {
        Enabled = ParseBool(env("AGENTHQ_PLAN_PROJECTION_ENABLED"), false),
        Repository = (env("AGENTHQ_PLAN_PROJECTION_REPOSITORY") ?? "").Trim(),
        EnginePath = string.IsNullOrWhiteSpace(env("AGENTHQ_PLAN_PROJECTION_ENGINE"))
            ? "scripts/nastv-plan-state.sh"
            : env("AGENTHQ_PLAN_PROJECTION_ENGINE")!.Trim(),
        TimeoutSeconds = ParseInt(env("AGENTHQ_PLAN_PROJECTION_TIMEOUT_SECONDS"), 300),
        Fetch = ParseBool(env("AGENTHQ_PLAN_PROJECTION_FETCH"), true),
        FetchBranches = ParseBool(env("AGENTHQ_PLAN_PROJECTION_FETCH_BRANCHES"), true),
        QuietSeconds = ParseInt(env("AGENTHQ_PLAN_PROJECTION_QUIET_SECONDS"), 5),
        MinRefreshIntervalSeconds = ParseInt(env("AGENTHQ_PLAN_PROJECTION_MIN_REFRESH_SECONDS"), 60),
        WatchDebounceMilliseconds = ParseInt(env("AGENTHQ_PLAN_PROJECTION_WATCH_DEBOUNCE_MS"), 500)
    };

    /// <summary>Validation for the options themselves (not repository/engine resolution).
    /// Empty means usable when Enabled; disabled is always valid.</summary>
    public IReadOnlyList<string> ValidationErrors()
    {
        if (!Enabled) return Array.Empty<string>();
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Repository)) errors.Add("Repository is required when Enabled");
        if (string.IsNullOrWhiteSpace(EnginePath)) errors.Add("EnginePath is required when Enabled");
        if (TimeoutSeconds <= 0) errors.Add("TimeoutSeconds must be > 0");
        if (QuietSeconds < 0) errors.Add("QuietSeconds must be >= 0");
        if (MinRefreshIntervalSeconds < 0) errors.Add("MinRefreshIntervalSeconds must be >= 0");
        if (WatchDebounceMilliseconds < 0) errors.Add("WatchDebounceMilliseconds must be >= 0");
        if (MaxEnvelopeBytes <= 0) errors.Add("MaxEnvelopeBytes must be > 0");
        if (MaxCacheBytes <= 0) errors.Add("MaxCacheBytes must be > 0");
        if (MaxEnvelopeBytes > MaxCacheBytes) errors.Add("MaxEnvelopeBytes must be <= MaxCacheBytes");
        return errors;
    }

    private static bool ParseBool(string? value, bool defaultValue)
    {
        if (string.IsNullOrWhiteSpace(value)) return defaultValue;
        return value.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => defaultValue
        };
    }

    private static int ParseInt(string? value, int defaultValue) =>
        int.TryParse(value?.Trim(), out var parsed) ? parsed : defaultValue;
}
