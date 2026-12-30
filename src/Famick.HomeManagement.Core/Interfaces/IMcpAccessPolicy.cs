namespace Famick.HomeManagement.Core.Interfaces;

/// <summary>
/// Whether a member may use the MCP endpoint right now, and whether they may make changes
/// through it. Asked on every request, whatever kind of credential the request carries, so
/// losing a role, a plan or the membership counts from the next call.
/// </summary>
public interface IMcpAccessPolicy
{
    /// <param name="userId">The member the credential acts as.</param>
    /// <param name="tenantId">The household the credential was issued in.</param>
    /// <param name="writeGranted">Whether the credential was granted changes.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task<McpAccess> CheckAsync(
        Guid userId, Guid tenantId, bool writeGranted, CancellationToken cancellationToken = default);
}

/// <param name="Status">Whether the member may use the endpoint at all.</param>
/// <param name="CanWrite">
/// The lesser of what the credential was granted and what the member's current role allows.
/// </param>
public sealed record McpAccess(McpAccessStatus Status, bool CanWrite);

public enum McpAccessStatus
{
    /// <summary>
    /// The member or their household can't use Famick now: gone, inactive, being deleted, or without a
    /// role.
    /// </summary>
    NotAllowed,

    /// <summary>The member has a new password to set or terms to accept in the app first.</summary>
    MemberMustAct,

    /// <summary>The household's plan doesn't include AI assistants, or has lapsed.</summary>
    PlanNotIncluded,

    Allowed
}
