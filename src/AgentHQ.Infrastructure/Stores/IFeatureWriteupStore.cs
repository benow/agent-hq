namespace AgentHQ.Infrastructure.Stores;

public sealed class FeatureWriteupRow
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string Audience { get; set; } = "andy";
    public string? VideoKey { get; set; }
    public long? VideoBytes { get; set; }
    public string? VideoContentType { get; set; }
    public long RecordedAt { get; set; }
    public long? PublishedAt { get; set; }
    public long? NotifiedAt { get; set; }
    public string? CreatedBy { get; set; }
}

public interface IFeatureWriteupStore
{
    Task InsertAsync(FeatureWriteupRow row);
    Task<FeatureWriteupRow?> GetAsync(string id);
    Task UpdateVideoAsync(string id, string videoKey, long bytes, string contentType);
    Task SetPublishedAsync(string id, long publishedAt);
    Task SetNotifiedAsync(string id, long notifiedAt);
    Task<IReadOnlyList<FeatureWriteupRow>> ListPublishedAsync();
    Task MarkSeenAsync(string username, string writeupId, long seenAt);
    Task<bool> IsSeenAsync(string username, string writeupId);
    Task<IReadOnlyList<string>> ListSeenIdsAsync(string username);
    Task SetMetaAsync(string key, string value);
    Task<string?> GetMetaAsync(string key);
    Task ClearVideoAsync(string id);
}
