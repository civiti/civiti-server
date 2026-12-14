namespace Civiti.Application.Responses.Admin;

public class IssueActionResponse
{
    public bool Success { get; set; }
    public string? Message { get; set; }
    public Guid? IssueId { get; set; }
    public string? NewStatus { get; set; }
    public DateTime? UpdatedAt { get; set; }

    /// <summary>
    /// A stable code for refusals a client must tell apart: <c>ISSUE_NOT_REVIEWABLE</c> or
    /// <c>ISSUE_CHANGED_SINCE_REVIEW</c>. Null on success and on other failures.
    /// </summary>
    public string? Code { get; set; }
}