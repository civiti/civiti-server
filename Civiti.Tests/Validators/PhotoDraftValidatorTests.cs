using Civiti.Application.Requests.Issues;
using Civiti.Domain.Constants;
using Civiti.Tests.Helpers;
using FluentAssertions;
using Xunit;

namespace Civiti.Tests.Validators;

public class PhotoDraftValidatorTests
{
    private static string? ErrorFor(params DraftPhoto?[] photos) =>
        PhotoDraftValidator.FindError(new DraftFromPhotosRequest { Photos = [.. photos.Select(p => p!)] });

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void FindError_AcceptsOneToFourPhotos(int count) =>
        PhotoDraftValidator.FindError(TestPhotos.Request(count)).Should().BeNull();

    [Fact]
    public void FindError_RefusesNoPhotos()
    {
        PhotoDraftValidator.FindError(new DraftFromPhotosRequest()).Should().Be("At least one photo is required");
        PhotoDraftValidator.FindError(new DraftFromPhotosRequest { Photos = [] }).Should().Be("At least one photo is required");
    }

    [Fact]
    public void DraftPhotoList_RefusesAFifthPhoto()
    {
        Action fifth = () => TestPhotos.Request(5);

        fifth.Should().Throw<TooManyPhotosException>().WithMessage("At most 4 photos are allowed");
    }

    [Fact]
    public void FindError_AcceptsEachImageType()
    {
        ErrorFor(TestPhotos.Photo("image/jpeg", TestPhotos.JpegHeader)).Should().BeNull();
        ErrorFor(TestPhotos.Photo("image/png", TestPhotos.PngHeader)).Should().BeNull();
        ErrorFor(TestPhotos.Photo("image/webp", TestPhotos.WebpHeader)).Should().BeNull();
        ErrorFor(TestPhotos.Photo("IMAGE/JPEG", TestPhotos.JpegHeader)).Should().BeNull();
    }

    [Theory]
    [InlineData("image/heic")]
    [InlineData("image/gif")]
    [InlineData("image/svg+xml")]
    [InlineData("")]
    [InlineData(null)]
    public void FindError_RefusesOtherMediaTypes(string? mediaType) =>
        ErrorFor(new DraftPhoto { MediaType = mediaType, Data = TestPhotos.JpegHeader })
            .Should().Be("Photo 1 must be image/jpeg, image/png or image/webp");

    [Fact]
    public void FindError_RefusesContentThatIsNotTheDeclaredType()
    {
        const string mismatch = "Photo 1 does not contain the image type it declares";

        ErrorFor(TestPhotos.Photo("image/png", TestPhotos.JpegHeader)).Should().Be(mismatch);
        ErrorFor(TestPhotos.Photo("image/jpeg", "<html></html>"u8.ToArray())).Should().Be(mismatch);
        // A RIFF file that is not WebP, and one cut off before its type.
        ErrorFor(TestPhotos.Photo("image/webp", [.. "RIFF"u8, 0, 0, 0, 0, .. "WAVE"u8])).Should().Be(mismatch);
        ErrorFor(new DraftPhoto { MediaType = "image/webp", Data = "RIFF"u8.ToArray() }).Should().Be(mismatch);
    }

    [Fact]
    public void FindError_NamesThePhotoThatIsWrong()
    {
        ErrorFor(TestPhotos.Jpeg(), null).Should().Be("Photo 2 is empty");
        ErrorFor(TestPhotos.Jpeg(), new DraftPhoto { MediaType = "image/jpeg", Data = [] }).Should().Be("Photo 2 is empty");
        ErrorFor(TestPhotos.Jpeg(), TestPhotos.Jpeg(PhotoDraftLimits.MaxPhotoBytes + 1)).Should().Be("Photo 2 is larger than 1 MB");
        ErrorFor(TestPhotos.Jpeg(PhotoDraftLimits.MaxPhotoBytes)).Should().BeNull();
    }

    [Fact]
    public void FindError_LimitsTheNote()
    {
        PhotoDraftValidator.FindError(TestPhotos.Request(note: new string('a', 500))).Should().BeNull();
        PhotoDraftValidator.FindError(TestPhotos.Request(note: new string('a', 501)))
            .Should().Be("The note must not exceed 500 characters");
    }

    [Fact]
    public void MaxRequestBytes_HasRoomForFourPhotosOfTheMaximumSize()
    {
        var base64Length = (PhotoDraftLimits.MaxPhotoBytes + 2) / 3 * 4;

        (PhotoDraftLimits.MaxPhotoCount * base64Length + 100_000).Should().BeLessThan(PhotoDraftLimits.MaxRequestBytes);
    }
}
