using AgentHQ.Api.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Serilog;

namespace AgentHQ.Api.Mcp;

/// <summary>
/// MCP request filters that enforce <see cref="ReaderMcpCatalog"/> for a
/// <c>reader</c> principal. Agent and admin catalogs stay unfiltered.
/// Loopback is synthetic admin, so the in-memory test host and local curl
/// keep the full list.
/// </summary>
public static class ReaderMcpFilters
{
    private static readonly Serilog.ILogger Logger = Log.ForContext(typeof(ReaderMcpFilters));

    public static void Register(IMcpRequestFilterBuilder filters)
    {
        filters.AddListToolsFilter(next => async (request, cancellationToken) =>
        {
            var result = await next(request, cancellationToken);
            var principal = Principal(request.Services);
            if (principal is null || !ReaderMcpCatalog.IsReader(principal.Role))
            {
                Logger.Debug("mcp tools/list: role={Role} catalog=full count={Count}",
                    principal?.Role ?? "(none)", result.Tools.Count);
                return result;
            }

            var kept = result.Tools.Where(t => ReaderMcpCatalog.Allows(t.Name)).ToList();
            Logger.Information(
                "mcp tools/list: reader {Username} catalog={Kept} of {Total} (writes omitted)",
                principal.Username, kept.Count, result.Tools.Count);
            result.Tools = kept;
            return result;
        });

        filters.AddCallToolFilter(next => async (request, cancellationToken) =>
        {
            var principal = Principal(request.Services);
            var name = request.Params?.Name;
            if (principal is not null && ReaderMcpCatalog.IsReader(principal.Role)
                && !ReaderMcpCatalog.Allows(name))
            {
                Logger.Warning(
                    "mcp tools/call refused: reader {Username} tool={Tool} reason=not-in-read-catalog",
                    principal.Username, name ?? "(missing)");
                return new CallToolResult
                {
                    IsError = true,
                    Content =
                    [
                        new TextContentBlock
                        {
                            Text = $"reader role cannot call '{name}': that tool is not on the read catalog"
                        }
                    ]
                };
            }

            Logger.Debug("mcp tools/call: role={Role} tool={Tool}",
                principal?.Role ?? "(none)", name ?? "(missing)");
            return await next(request, cancellationToken);
        });
    }

    private static AgentHqPrincipal? Principal(IServiceProvider? services)
    {
        if (services is null) return null;
        var accessor = services.GetService<IHttpContextAccessor>();
        return accessor?.HttpContext?.GetPrincipal();
    }
}
