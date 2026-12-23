namespace Civiti.Application.Requests.Issues;

/// <summary>
/// Request model for drafting a report from photos. Carries no address, district or coordinates:
/// the user confirms the place separately, and it must not reach the AI provider.
/// </summary>
public class DraftFromPhotosRequest
{
    /// <summary>
    /// 1 to 4 photos, in the order the user sees them. Small copies are enough, about 1024 px on the long side.
    /// </summary>
    public List<DraftPhoto>? Photos { get; set; }

    /// <summary>
    /// Optional short note from the user about the problem (at most 500 characters)
    /// </summary>
    /// <example>E aici de câteva luni și ocolesc toți pe carosabil.</example>
    public string? Note { get; set; }
}

/// <summary>
/// One photo, sent inline
/// </summary>
public class DraftPhoto
{
    /// <summary>
    /// image/jpeg, image/png or image/webp. Must match the content.
    /// </summary>
    /// <example>image/jpeg</example>
    public string? MediaType { get; set; }

    /// <summary>
    /// The image as plain base64, without a "data:" prefix. At most 1 MiB after decoding.
    /// </summary>
    public byte[]? Data { get; set; }
}
