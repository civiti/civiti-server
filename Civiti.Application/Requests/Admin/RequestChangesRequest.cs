using System.ComponentModel.DataAnnotations;

namespace Civiti.Application.Requests.Admin;

/// <summary>
/// Request to ask the issue author for changes before approval
/// </summary>
public class RequestChangesRequest
{
    /// <summary>
    /// Description of the changes needed, shown to the issue author
    /// </summary>
    /// <example>Please add a more specific address and upload at least one photo of the issue.</example>
    [Required]
    [MaxLength(2000)]
    public string RequestedChanges { get; set; } = string.Empty;

    /// <summary>
    /// Optional: the issue's <c>updatedAt</c> as the reviewer read it. When set, the decision is
    /// made only if the issue is still exactly that version; otherwise nothing changes and the
    /// response carries code <c>ISSUE_CHANGED_SINCE_REVIEW</c>. An owner edit keeps an issue in
    /// the queue and only moves <c>updatedAt</c>, so without this a decision can land on content
    /// the reviewer never saw. The MCP confirm step always sends it.
    /// </summary>
    public DateTime? ExpectedUpdatedAt { get; set; }
}
