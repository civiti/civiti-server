using Civiti.Domain.Entities;

namespace Civiti.Application.Responses.Issues;

/// <summary>
/// A report drafted from photos, for the user to check and change. Any field can be null: the AI was
/// not sure, the value broke a rule, or there is no draft at all (<see cref="UsedFallback"/>).
/// </summary>
public class PhotoDraftResponse
{
    /// <summary>
    /// Whether the photos seem to show a problem in public space. False is a reason to ask the user,
    /// not to stop them. Null when there is no draft.
    /// </summary>
    public bool? IsCivicIssue { get; set; }

    /// <summary>
    /// What is wrong. Pass it on to GET /api/authorities/suggested.
    /// </summary>
    public IssueProblemType? ProblemType { get; set; }

    /// <summary>
    /// Suggested category. It follows from <see cref="ProblemType"/>, except for Other.
    /// </summary>
    public IssueCategory? Category { get; set; }

    /// <summary>
    /// Suggested urgency, never Unspecified
    /// </summary>
    public UrgencyLevel? Urgency { get; set; }

    /// <summary>
    /// Suggested title (at most 150 characters)
    /// </summary>
    public string? Title { get; set; }

    /// <summary>
    /// Suggested description (10 to 2000 characters)
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// What the authority is asked to do (at most 1000 characters)
    /// </summary>
    public string? DesiredOutcome { get; set; }

    /// <summary>
    /// How the problem may affect people (at most 1000 characters)
    /// </summary>
    public string? CommunityImpact { get; set; }

    /// <summary>
    /// How sure the AI is of each field. Always present; Low for a field that is null.
    /// </summary>
    public PhotoDraftConfidence Confidence { get; set; } = new();

    /// <summary>
    /// What the AI noticed in the photos that identifies people. A help, not a guarantee.
    /// </summary>
    public PhotoDraftPrivacy Privacy { get; set; } = new();

    /// <summary>
    /// True when there is no draft (AI switched off, too slow, or no usable answer) and the user
    /// writes the report by hand
    /// </summary>
    public bool UsedFallback { get; set; }

    /// <summary>
    /// Message for the user, in Romanian, when <see cref="UsedFallback"/> is true
    /// </summary>
    public string? Warning { get; set; }
}

/// <summary>
/// How sure the AI is, per field
/// </summary>
public class PhotoDraftConfidence
{
    public DraftConfidence ProblemType { get; set; }

    /// <summary>
    /// The same as <see cref="ProblemType"/> when the category follows from it
    /// </summary>
    public DraftConfidence Category { get; set; }

    public DraftConfidence Urgency { get; set; }
    public DraftConfidence Title { get; set; }
    public DraftConfidence Description { get; set; }
    public DraftConfidence DesiredOutcome { get; set; }
    public DraftConfidence CommunityImpact { get; set; }
}

/// <summary>
/// Words rather than percentages, which would look more exact than they are
/// </summary>
public enum DraftConfidence
{
    Low,
    Medium,
    High
}

/// <summary>
/// People and vehicles that can be identified in the photos
/// </summary>
public class PhotoDraftPrivacy
{
    /// <summary>
    /// A face can be recognized in at least one photo
    /// </summary>
    public bool FacesVisible { get; set; }

    /// <summary>
    /// A number plate can be read in at least one photo
    /// </summary>
    public bool LicensePlatesVisible { get; set; }

    /// <summary>
    /// Positions in the request's photos array, starting at 0, where a face or a plate is visible
    /// </summary>
    public List<int> PhotoIndexes { get; set; } = [];
}
