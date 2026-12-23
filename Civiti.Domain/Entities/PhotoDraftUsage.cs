namespace Civiti.Domain.Entities;

/// <summary>
/// How many photo drafts a user asked the AI for on <see cref="Day"/>. One row per user, not per
/// day: the first draft of a new day starts the same row again, so no old rows build up.
/// <para>
/// A separate table rather than columns on <see cref="UserProfile"/>, for the reason given on
/// <see cref="McpAdminAccess"/>: a new column would break every profile query in the hosts that
/// start before the migration has run.
/// </para>
/// </summary>
public class PhotoDraftUsage
{
    public Guid UserProfileId { get; set; }

    /// <summary>The calendar day in Romania that <see cref="Count"/> belongs to.</summary>
    public DateOnly Day { get; set; }

    public int Count { get; set; }
}
