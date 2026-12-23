namespace Civiti.Domain.Constants;

/// <summary>
/// Stable, machine-readable error codes returned alongside the human-readable message.
/// <para>
/// Needed wherever one HTTP status covers outcomes a client must react to differently —
/// the API's error messages are prose and must never be the discriminator.
/// </para>
/// </summary>
public static class ErrorCodes
{
    /// <summary>
    /// 409 — the issue's status does not permit owner edits (terminal or invalid status).
    /// The client should stop offering the edit action for this issue.
    /// </summary>
    public const string IssueNotEditable = "ISSUE_NOT_EDITABLE";

    /// <summary>
    /// 409 — the issue changed since the client loaded it (<c>expectedUpdatedAt</c> mismatch).
    /// The client should reload the issue and let the owner reapply their edits.
    /// </summary>
    public const string IssueEditConflict = "ISSUE_EDIT_CONFLICT";

    /// <summary>
    /// 409 — a concurrent request moved the issue out of the status this transition was
    /// validated against (a double-clicked "Rezolvă" is enough). Nothing was applied and
    /// nothing was awarded; the client should reload and decide again from the new status.
    /// </summary>
    public const string IssueStatusConflict = "ISSUE_STATUS_CONFLICT";

    /// <summary>
    /// A moderation decision made with <c>expectedUpdatedAt</c> found the issue changed since the
    /// reviewer read it (an owner edit, another admin's decision). Nothing was done; the reviewer
    /// should read the issue again before deciding.
    /// </summary>
    public const string IssueChangedSinceReview = "ISSUE_CHANGED_SINCE_REVIEW";

    /// <summary>
    /// The issue is not waiting for a moderation decision (approve and reject need Submitted or
    /// UnderReview), typically because another admin decided first.
    /// </summary>
    public const string IssueNotReviewable = "ISSUE_NOT_REVIEWABLE";

    /// <summary>
    /// 429 — too many photo draft requests in the last minute. Checked before the daily limit, so
    /// waiting a minute does not always help; the client should go on without a draft.
    /// </summary>
    public const string PhotoDraftRateLimited = "PHOTO_DRAFT_RATE_LIMITED";

    /// <summary>
    /// 429 — the user has used all photo drafts of the day (Romanian time). Retrying today is
    /// pointless; the client should go on without a draft.
    /// </summary>
    public const string PhotoDraftDailyLimit = "PHOTO_DRAFT_DAILY_LIMIT";
}
