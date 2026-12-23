using Civiti.Application.Requests.Issues;
using Civiti.Application.Responses.Issues;

namespace Civiti.Application.Services;

/// <summary>
/// Drafts a report from the user's photos with Claude.
/// </summary>
public interface IPhotoDraftService
{
    /// <summary>
    /// Call this once per request, before the photos are read. Null means go on: one of the user's
    /// drafts of this minute is taken, whatever happens to the request afterwards. Anything else is the
    /// final answer: the user is over the limit per minute, or photo drafts are switched off.
    /// </summary>
    PhotoDraftResult? CheckBeforeReading(Guid userProfileId);

    /// <summary>
    /// Drafts a report from photos already checked by <see cref="PhotoDraftValidator"/>, after
    /// <see cref="CheckBeforeReading"/> returned null. Never throws for an AI problem: the draft then
    /// has empty fields and <c>UsedFallback</c> set, so the user can go on by hand.
    /// </summary>
    Task<PhotoDraftResult> CreateDraftAsync(
        DraftFromPhotosRequest request, Guid userProfileId, CancellationToken cancellationToken = default);
}

/// <summary>Either a draft, or the limit that stopped the request.</summary>
public sealed record PhotoDraftResult(PhotoDraftResponse? Draft, PhotoDraftLimit? LimitReached)
{
    public static PhotoDraftResult From(PhotoDraftResponse draft) => new(draft, null);

    public static PhotoDraftResult Limited(PhotoDraftLimit limit) => new(null, limit);
}

public enum PhotoDraftLimit
{
    PerMinute,
    PerDay
}
