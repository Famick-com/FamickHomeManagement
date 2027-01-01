using System.Text.RegularExpressions;
using Famick.HomeManagement.Core.Exceptions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Famick.HomeManagement.Mcp;

/// <summary>
/// Tells an assistant why what it asked for was refused, by a tool or by the household's rules, as the
/// API tells the apps. Anything else that goes wrong keeps the SDK's answer, which gives no details.
/// </summary>
internal static partial class McpToolErrors
{
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) => async (context, cancellationToken) =>
    {
        try
        {
            return await next(context, cancellationToken);
        }
        catch (DomainException ex)
        {
            return Refusal(Describe(ex));
        }
        catch (McpException ex) when (ex is not McpProtocolException)
        {
            return Refusal(ex.Message);
        }
    };

    private static CallToolResult Refusal(string reason) =>
        new() { IsError = true, Content = [new TextContentBlock { Text = reason }] };

    private static string Describe(DomainException ex) => ex is EntityNotFoundException missing
        ? $"There's no {WordBreak().Replace(missing.EntityType, " ").ToLowerInvariant()} with the id {missing.EntityId}."
        : ex.Message;

    [GeneratedRegex("(?<=[a-z])(?=[A-Z])")]
    private static partial Regex WordBreak();
}
