using AgentHQ.Models;

namespace AgentHQ.Infrastructure.Stores;

/// <summary>
/// Plan-anchored messages (part 6, stage 1): Linda's channel. Written at the hub, delivered
/// to the owning spoke via harness injection, evidence lands in the plan's Status Log.
/// The store tracks delivery so undelivered messages survive spoke downtime — the injection
/// happens on the spoke's next prompt, whenever that is.
/// </summary>
public interface IMessageStore
{
    Task<PlanMessageRow> InsertAsync(PlanMessageRow row);
    Task<IReadOnlyList<PlanMessageRow>> ForPlanAsync(string planId);
    /// <summary>Undelivered messages for a repository (the spoke's digest input, in write
    /// order). Empty when the repo id is unknown or nothing is pending.</summary>
    Task<IReadOnlyList<PlanMessageRow>> PendingForRepositoryAsync(string repositoryId);
    /// <summary>Marks a message delivered via the named path (injection / drawer fetch).
    /// Returns false when another delivery already recorded — idempotent, first wins.</summary>
    Task<bool> MarkDeliveredAsync(string messageId, string via);
    Task<bool> MarkRepliedAsync(string messageId, DateTimeOffset at);
    /// <summary>Every message for a plan that has at least one reply (thread view, latest first
    /// by plan).</summary>
    Task<IReadOnlyList<PlanMessageRow>> ThreadForPlanAsync(string planId);
}
