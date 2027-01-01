using System.Text.Json;

namespace AgentHQ.Api.Spoke;

/// <summary>
/// Spoke mode (distributed part 4): set <c>AGENTHQ_HUB_URL</c> and this process runs as a
/// spoke beside an agent implementation — engine, watchers, provider and hook ingest stay
/// live on loopback, public surfaces (UI, MCP, REST reads) are withheld, and the forwarder
/// replicates outcomes to the hub. Unset, the process is exactly today's hub, which is the
/// rollback plan. Identity persists in <paramref name="StatePath"/> (worker id + bearer
/// token from pairing/registration); a spoke that has never paired still boots and serves
/// the hook path, retrying registration in the background.
/// </summary>
public sealed record SpokeOptions(string HubUrl, string SpokeName, string StatePath, string Version,
    AgentHQ.Models.PlanProjectionOptions? PlanProjection = null)
{
    public static SpokeOptions? FromEnvironment(Func<string, string?> env, string dataDir, string version)
    {
        var hubUrl = env("AGENTHQ_HUB_URL");
        if (string.IsNullOrWhiteSpace(hubUrl)) return null;
        var name = env("AGENTHQ_SPOKE_NAME");
        if (string.IsNullOrWhiteSpace(name))
            name = System.Net.Dns.GetHostName().ToLowerInvariant();
        return new SpokeOptions(hubUrl.TrimEnd('/'), name,
            Path.Combine(dataDir, "spoke", "worker.json"), version,
            AgentHQ.Models.PlanProjectionOptions.FromEnvironment(env));
    }

    /// <summary>The persisted pairing result. Absent file = never paired.</summary>
    public sealed record WorkerState(string WorkerId, string Token);

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public WorkerState? LoadState()
    {
        try
        {
            if (!File.Exists(StatePath)) return null;
            return JsonSerializer.Deserialize<WorkerState>(File.ReadAllText(StatePath), Json);
        }
        catch (IOException ex)
        {
            Serilog.Log.ForContext<SpokeOptions>().Warning(ex,
                "spoke: unreadable worker state at {Path} — treating this spoke as unpaired and re-registering", StatePath);
            return null;
        }
    }

    public void SaveState(WorkerState state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
        File.WriteAllText(StatePath, JsonSerializer.Serialize(state, Json));
    }
}
