namespace Civiti.Application.Services;

/// <summary>
/// Counts photo drafts per user and day in the database, so the daily limit survives restarts and
/// holds across server instances.
/// </summary>
public interface IPhotoDraftUsageStore
{
    /// <summary>
    /// Counts one more draft for today (Romanian time). Returns false, and counts nothing, when the
    /// user already has <paramref name="dailyLimit"/> drafts today. Safe for parallel requests.
    /// </summary>
    Task<bool> TryCountAsync(Guid userProfileId, int dailyLimit, CancellationToken cancellationToken = default);
}
