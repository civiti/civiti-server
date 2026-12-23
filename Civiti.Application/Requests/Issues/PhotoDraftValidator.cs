using Civiti.Domain.Constants;

namespace Civiti.Application.Requests.Issues;

/// <summary>
/// Checks a <see cref="DraftFromPhotosRequest"/>. Not DataAnnotations, because the endpoint reads its
/// body by hand (it answers for its own size limit) and the image checks need the bytes.
/// </summary>
public static class PhotoDraftValidator
{
    /// <summary>Returns what is wrong with the request, or null when it can be used.</summary>
    public static string? FindError(DraftFromPhotosRequest request)
    {
        if (request.Photos is not { Count: > 0 } photos)
        {
            return "At least one photo is required";
        }

        if (photos.Count > PhotoDraftLimits.MaxPhotoCount)
        {
            return $"At most {PhotoDraftLimits.MaxPhotoCount} photos are allowed";
        }

        if (request.Note?.Length > PhotoDraftLimits.MaxNoteLength)
        {
            return $"The note must not exceed {PhotoDraftLimits.MaxNoteLength} characters";
        }

        for (var i = 0; i < photos.Count; i++)
        {
            // The list can hold null when the client sends one.
            DraftPhoto? photo = photos[i];
            if (photo?.Data is not { Length: > 0 } data)
            {
                return $"Photo {i + 1} is empty";
            }

            if (data.Length > PhotoDraftLimits.MaxPhotoBytes)
            {
                return $"Photo {i + 1} is larger than 1 MB";
            }

            if (!IsSupported(photo.MediaType))
            {
                return $"Photo {i + 1} must be image/jpeg, image/png or image/webp";
            }

            if (DetectMediaType(data) != photo.MediaType!.ToLowerInvariant())
            {
                return $"Photo {i + 1} does not contain the image type it declares";
            }
        }

        return null;
    }

    private static bool IsSupported(string? mediaType) =>
        mediaType?.ToLowerInvariant() is "image/jpeg" or "image/png" or "image/webp";

    /// <summary>Reads the type from the first bytes. Null for anything but JPEG, PNG and WebP.</summary>
    private static string? DetectMediaType(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
        {
            return "image/jpeg";
        }

        if (data.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            return "image/png";
        }

        // RIFF, four bytes of length, then WEBP.
        return data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8)
            ? "image/webp"
            : null;
    }
}
