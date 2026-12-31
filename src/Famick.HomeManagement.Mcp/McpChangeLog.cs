using System.Security.Claims;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Mcp.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Famick.HomeManagement.Mcp;

/// <summary>
/// Keeps what each assistant changed, for its member to look back on. Every tool that makes a change
/// records it here once the change is saved.
/// </summary>
/// <remarks>
/// A tool makes its change without the call's cancellation token, and only checks and lookups use it.
/// Otherwise an assistant hanging up between the save and the record would leave a change nobody can see.
/// </remarks>
public sealed class McpChangeLog(HomeManagementDbContext db, ILogger<McpChangeLog> logger)
{
    /// <summary>How long a change is kept. Older ones are cleared as new ones are recorded.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromDays(90);

    /// <summary>
    /// Records a change that has been made. It never fails the call: the change stands, and an
    /// assistant told otherwise would make it again.
    /// </summary>
    public async Task RecordAsync(ClaimsPrincipal user, string tool, string recordType, Guid recordId)
    {
        var credentialId = user.CredentialId();
        logger.LogInformation(
            "MCP credential {CredentialId} changed {RecordType} {RecordId} with {Tool}", credentialId, recordType, recordId, tool);

        var now = DateTime.UtcNow;
        var change = new McpChange
        {
            Id = Guid.NewGuid(),
            UserId = user.MemberId(),
            CredentialId = Guid.Parse(credentialId!),
            Tool = tool,
            RecordType = recordType,
            RecordId = recordId,
            CreatedAt = now
        };
        try
        {
            change.TenantId = db.EffectiveTenantId ?? throw new InvalidOperationException("The request has no household.");
            db.McpChanges.Add(change);
            // Not the call's own cancellation: the change is made, whether or not anyone still waits
            await db.SaveChangesAsync(CancellationToken.None);

            var cutoff = now - Kept;
            await db.McpChanges
                .Where(c => c.TenantId == change.TenantId && c.CreatedAt < cutoff)
                .ExecuteDeleteAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Let go of it, so nothing saved later in the call tries it again
            db.Entry(change).State = EntityState.Detached;
            logger.LogError(ex, "Couldn't record what MCP credential {CredentialId} changed with {Tool}", credentialId, tool);
        }
    }
}
