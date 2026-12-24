using System.Threading.RateLimiting;

namespace AmrGrandPrix.API.Services;

/// <summary>
/// Caps how many emails anyone can trigger to one account's inbox (confirmation and password
/// reset), however many IP addresses they ask from; the per-IP limits can't stop that.
/// Counted in memory, so a restart resets it.
/// </summary>
public sealed class AccountEmailLimiter : IDisposable
{
    public const int EmailsPerWindow = 3;

    private readonly PartitionedRateLimiter<string> _limiter = PartitionedRateLimiter.Create<string, string>(userId =>
        RateLimitPartition.GetFixedWindowLimiter(userId, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = EmailsPerWindow,
            Window = TimeSpan.FromMinutes(15),
            QueueLimit = 0
        }));

    /// <summary>Counts one email to the user; false if they've had too many recently.</summary>
    public bool TryAcquire(string userId)
    {
        using var lease = _limiter.AttemptAcquire(userId);
        return lease.IsAcquired;
    }

    public void Dispose() => _limiter.Dispose();
}
