using System.Diagnostics;
using Famick.HomeManagement.Mcp.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Famick.HomeManagement.Mcp;

/// <summary>
/// Logs each tool call: which credential, which tool, how it went and how long it took. Never the
/// arguments or the result, which are the household's own data.
/// </summary>
/// <remarks>
/// The SDK's own loggers write the requested name and whole exceptions, so hosts keep
/// <c>ModelContextProtocol</c> out of their logs. Calls refused by a tool's policy don't get here.
/// </remarks>
internal sealed class McpCallLog
{
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) => async (context, cancellationToken) =>
    {
        var logger = context.Services!.GetRequiredService<ILogger<McpCallLog>>();
        // The name of the tool that matched, not the one asked for, which could be any text
        var tool = context.MatchedPrimitive?.Id ?? "(unknown)";
        var started = Stopwatch.GetTimestamp();
        var outcome = "failed";
        try
        {
            var result = await next(context, cancellationToken);
            outcome = result.IsError == true ? "error" : "ok";
            return result;
        }
        catch (Exception ex)
        {
            // The type only: a message can quote what the assistant sent
            outcome = "failed with " + ex.GetType().Name;
            throw;
        }
        finally
        {
            logger.LogInformation(
                "MCP tool {Tool} called with credential {CredentialId}: {Outcome} in {ElapsedMs} ms",
                tool, context.User.CredentialId(), outcome, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    };
}
