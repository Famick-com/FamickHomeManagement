using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.OAuth;
using Microsoft.Extensions.Logging;

namespace Famick.HomeManagement.Jobs;

/// <summary>
/// Removes what connected apps leave behind: expired codes and tokens, and connections with none
/// left. An app that keeps itself connected leaves a pair of tokens every hour.
/// </summary>
public class OAuthCleanupJob(HomeManagementDbContext context) : IJob
{
    public async Task RunJob(ILogger logger, CancellationToken ct)
    {
        var (tokens, connections) = await OAuthConnections.RemoveExpiredAsync(context, DateTime.UtcNow, ct);
        logger.LogInformation(
            "OAuth cleanup complete: {Tokens} token(s), {Connections} connection(s)", tokens, connections);
    }
}
