namespace Civiti.Domain.Constants;

/// <summary>
/// Limits of <c>POST /api/issues/draft-from-photos</c>. Clients send copies resized for this call
/// (about 1024 px, 100-250 KB each), so the size limits are far above normal use.
/// </summary>
public static class PhotoDraftLimits
{
    public const int MaxPhotoCount = 4;

    /// <summary>1 MiB per photo, after base64 decoding.</summary>
    public const int MaxPhotoBytes = 1024 * 1024;

    public const int MaxNoteLength = 500;

    /// <summary>The longest title the edit form of the website can save. Shorter than
    /// <see cref="IssueValidationLimits.MaxTitleLength"/>, so a drafted title can always be edited there.</summary>
    public const int MaxTitleLength = 150;

    /// <summary>
    /// 6 MiB for the whole body: four photos of the maximum size take about 5.6 million characters
    /// as base64, and the rest is room for the note and the JSON around it.
    /// </summary>
    public const int MaxRequestBytes = 6 * 1024 * 1024;
}
