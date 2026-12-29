using AgentHQ.Core.Auth;

namespace AgentHQ.Api.Mcp;

/// <summary>
/// The hard MCP grant for role <c>reader</c>. Status and diagnosis reads only.
/// Writes, implement-routing, identity, and admin names stay off this list.
/// OpenClaw's soft <c>toolFilter.include</c> is a separate catalog.
/// </summary>
public static class ReaderMcpCatalog
{
    public static readonly IReadOnlySet<string> ReadTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "get_overview",
        "list_plans",
        "read_plan",
        "get_events",
        "list_repositories",
        "list_lessons",
        "get_guide",
        "get_build_status",
        "list_build_problems",
        "get_fleet_health",
        "list_sessions",
        "get_session_digest",
        "get_session_messages",
        "feature_writeup_list_unseen",
        "exchange_list_open",
        "get_daily_digest"
    };

    /// <summary>Names a reader tools/list must omit and tools/call must refuse.</summary>
    public static readonly IReadOnlyList<string> RefusedTools =
    [
        "submit_plan",
        "update_plan",
        "update_plan_status",
        "close_archived_plan",
        "retire_duplicate_holder",
        "restore_plan",
        "feature_writeup_publish",
        "feature_writeup_record",
        "exchange_ack",
        "exchange_claim",
        "exchange_cursor",
        "exchange_download",
        "exchange_get",
        "exchange_kill",
        "exchange_list_inbox",
        "exchange_post",
        "exchange_presence",
        "exchange_reply",
        "exchange_upload",
        "exchange_watch",
        "pause_build",
        "resume_build",
        "cancel_build",
        "set_plan_metadata",
        "set_plan_blocked",
        "record_plan_outcome",
        "claim_plan",
        "release_plan",
        "set_plan_write_scope"
    ];

    public static bool IsReader(string? role) =>
        string.Equals(role, AuthRoles.Reader, StringComparison.Ordinal);

    public static bool Allows(string? toolName) =>
        !string.IsNullOrEmpty(toolName) && ReadTools.Contains(toolName);
}
