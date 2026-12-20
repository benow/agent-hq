namespace AgentHQ.Infrastructure.FeatureWriteups;

/// <summary>
/// Demo videos on the data volume: <c>$AGENTHQ_DATA/feature-videos/&lt;id&gt;&lt;ext&gt;</c>.
/// The file name is derived from the server-generated write-up id. Uploads stream to disk;
/// they are never buffered whole in memory and never written under the exchange blob dir.
/// </summary>
public sealed class FeatureVideoStore
{
    private readonly string _dir;
    private readonly string _blobDir;
    private readonly long _maxBytes;
    private readonly Serilog.ILogger _logger;

    public FeatureVideoStore(string dir, string blobDir, long maxBytes, Serilog.ILogger? logger = null)
    {
        _dir = dir;
        _blobDir = blobDir;
        _maxBytes = maxBytes;
        _logger = logger ?? Serilog.Log.ForContext<FeatureVideoStore>();
    }

    public string Dir => _dir;
    public long MaxBytes => _maxBytes;

    public void EnsureDirectory()
    {
        Directory.CreateDirectory(_dir);
        _logger.Information("feature-videos directory ready at {Dir} (not {BlobDir})", _dir, _blobDir);
    }

    public string PathFor(string writeupId, string extension)
    {
        var id = SafeId(writeupId);
        var ext = SafeExt(extension);
        return Path.Combine(_dir, id + ext);
    }

    public string? FindExisting(string writeupId)
    {
        var id = SafeId(writeupId);
        if (!Directory.Exists(_dir)) return null;
        foreach (var path in Directory.EnumerateFiles(_dir, id + ".*"))
            return path;
        var bare = Path.Combine(_dir, id);
        return File.Exists(bare) ? bare : null;
    }

    /// <summary>Streams <paramref name="body"/> to disk and returns the stored path, byte count, and content type.</summary>
    public async Task<(string Path, long Bytes, string ContentType, string Key)> SaveAsync(
        string writeupId, Stream body, string? contentType, CancellationToken ct = default)
    {
        EnsureDirectory();
        var ext = ExtensionFor(contentType);
        var path = PathFor(writeupId, ext);
        var tmp = path + ".partial";
        long written = 0;
        try
        {
            await using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[64 * 1024];
                int read;
                while ((read = await body.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
                {
                    written += read;
                    if (written > _maxBytes)
                    {
                        throw new InvalidOperationException(
                            $"video exceeds the {_maxBytes}-byte feature-video cap");
                    }
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }
            if (written == 0)
                throw new InvalidOperationException("video upload was empty");
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
            var storedType = string.IsNullOrWhiteSpace(contentType) ? "video/mp4" : contentType.Split(';')[0].Trim();
            _logger.Information("feature video stored id={Id} bytes={Bytes} path={Path}", writeupId, written, path);
            return (path, written, storedType, Path.GetFileName(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.Error(ex, "feature video save failed id={Id} path={Path} written={Written}. Fix: check volume permissions and the 512 MiB cap",
                writeupId, path, written);
            try { if (File.Exists(tmp)) File.Delete(tmp); }
            catch (IOException cleanup)
            {
                _logger.Warning(cleanup, "could not delete partial feature video {Tmp}", tmp);
            }
            throw;
        }
    }

    public long DirectoryBytes()
    {
        if (!Directory.Exists(_dir)) return 0;
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(_dir))
        {
            try { total += new FileInfo(file).Length; }
            catch (IOException ex)
            {
                _logger.Warning(ex, "could not stat feature video {File} while measuring directory size", file);
            }
        }
        return total;
    }

    public void Delete(string writeupId)
    {
        var path = FindExisting(writeupId);
        if (path is null) return;
        try
        {
            File.Delete(path);
            _logger.Information("feature video deleted id={Id} path={Path}", writeupId, path);
        }
        catch (IOException ex)
        {
            _logger.Warning(ex, "could not delete feature video id={Id} path={Path}", writeupId, path);
        }
    }

    public static string SafeId(string writeupId) =>
        Guid.TryParse(writeupId, out var g) ? g.ToString("D") : throw new ArgumentException("write-up id is not a GUID", nameof(writeupId));

    private static string SafeExt(string extension)
    {
        var ext = (extension ?? "").Trim().ToLowerInvariant();
        if (ext.Length == 0) return ".mp4";
        if (!ext.StartsWith('.')) ext = "." + ext;
        return ext is ".mp4" or ".webm" or ".mov" or ".mkv" ? ext : ".mp4";
    }

    private static string ExtensionFor(string? contentType)
    {
        var type = (contentType ?? "").Split(';')[0].Trim().ToLowerInvariant();
        return type switch
        {
            "video/webm" => ".webm",
            "video/quicktime" => ".mov",
            "video/x-matroska" => ".mkv",
            _ => ".mp4"
        };
    }
}
