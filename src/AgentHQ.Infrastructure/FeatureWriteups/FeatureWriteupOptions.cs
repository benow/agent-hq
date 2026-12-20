namespace AgentHQ.Infrastructure.FeatureWriteups;

/// <summary>
/// Digest store configuration. Videos live under <see cref="VideoDir"/> on the data volume,
/// never in the container image and never in the exchange blob directory.
/// </summary>
public sealed class FeatureWriteupOptions
{
    public const long DefaultMaxVideoBytes = 512L * 1024 * 1024;
    public const long DefaultMaxDirBytes = 20L * 1024 * 1024 * 1024;
    public const int DefaultRetentionDays = 180;
    public const int DefaultSweepStaleDays = 7;
    public const double DefaultAlarmDirFraction = 0.80;
    public const string DefaultPublicOrigin = "https://192.168.0.178:5317";

    public string VideoDir { get; init; } = "";
    public string BlobDir { get; init; } = "";
    public long MaxVideoBytes { get; init; } = DefaultMaxVideoBytes;
    public long MaxDirBytes { get; init; } = DefaultMaxDirBytes;
    public int RetentionDays { get; init; } = DefaultRetentionDays;
    public int SweepStaleDays { get; init; } = DefaultSweepStaleDays;
    public double AlarmDirFraction { get; init; } = DefaultAlarmDirFraction;
    public string PublicOrigin { get; init; } = DefaultPublicOrigin;
    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromHours(24);

    public static FeatureWriteupOptions FromEnvironment(Func<string, string?> get, string dataDir, string blobDir)
    {
        var videoDir = get("AGENTHQ_FEATURE_VIDEO_DIR");
        return new FeatureWriteupOptions
        {
            VideoDir = string.IsNullOrWhiteSpace(videoDir)
                ? Path.Combine(dataDir, "feature-videos")
                : videoDir,
            BlobDir = blobDir,
            MaxVideoBytes = Long(get, "AGENTHQ_FEATURE_VIDEO_MAX_BYTES", DefaultMaxVideoBytes, 1, 4L * 1024 * 1024 * 1024),
            MaxDirBytes = Long(get, "AGENTHQ_FEATURE_VIDEO_MAX_DIR_BYTES", DefaultMaxDirBytes, 1024, 200L * 1024 * 1024 * 1024),
            RetentionDays = (int)Long(get, "AGENTHQ_FEATURE_VIDEO_RETENTION_DAYS", DefaultRetentionDays, 1, 3650),
            SweepStaleDays = (int)Long(get, "AGENTHQ_FEATURE_VIDEO_SWEEP_STALE_DAYS", DefaultSweepStaleDays, 1, 365),
            PublicOrigin = string.IsNullOrWhiteSpace(get("AGENTHQ_SUMMARY_PUBLIC_ORIGIN"))
                ? DefaultPublicOrigin
                : get("AGENTHQ_SUMMARY_PUBLIC_ORIGIN")!.Trim().TrimEnd('/')
        };
    }

    private static long Long(Func<string, string?> get, string name, long fallback, long min, long max)
    {
        var raw = get(name);
        if (string.IsNullOrWhiteSpace(raw) || !long.TryParse(raw, out var value)) return fallback;
        if (value < min) return min;
        if (value > max) return max;
        return value;
    }
}
