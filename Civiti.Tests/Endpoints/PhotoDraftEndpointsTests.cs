using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Civiti.Api.Endpoints;
using Civiti.Application.Requests.Issues;
using Civiti.Application.Responses.Auth;
using Civiti.Application.Responses.Issues;
using Civiti.Application.Services;
using Civiti.Domain.Constants;
using Civiti.Domain.Entities;
using Civiti.Domain.Exceptions;
using Civiti.Infrastructure.Configuration;
using Civiti.Infrastructure.Services.Claude;
using Civiti.Tests.Helpers;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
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
        _users.Setup(u => u.GetUserIdAsync("without-profile", It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)null);
        _users.Setup(u => u.GetUserIdAsync("deleted", It.IsAny<CancellationToken>())).ThrowsAsync(new AccountDeletedException());
        Answer(PhotoDraftResult.From(new PhotoDraftResponse { IsCivicIssue = true }));
    }

    private void Answer(PhotoDraftResult result) =>
        _drafts.Setup(d => d.CreateDraftAsync(It.IsAny<DraftFromPhotosRequest>(), ProfileId, It.IsAny<CancellationToken>()))
            .Callback((DraftFromPhotosRequest request, Guid _, CancellationToken _) => _received = request)
            .ReturnsAsync(result);

    private Task<EndpointTestHost> StartAsync(string environment = "Production", IPhotoDraftService? drafts = null) => EndpointTestHost.StartAsync(
        services =>
        {
            services.AddSingleton(drafts ?? _drafts.Object);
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

    /// <summary>The real service with a fake provider, for what the endpoint and the limits do together.</summary>
    private static ClaudePhotoDraftService RealService(FakeAnthropicHandler provider, int perMinute) =>
        new(NullLogger<ClaudePhotoDraftService>.Instance,
            new ClaudeConfiguration { ApiKey = "sk-test", PhotoDraftRateLimitPerMinute = perMinute },
            new PhotoDraftRateLimiter(PartitionedRateLimiter.Create<Guid, Guid>(id =>
                RateLimitPartition.GetSlidingWindowLimiter(id, _ => new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = perMinute,
                    Window = TimeSpan.FromHours(1),
                    SegmentsPerWindow = 6
                }))),
            Mock.Of<IPhotoDraftUsageStore>(u => u.TryCountAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<CancellationToken>()) == Task.FromResult(true)),
            provider.CreateClient());

    private void VerifyNoDraftWasMade() =>
        _drafts.Verify(d => d.CreateDraftAsync(It.IsAny<DraftFromPhotosRequest>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);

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
            Confidence = new PhotoDraftConfidence { ProblemType = DraftConfidence.High, Category = DraftConfidence.High, Title = DraftConfidence.Medium },
            Privacy = new PhotoDraftPrivacy { LicensePlatesVisible = true, PhotoIndexes = [0, 2] }
        }));

        var (status, body) = await SendAsync(OnePhoto);

        status.Should().Be(HttpStatusCode.OK);
        body.Should().Be(
            """
            {"isCivicIssue":true,"problemType":"illegalParking","category":"publicServices","urgency":"medium",
            "title":"Titlu","description":"Descriere lungă","desiredOutcome":null,"communityImpact":"Impact",
            "confidence":{"problemType":"high","category":"high","urgency":"low","title":"medium","description":"low","desiredOutcome":"low","communityImpact":"low"},
            "privacy":{"facesVisible":false,"licensePlatesVisible":true,"photoIndexes":[0,2]},"usedFallback":false,"warning":null}
            """.ReplaceLineEndings(""));
    }

    public static TheoryData<IssueCategory, UrgencyLevel> EveryCategoryAndUrgencyOfADraft()
    {
        TheoryData<IssueCategory, UrgencyLevel> data = [];
        foreach (IssueCategory category in Enum.GetValues<IssueCategory>())
        {
            foreach (UrgencyLevel urgency in Enum.GetValues<UrgencyLevel>().Except([UrgencyLevel.Unspecified]))
            {
                data.Add(category, urgency);
            }
        }
        return data;
    }

    /// <summary>The app copies these two values from the draft into the new issue as they are.</summary>
    [Theory]
    [MemberData(nameof(EveryCategoryAndUrgencyOfADraft))]
    public async Task CategoryAndUrgency_AreAcceptedUnchangedByCreateIssue(IssueCategory category, UrgencyLevel urgency)
    {
        Answer(PhotoDraftResult.From(new PhotoDraftResponse { Category = category, Urgency = urgency }));
        CreateIssueRequest? created = null;
        Mock<IIssueService> issues = new();
        issues.Setup(i => i.CreateIssueAsync(It.IsAny<CreateIssueRequest>(), "ana"))
            .Callback((CreateIssueRequest request, string _) => created = request)
            .ReturnsAsync(new CreateIssueResponse());
        await using EndpointTestHost host = await EndpointTestHost.StartAsync(
            services =>
            {
                services.AddSingleton(_drafts.Object);
                services.AddSingleton(_users.Object);
                services.AddSingleton(issues.Object);
                services.AddSingleton(Mock.Of<IClaudeEnhancementService>());
                services.AddSingleton(Mock.Of<IPosterService>());
            },
            app =>
            {
                app.MapPhotoDraftEndpoints();
                app.MapIssueEndpoints();
            });

        using HttpResponseMessage drafted = await host.Client.SendAsync(Post(Json(OnePhoto)));
        JsonNode draft = JsonNode.Parse(await drafted.Content.ReadAsStringAsync())!;
        JsonObject issue = new()
        {
            ["title"] = "Titlu",
            ["description"] = "Descriere lungă",
            ["category"] = draft["category"]!.DeepClone(),
            ["urgency"] = draft["urgency"]!.DeepClone(),
            ["address"] = "Strada X",
            ["district"] = "Sector 1",
            ["latitude"] = 44.4,
            ["longitude"] = 26.1
        };
        HttpRequestMessage create = new(HttpMethod.Post, "/api/issues") { Content = Json(issue.ToJsonString()) };
        create.Headers.Add(EndpointTestHost.UserHeader, "ana");
        using HttpResponseMessage response = await host.Client.SendAsync(create);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        (created!.Category, created.Urgency).Should().Be((category, urgency));
        // The rules of the request, which the API checks before the endpoint runs and this host does not.
        Validator.TryValidateObject(created, new ValidationContext(created), null, validateAllProperties: true).Should().BeTrue();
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
            "confidence":{"problemType":"low","category":"low","urgency":"low","title":"low","description":"low","desiredOutcome":"low","communityImpact":"low"},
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
    public async Task ReachedLimitPerMinute_IsAnsweredWithoutReadingTheBody()
    {
        _drafts.Setup(d => d.CheckBeforeReading(ProfileId)).Returns(PhotoDraftResult.Limited(PhotoDraftLimit.PerMinute));
        await using EndpointTestHost host = await StartAsync();
        // The client sends this body only when the server starts to read it.
        UnreadContent body = new();
        HttpRequestMessage request = Post(body);
        request.Headers.ExpectContinue = true;

        using HttpResponseMessage response = await host.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        body.WasRead.Should().BeFalse();
        VerifyNoDraftWasMade();
    }

    private sealed class UnreadContent : ByteArrayContent
    {
        public UnreadContent() : base([]) => Headers.ContentType = new("application/json");

        public bool WasRead { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            WasRead = true;
            return base.SerializeToStreamAsync(stream, context);
        }

        protected override bool TryComputeLength(out long length)
        {
            // HttpClient sends very small bodies even after an early answer.
            length = PhotoDraftLimits.MaxPhotoBytes;
            return true;
        }
    }

    [Fact]
    public async Task RefusedBodies_CountTowardTheMinute_AndALargePhotoStillGetsTheAnswer()
    {
        FakeAnthropicHandler provider = new("end_turn", "{}");
        await using EndpointTestHost host = await StartAsync(drafts: RealService(provider, perMinute: 3));
        List<HttpStatusCode> refused = [];
        foreach (var body in new[] { "{}", "not json", """{"photos":[{},{},{},{},{}]}""" })
        {
            using HttpResponseMessage response = await host.Client.SendAsync(Post(Json(body)));
            refused.Add(response.StatusCode);
        }

        // Several MB that the server never reads must not turn into a broken connection.
        var photo = Convert.ToBase64String(TestPhotos.Jpeg(PhotoDraftLimits.MaxPhotoBytes).Data!);
        var photos = string.Join(',', Enumerable.Repeat($$"""{"mediaType":"image/jpeg","data":"{{photo}}"}""", 4));
        using HttpResponseMessage fourth = await host.Client.SendAsync(Post(Json($$"""{"photos":[{{photos}}]}""")));

        refused.Should().AllBeEquivalentTo(HttpStatusCode.BadRequest);
        fourth.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await fourth.Content.ReadAsStringAsync()).Should().Contain(ErrorCodes.PhotoDraftRateLimited);
        provider.RequestBodies.Should().BeEmpty();
    }

    [Fact]
    public async Task ADraft_UsesOneRequestOfTheMinute()
    {
        FakeAnthropicHandler provider = new("end_turn", """{"isCivicIssue":true}""");
        await using EndpointTestHost host = await StartAsync(drafts: RealService(provider, perMinute: 2));
        List<HttpStatusCode> statuses = [];
        for (var i = 0; i < 3; i++)
        {
            using HttpResponseMessage response = await host.Client.SendAsync(Post(Json(OnePhoto)));
            statuses.Add(response.StatusCode);
        }

        statuses.Should().Equal(HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData(OnePhoto)]
    [InlineData("not json")]
    public async Task SwitchedOff_Is200WithTheFallback_WhateverTheBody(string body)
    {
        await using EndpointTestHost host = await StartAsync(drafts: RealService(new FakeAnthropicHandler("end_turn", "{}"), perMinute: 0));

        using HttpResponseMessage response = await host.Client.SendAsync(Post(Json(body)));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain("\"usedFallback\":true");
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
    [InlineData("""{"photos":[{},{},{},{},{}]}""", """{"error":"At most 4 photos are allowed"}""")]
    // Not valid JSON after the fifth photo, so this is only answered well when reading stops there.
    [InlineData("""{"photos":[{},{},{},{},{} and the rest""", """{"error":"At most 4 photos are allowed"}""")]
    [InlineData("""{"photos":[{"mediaType":"image/png","data":"/9j/4A=="}]}""", """{"error":"Photo 1 does not contain the image type it declares"}""")]
    [InlineData("""{"photos":[{"mediaType":"image/jpeg","data":"data:image/jpeg;base64,/9j/4A=="}]}""", """{"error":"The body must be valid JSON, with the data of each photo as plain base64"}""")]
    [InlineData("""{"photos":[{"url":"https://example.com/a.jpg"}]}""", """{"error":"Photo 1 is empty"}""")]
    [InlineData("""{"photos":""", """{"error":"The body must be valid JSON, with the data of each photo as plain base64"}""")]
    [InlineData("null", """{"error":"The body must be valid JSON, with the data of each photo as plain base64"}""")]
    public async Task WrongRequest_Is400WithAnError(string body, string expected)
    {
        (await SendAsync(body)).Should().Be((HttpStatusCode.BadRequest, expected));

        VerifyNoDraftWasMade();
    }

    [Fact]
    public async Task OtherContentTypes_Are415()
    {
        await using EndpointTestHost host = await StartAsync();

        using HttpResponseMessage form = await host.Client.SendAsync(Post(new MultipartFormDataContent { { new ByteArrayContent([1]), "photo" } }));
        using HttpResponseMessage untyped = await host.Client.SendAsync(Post(new ByteArrayContent([1])));

        form.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        untyped.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        VerifyNoDraftWasMade();
    }

    [Theory]
    [InlineData("nope", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("utf-7", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("utf-8", HttpStatusCode.OK)]
    [InlineData("UTF-8", HttpStatusCode.OK)]
    public async Task UnknownCharset_Is415(string charset, HttpStatusCode expected)
    {
        await using EndpointTestHost host = await StartAsync();
        ByteArrayContent content = new(Encoding.UTF8.GetBytes(OnePhoto));
        content.Headers.TryAddWithoutValidation("Content-Type", $"application/json; charset={charset}");

        using HttpResponseMessage response = await host.Client.SendAsync(Post(content));

        response.StatusCode.Should().Be(expected);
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
        VerifyNoDraftWasMade();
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

        VerifyNoDraftWasMade();
    }

    [Fact]
    public async Task DeletedAccount_Is403()
    {
        var (status, body) = await SendAsync(OnePhoto, "deleted");

        status.Should().Be(HttpStatusCode.Forbidden);
        body.Should().Contain("\"title\":\"Account Deleted\"").And.Contain("\"status\":403");
        VerifyNoDraftWasMade();
    }
}
