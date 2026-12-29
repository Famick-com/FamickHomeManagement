namespace Famick.HomeManagement.Mcp.RateLimiting;

/// <summary>
/// Limits how often one credential may call the MCP endpoint. A host running several instances
/// can register one that shares its counts, in place of the in-memory one.
/// </summary>
public interface IMcpRateLimiter
{
    /// <summary>Counts one request. Null when it may go ahead, otherwise how long to wait.</summary>
    ValueTask<TimeSpan?> CheckAsync(string credentialId, CancellationToken cancellationToken = default);
}
