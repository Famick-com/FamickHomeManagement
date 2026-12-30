using Famick.HomeManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Famick.HomeManagement.Infrastructure.Services;

/// <summary>
/// Saves the removal or revocation of a member's standing credentials, some of which may be going
/// at the same moment for another reason.
/// </summary>
internal static class CredentialSweep
{
    /// <summary>
    /// Saves, treating a row that is already gone as done rather than as a failure that would undo
    /// the rest. The caller's other tracked changes stay as they are.
    /// </summary>
    public static async Task SaveAsync(HomeManagementDbContext context, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateConcurrencyException ex) when (ex.Entries.Count > 0)
            {
                foreach (var entry in ex.Entries)
                {
                    entry.State = EntityState.Detached;
                }
            }
        }
    }
}
