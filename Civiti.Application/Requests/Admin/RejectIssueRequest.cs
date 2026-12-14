using System.ComponentModel.DataAnnotations;

namespace Civiti.Application.Requests.Admin;

/// <summary>
/// Request to reject a submitted issue
/// </summary>
public class RejectIssueRequest
{
    /// <summary>
    /// Reason for rejection, shown to the issue author
    /// </summary>
    /// <example>Duplicate of existing issue #123. Please support the existing campaign instead.</example>
    [Required]
    [MaxLength(2000)]
    public string Reason { get; set; } = string.Empty;

    /// <summary>
    /// Internal admin notes not shown to the user
    /// </summary>
    [MaxLength(2000)]
    public string? InternalNotes { get; set; }

    /// <summary>
    /// Optional: the issue's <c>updatedAt</c> as the reviewer read it. When set, the decision is
    /// made only if the issue is still exactly that version; otherwise nothing changes and the
    /// response carries code <c>ISSUE_CHANGED_SINCE_REVIEW</c>. An owner edit keeps an issue in
    /// the queue and only moves <c>updatedAt</c>, so without this a decision can land on content
    /// the reviewer never saw. The MCP confirm step always sends it.
    /// </summary>
    public DateTime? ExpectedUpdatedAt { get; set; }
}
