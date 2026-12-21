using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Serilog;

namespace AgentHQ.Api.Mcp;

/// <summary>
/// MCP SDK 2.3.0 binds required caller arguments inside the default call-tool handler.
/// A missing key becomes <c>ArgumentException</c> and the client only sees the generic
/// invoke-error. This filter runs before that bind: it names the first missing advertised
/// caller key and returns <c>missing required argument '&lt;name&gt;'</c> with
/// <c>IsError</c> true. Injected services are not advertised keys. A present key with the
/// wrong JSON type is left to the SDK.
/// </summary>
public static class RequiredArgumentFilter
{
    private static readonly Serilog.ILogger Log = Serilog.Log.ForContext("Subsystem", "mcp");

    public static McpRequestFilter<CallToolRequestParams, CallToolResult> Filter { get; } =
        next => (context, cancellationToken) => InvokeAsync(next, context, cancellationToken);

    private static async ValueTask<CallToolResult> InvokeAsync(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next,
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken)
    {
        var toolName = context.Params?.Name ?? "";
        if (TryMissingRequired(context, out var missing))
        {
            Log.Warning(
                "[mcp] tools/call {Tool} missing required argument {Argument} — SDK bind would hide this as a generic invoke-error. Fix: pass the advertised key; empty string is the documented no-filter sentinel",
                toolName, missing);
            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = $"missing required argument '{missing}'" }]
            };
        }

        Log.Debug("[mcp] tools/call {Tool} required caller keys present — invoking handler", toolName);
        return await next(context, cancellationToken);
    }

    /// <summary>
    /// True when the matched tool advertises a required caller key that the argument
    /// dictionary does not carry (absent, JSON null, or undefined). The first missing
    /// name in schema <c>required</c> order is the one the SDK would have named.
    /// </summary>
    internal static bool TryMissingRequired(
        RequestContext<CallToolRequestParams> context, out string missing)
    {
        missing = "";
        if (context.MatchedPrimitive is not McpServerTool tool)
        {
            Log.Debug("[mcp] tools/call {Tool} has no matched McpServerTool — skip required-key check",
                context.Params?.Name ?? "");
            return false;
        }

        IReadOnlyList<string> required;
        try
        {
            required = RequiredCallerKeys(tool.ProtocolTool.InputSchema);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            // Schema read failed: named, logged, then the SDK bind path still runs.
            // Swallowing this without a log would hide a broken advertisement.
            Log.Warning(ex,
                "[mcp] tools/call {Tool} could not read InputSchema.required — falling through to SDK bind. Fix: inspect the tool advertisement",
                tool.ProtocolTool.Name);
            return false;
        }

        if (required.Count == 0)
        {
            Log.Debug("[mcp] tools/call {Tool} advertises no required caller keys", tool.ProtocolTool.Name);
            return false;
        }

        var args = context.Params?.Arguments;
        foreach (var key in required)
        {
            if (args is null || !args.TryGetValue(key, out var value) ||
                value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                missing = key;
                return true;
            }
        }

        return false;
    }

    internal static IReadOnlyList<string> RequiredCallerKeys(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return [];
        if (!schema.TryGetProperty("required", out var required) || required.ValueKind != JsonValueKind.Array)
            return [];

        var keys = new List<string>();
        foreach (var item in required.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var name = item.GetString();
                if (!string.IsNullOrEmpty(name))
                    keys.Add(name);
            }
        }

        return keys;
    }
}
