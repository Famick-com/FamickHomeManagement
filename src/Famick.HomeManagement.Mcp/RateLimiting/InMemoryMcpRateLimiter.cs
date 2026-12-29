using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace Famick.HomeManagement.Mcp.RateLimiting;

/// <summary>
/// Counts in this process only, so behind several instances each allows the full rate.
/// </summary>
public sealed class InMemoryMcpRateLimiter : IMcpRateLimiter, IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter;

    public InMemoryMcpRateLimiter(IOptions<McpOptions> options)
    {
        var perMinute = Math.Max(1, options.Value.RequestsPerMinute);
        _limiter = PartitionedRateLimiter.Create<string, string>(credentialId =>
            RateLimitPartition.GetTokenBucketLimiter(credentialId, _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = perMinute,
                TokensPerPeriod = 1,
                ReplenishmentPeriod = TimeSpan.FromMinutes(1) / perMinute,
                QueueLimit = 0
            }));
    }

    public ValueTask<TimeSpan?> CheckAsync(string credentialId, CancellationToken cancellationToken = default)
    {
        using var lease = _limiter.AttemptAcquire(credentialId);
        if (lease.IsAcquired)
        {
            return ValueTask.FromResult<TimeSpan?>(null);
        }

        return ValueTask.FromResult<TimeSpan?>(
            lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter) ? retryAfter : TimeSpan.FromSeconds(1));
    }

    public void Dispose() => _limiter.Dispose();
}
