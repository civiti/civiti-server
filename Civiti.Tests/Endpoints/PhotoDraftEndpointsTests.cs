using System.Net;
using System.Text;
using Civiti.Api.Endpoints;
using Civiti.Application.Requests.Issues;
using Civiti.Application.Responses.Auth;
using Civiti.Application.Responses.Issues;
using Civiti.Application.Services;
using Civiti.Domain.Constants;
using Civiti.Domain.Entities;
using Civiti.Domain.Exceptions;
using Civiti.Tests.Helpers;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Civiti.Tests.Endpoints;

/// <summary>
/// POST /api/issues/draft-from-photos over real HTTP. The bodies are compared as text on purpose: the
/// mobile app is written against them.
/// </summary>
public class PhotoDraftEndpointsTests
{
    private const string Url = "/api/issues/draft-from-photos";
    private const string OnePhoto = """{"photos":[{"mediaType":"image/jpeg","data":"/9j/4A=="}]}""";

    private static readonly Guid ProfileId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private readonly Mock<IPhotoDraftService> _drafts = new();
    private readonly Mock<IUserService> _users = new();
    private DraftFromPhotosRequest? _received;

    public PhotoDraftEndpointsTests()
    {
        _users.Setup(u => u.GetUserIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(ProfileId);
        _users.Setup(u => u.GetUserProfileAsync("ana")).ReturnsAsync(new UserProfileResponse { Id = ProfileId });
        _users.Setup(u => u.GetUserProfileAsync("deleted")).ThrowsAsync(new AccountDeletedException());
        Answer(PhotoDraftResult.From(new PhotoDraftResponse { IsCivicIssue = true }));
    }

    private void Answer(PhotoDraftResult result) =>
        _drafts.Setup(d => d.CreateDraftAsync(It.IsAny<DraftFromPhotosRequest>(), ProfileId, It.IsAny<CancellationToken>()))
            .Callback((DraftFromPhotosRequest request, Guid _, CancellationToken _) => _received = request)
            .ReturnsAsync(result);

    private Task<EndpointTestHost> StartAsync(string environment = "Production") => EndpointTestHost.StartAsync(
        services =>
        {
            services.AddSingleton(_drafts.Object);
            services.AddSingleton(_users.Object);
        },
        app => app.MapPhotoDraftEndpoints(),
        environment);

    private static HttpRequestMessage Post(HttpContent content, string? user = "ana")
    {
        HttpRequestMessage request = new(HttpMethod.Post, Url) { Content = content };
        if (user is not null)
        {
            request.Headers.Add(EndpointTestHost.UserHeader, user);
        }
        return request;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(string body, string? user = "ana")
    {
        await using EndpointTestHost host = await StartAsync();
        using HttpResponseMessage response = await host.Client.SendAsync(Post(Json(body), user));
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Draft_IsWrittenWithEveryFieldInCamelCase()
    {
        Answer(PhotoDraftResult.From(new PhotoDraftResponse
        {
            IsCivicIssue = true,
            ProblemType = IssueProblemType.IllegalParking,
            Category = IssueCategory.PublicServices,
            Urgency = UrgencyLevel.Medium,
            Title = "Titlu",
            Description = "Descriere lungă",
            DesiredOutcome = null,
            CommunityImpact = "Impact",
            Confidence = new PhotoDraftConfidence { Category = DraftConfidence.High, Title = DraftConfidence.Medium },
            Privacy = new PhotoDraftPrivacy { LicensePlatesVisible = true, PhotoIndexes = [0, 2] }
        }));

        var (status, body) = await SendAsync(OnePhoto);

        status.Should().Be(HttpStatusCode.OK);
        body.Should().Be(
            """
            {"isCivicIssue":true,"problemType":"illegalParking","category":"publicServices","urgency":"medium",
            "title":"Titlu","description":"Descriere lungă","desiredOutcome":null,"communityImpact":"Impact",
            "confidence":{"category":"high","urgency":"low","title":"medium","description":"low","desiredOutcome":"low","communityImpact":"low"},
            "privacy":{"facesVisible":false,"licensePlatesVisible":true,"photoIndexes":[0,2]},"usedFallback":false,"warning":null}
            """.ReplaceLineEndings(""));
    }

    [Fact]
    public async Task Fallback_Is200WithEveryFieldPresentAndEmpty()
    {
        Answer(PhotoDraftResult.From(new PhotoDraftResponse { UsedFallback = true, Warning = "Scrie tu." }));

        var (status, body) = await SendAsync(OnePhoto);

        status.Should().Be(HttpStatusCode.OK);
        body.Should().Be(
            """
            {"isCivicIssue":null,"problemType":null,"category":null,"urgency":null,
            "title":null,"description":null,"desiredOutcome":null,"communityImpact":null,
            "confidence":{"category":"low","urgency":"low","title":"low","description":"low","desiredOutcome":"low","communityImpact":"low"},
            "privacy":{"facesVisible":false,"licensePlatesVisible":false,"photoIndexes":[]},"usedFallback":true,"warning":"Scrie tu."}
            """.ReplaceLineEndings(""));
    }

    [Theory]
    [InlineData(PhotoDraftLimit.PerMinute, """{"error":"Too many photo drafts in the last minute","code":"PHOTO_DRAFT_RATE_LIMITED"}""")]
    [InlineData(PhotoDraftLimit.PerDay, """{"error":"The daily number of photo drafts is used up","code":"PHOTO_DRAFT_DAILY_LIMIT"}""")]
    public async Task ReachedLimit_Is429WithACode(PhotoDraftLimit limit, string expected)
    {
        Answer(PhotoDraftResult.Limited(limit));

        (await SendAsync(OnePhoto)).Should().Be((HttpStatusCode.TooManyRequests, expected));
    }

    [Fact]
    public async Task Request_ReachesTheServiceDecoded()
    {
        await SendAsync("""{"photos":[{"mediaType":"image/jpeg","data":"/9j/4A=="}],"note":"Groapă","address":"Strada X"}""");

        _received!.Photos.Should().ContainSingle();
        _received.Photos![0].Data.Should().Equal(TestPhotos.JpegHeader);
        _received.Note.Should().Be("Groapă");
    }

    [Theory]
    [InlineData("""{"photos":[]}""", """{"error":"At least one photo is required"}""")]
    [InlineData("""{}""", """{"error":"At least one photo is required"}""")]
    [InlineData("""{"photos":[null]}""", """{"error":"Photo 1 is empty"}""")]
    [InlineData("""{"photos":[{"mediaType":"image/png","data":"/9j/4A=="}]}""", """{"error":"Photo 1 does not contain the image type it declares"}""")]
    [InlineData("""{"photos":[{"mediaType":"image/jpeg","data":"data:image/jpeg;base64,/9j/4A=="}]}""", """{"error":"The body must be valid JSON, with the data of each photo as plain base64"}""")]
    [InlineData("""{"photos":[{"url":"https://example.com/a.jpg"}]}""", """{"error":"Photo 1 is empty"}""")]
    [InlineData("""{"photos":""", """{"error":"The body must be valid JSON, with the data of each photo as plain base64"}""")]
    [InlineData("null", """{"error":"The body must be valid JSON, with the data of each photo as plain base64"}""")]
    public async Task WrongRequest_Is400WithAnError(string body, string expected)
    {
        (await SendAsync(body)).Should().Be((HttpStatusCode.BadRequest, expected));

        _drafts.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OtherContentTypes_Are415()
    {
        await using EndpointTestHost host = await StartAsync();

        using HttpResponseMessage form = await host.Client.SendAsync(Post(new MultipartFormDataContent { { new ByteArrayContent([1]), "photo" } }));
        using HttpResponseMessage untyped = await host.Client.SendAsync(Post(new ByteArrayContent([1])));

        form.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        untyped.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    // Development is included because bad requests are thrown there and would end up as a 500.
    [Theory]
    [InlineData("Production", false)]
    [InlineData("Production", true)]
    [InlineData("Development", false)]
    [InlineData("Development", true)]
    public async Task BodyOverTheLimit_Is413WithAnError(string environment, bool chunked)
    {
        await using EndpointTestHost host = await StartAsync(environment);
        HttpRequestMessage request = Post(new ByteArrayContent(Encoding.ASCII.GetBytes(
            "{\"note\":\"" + new string('a', PhotoDraftLimits.MaxRequestBytes) + "\"}"))
        {
            Headers = { ContentType = new("application/json") }
        });
        request.Headers.TransferEncodingChunked = chunked;
        // Lets the server refuse a declared length before the body is sent, so the answer cannot be
        // lost to a connection that closes while the client is still writing.
        request.Headers.ExpectContinue = !chunked;

        using HttpResponseMessage response = await host.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await response.Content.ReadAsStringAsync()).Should().Be("""{"error":"The request is larger than 6 MB"}""");
        _drafts.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task FourPhotosOfTheMaximumSize_AreAccepted()
    {
        var photo = Convert.ToBase64String(TestPhotos.Jpeg(PhotoDraftLimits.MaxPhotoBytes).Data!);
        var photos = string.Join(',', Enumerable.Repeat($$"""{"mediaType":"image/jpeg","data":"{{photo}}"}""", 4));

        var (status, _) = await SendAsync($$"""{"photos":[{{photos}}],"note":"{{new string('ă', 500)}}"}""");

        status.Should().Be(HttpStatusCode.OK);
        _received!.Photos.Should().HaveCount(4);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("without-profile")]
    public async Task CallerWithoutLoginOrProfile_Is401(string? user)
    {
        (await SendAsync(OnePhoto, user)).Status.Should().Be(HttpStatusCode.Unauthorized);

        _drafts.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DeletedAccount_Is403()
    {
        var (status, body) = await SendAsync(OnePhoto, "deleted");

        status.Should().Be(HttpStatusCode.Forbidden);
        body.Should().Contain("\"title\":\"Account Deleted\"").And.Contain("\"status\":403");
        _drafts.VerifyNoOtherCalls();
    }
}
