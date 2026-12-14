using Civiti.Application.Responses.Admin;
using Civiti.Application.Responses.Authority;
using Civiti.Application.Responses.Issues;
using Civiti.Domain.Attributes;
using Civiti.Domain.Entities;

namespace Civiti.Mcp.Tools;

/// <summary>
/// What an admin agent sees of an issue under review: <see cref="AdminIssueDetailResponse"/>
/// minus the author's email and phone and the email of every admin in the history.
/// <para>
/// The web admin shows those to a human reviewer. Over MCP they would go to a third-party model
/// with every review, and no moderation decision needs them, so they are left out here rather
/// than trusted to the client. Every free-text field is wrapped in the untrusted-content envelope:
/// this is the content being moderated, so it is the most likely place for an injection attempt.
/// </para>
/// </summary>
public sealed class AdminIssueReview
{
    public Guid Id { get; init; }
    [Untrusted] public string Title { get; init; } = string.Empty;
    [Untrusted] public string Description { get; init; } = string.Empty;
    public IssueCategory Category { get; init; }
    public UrgencyLevel Urgency { get; init; }
    public IssueStatus Status { get; init; }
    [Untrusted] public string Address { get; init; } = string.Empty;
    [Untrusted] public string? District { get; init; }
    public double Latitude { get; init; }
    public double Longitude { get; init; }
    [Untrusted] public string? DesiredOutcome { get; init; }
    [Untrusted] public string? CommunityImpact { get; init; }
    public int EmailsSent { get; init; }
    public DateTime CreatedAt { get; init; }

    /// <summary>What a proposal records, and what a confirm checks has not changed since.</summary>
    public DateTime UpdatedAt { get; init; }

    [Untrusted] public string? AdminNotes { get; init; }
    [Untrusted] public string? RejectionReason { get; init; }
    public DateTime? ReviewedAt { get; init; }
    [Untrusted] public string? ReviewedBy { get; init; }

    public AdminIssueReviewAuthor Author { get; init; } = new();
    public List<AdminIssuePhotoResponse> Photos { get; init; } = [];

    /// <summary>The author's proof photos for a resolution. Requesting changes deletes them.</summary>
    public List<IssueResolutionPhotoResponse> ResolutionPhotos { get; init; } = [];

    public List<IssueAuthorityResponse> Authorities { get; init; } = [];
    public List<AdminIssueReviewHistoryEntry> History { get; init; } = [];

    /// <summary>
    /// True when this issue was approved before: what is in the queue is an edit of published
    /// content, and <see cref="ApprovedSnapshot"/> / <see cref="ChangedFields"/> show what changed.
    /// </summary>
    public bool IsReReview { get; init; }

    public ApprovedIssueSnapshotResponse? ApprovedSnapshot { get; init; }
    public List<string> ChangedFields { get; init; } = [];

    public static AdminIssueReview From(AdminIssueDetailResponse detail) => new()
    {
        Id = detail.Id,
        Title = detail.Title,
        Description = detail.Description,
        Category = detail.Category,
        Urgency = detail.Urgency,
        Status = detail.Status,
        Address = detail.Address,
        District = detail.District,
        Latitude = detail.Latitude,
        Longitude = detail.Longitude,
        DesiredOutcome = detail.DesiredOutcome,
        CommunityImpact = detail.CommunityImpact,
        EmailsSent = detail.EmailsSent,
        CreatedAt = detail.CreatedAt,
        UpdatedAt = detail.UpdatedAt,
        AdminNotes = detail.AdminNotes,
        RejectionReason = detail.RejectionReason,
        ReviewedAt = detail.ReviewedAt,
        ReviewedBy = detail.ReviewedBy,
        Author = new AdminIssueReviewAuthor
        {
            Name = detail.UserName,
            TotalIssues = detail.UserTotalIssues,
            ResolvedIssues = detail.UserResolvedIssues,
            Points = detail.UserPoints
        },
        Photos = detail.Photos,
        ResolutionPhotos = detail.ResolutionPhotos,
        Authorities = detail.Authorities,
        History = detail.AdminActions
            .Select(a => new AdminIssueReviewHistoryEntry
            {
                ActionType = a.ActionType,
                By = a.AdminName,
                Notes = a.Notes,
                PreviousStatus = a.PreviousStatus,
                NewStatus = a.NewStatus,
                CreatedAt = a.CreatedAt
            })
            .ToList(),
        IsReReview = detail.ApprovedSnapshot is not null,
        ApprovedSnapshot = detail.ApprovedSnapshot,
        ChangedFields = detail.ChangedFields
    };
}

public sealed class AdminIssueReviewAuthor
{
    [Untrusted] public string Name { get; init; } = string.Empty;
    public int TotalIssues { get; init; }
    public int ResolvedIssues { get; init; }
    public int Points { get; init; }
}

public sealed class AdminIssueReviewHistoryEntry
{
    public AdminActionType ActionType { get; init; }
    [Untrusted] public string By { get; init; } = string.Empty;
    [Untrusted] public string? Notes { get; init; }
    public string? PreviousStatus { get; init; }
    public string? NewStatus { get; init; }
    public DateTime CreatedAt { get; init; }
}
