using Civiti.Domain.Entities;

namespace Civiti.Domain.Policies;

/// <summary>
/// Which issues an admin can approve or reject. One definition, used by the moderation service
/// that enforces it and by anything that previews a decision before it is made (the MCP
/// <c>propose_*</c> tools), so the preview can't promise what the service would refuse.
/// </summary>
public static class IssueReviewPolicy
{
    /// <summary>
    /// Waiting for a moderation decision: newly submitted, resubmitted after an edit, or sent back
    /// with requested changes. Requesting changes is not limited to these: it can also pull a
    /// published issue back into review.
    /// </summary>
    public static bool IsAwaitingReview(IssueStatus status) =>
        status is IssueStatus.Submitted or IssueStatus.UnderReview;
}
