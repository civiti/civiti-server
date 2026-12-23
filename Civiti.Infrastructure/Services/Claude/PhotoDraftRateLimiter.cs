using System.Threading.RateLimiting;

namespace Civiti.Infrastructure.Services.Claude;

/// <summary>
/// The per-minute limit of photo drafts. A type of its own so it cannot replace the
/// <see cref="PartitionedRateLimiter{TResource}"/> the text features resolve from the container, and
/// so drafts don't use up a user's text requests.
/// </summary>
public sealed class PhotoDraftRateLimiter(PartitionedRateLimiter<Guid> limiter) : IDisposable
{
    public bool TryAcquire(Guid userProfileId)
    {
        using RateLimitLease lease = limiter.AttemptAcquire(userProfileId);
        return lease.IsAcquired;
    }

    public void Dispose() => limiter.Dispose();
}
