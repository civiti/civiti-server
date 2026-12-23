using Civiti.Application.Requests.Issues;

namespace Civiti.Tests.Helpers;

/// <summary>Byte arrays that start like the image type they claim to be.</summary>
public static class TestPhotos
{
    public static readonly byte[] JpegHeader = [0xFF, 0xD8, 0xFF, 0xE0];
    public static readonly byte[] PngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    public static readonly byte[] WebpHeader = [.. "RIFF"u8, 0x10, 0x00, 0x00, 0x00, .. "WEBP"u8];

    public static DraftPhoto Jpeg(int size = 16) => Photo("image/jpeg", JpegHeader, size);

    public static DraftPhoto Photo(string mediaType, byte[] header, int size = 16)
    {
        var data = new byte[Math.Max(size, header.Length)];
        header.CopyTo(data, 0);
        return new DraftPhoto { MediaType = mediaType, Data = data };
    }

    public static DraftFromPhotosRequest Request(int photoCount = 1, string? note = null) => new()
    {
        Photos = Enumerable.Range(0, photoCount).Select(_ => Jpeg()).ToList(),
        Note = note
    };
}
