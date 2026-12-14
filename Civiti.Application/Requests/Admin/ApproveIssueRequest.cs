using System.ComponentModel.DataAnnotations;

namespace Civiti.Application.Requests.Admin;

/// <summary>
/// Request to approve a submitted issue for public visibility
/// </summary>
public class ApproveIssueRequest
{
    /// <summary>
    /// Optional admin notes about the approval decision
    /// </summary>
    /// <example>Issue verified and approved for public visibility.</example>
    [MaxLength(2000)]
    public string? AdminNotes { get; set; }

    /// <summary>
    /// Optional: the issue's <c>updatedAt</c> as the reviewer read it. When set, the decision is
    /// made only if the issue is still exactly that version; otherwise nothing changes and the
    /// response carries code <c>ISSUE_CHANGED_SINCE_REVIEW</c>. An owner edit keeps an issue in
    /// the queue and only moves <c>updatedAt</c>, so without this a decision can land on content
    /// the reviewer never saw. The MCP confirm step always sends it.
    /// </summary>
    public DateTime? ExpectedUpdatedAt { get; set; }
}
