using System.Text.Json;
using Civiti.Application.Requests.Issues;
using Civiti.Application.Responses.Issues;
using Civiti.Application.Responses.Moderation;
using Civiti.Application.Services;
using Civiti.Domain.Constants;
using Civiti.Domain.Entities;
using Civiti.Infrastructure.Services;
using Civiti.Mcp.Authorization;
using Civiti.Mcp.Tools;
using Civiti.Tests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Moq;

namespace Civiti.Tests.Mcp.Tools;

/// <summary>
/// The MCP owner-edit tools. Most cases run against the real <see cref="IssueService"/> on SQLite,
/// because the property that matters — an omitted field survives the save — only shows up once
/// the full-replacement service has actually written the row.
/// </summary>
public class MyIssueWriteToolsUpdateTests : IDisposable
{
    private const string PhotoA = "https://cdn.test/a.jpg";
    private const string PhotoB = "https://cdn.test/b.jpg";
    private const string PhotoC = "https://cdn.test/c.jpg";

    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IContentModerationService> _moderation = new();
    private readonly IMemoryCache _cache = new MemoryCache(new MemoryCacheOptions());
    private readonly Mock<IMcpCitizenContext> _citizen = new();

    public MyIssueWriteToolsUpdateTests()
    {
        _moderation
            .Setup(m => m.ModerateContentAsync(It.IsAny<string>()))
            .ReturnsAsync(new ContentModerationResponse { IsAllowed = true });
    }

    public void Dispose()
    {
        _cache.Dispose();
        _dbFactory.Dispose();
    }

    private IssueService CreateService() => new(
        Mock.Of<ILogger<IssueService>>(), _dbFactory.CreateContext(),
        Mock.Of<IGamificationService>(), _cache,
        Mock.Of<IActivityService>(), Mock.Of<INotificationService>(),
        Mock.Of<IAdminNotifier>(), _moderation.Object);

    private MyIssueWriteTools Tools(IIssueService? service = null) => new(service ?? CreateService(), _citizen.Object);

    private void ActAs(UserProfile user)
    {
        _citizen.Setup(c => c.ResolveCitizenWriteAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(CitizenAuthResult<IdentifiedCitizenContext>.FromContext(
                new IdentifiedCitizenContext(user.SupabaseUserId, user.Id)));
        _citizen.Setup(c => c.RequireCitizenWriteAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(CitizenAuthResult<CitizenContext>.FromContext(new CitizenContext(user.SupabaseUserId)));
    }

    private sealed record Seeded(UserProfile Owner, Issue Issue, Authority Authority);

    /// <summary>
    /// An issue with every editable field set: three photos (A primary), one listed authority and
    /// one custom one, and both optional texts.
    /// </summary>
    private async Task<Seeded> SeedAsync(IssueStatus status = IssueStatus.Active)
    {
        var owner = TestDataBuilder.CreateUser();
        var authority = TestDataBuilder.CreateAuthority(name: "Primăria Sector 5", email: "primarie@sector5.test");
        var issue = TestDataBuilder.CreateIssue(userId: owner.Id, status: status, urgency: UrgencyLevel.High,
            category: IssueCategory.Transportation);
        issue.DesiredOutcome = "Ridicarea vehiculului";
        issue.CommunityImpact = "Spațiul verde este ocupat";
        issue.Photos =
        [
            new IssuePhoto { Id = Guid.NewGuid(), IssueId = issue.Id, Url = PhotoA, IsPrimary = true, DisplayOrder = 0 },
            new IssuePhoto { Id = Guid.NewGuid(), IssueId = issue.Id, Url = PhotoB, DisplayOrder = 1 },
            new IssuePhoto { Id = Guid.NewGuid(), IssueId = issue.Id, Url = PhotoC, DisplayOrder = 2 }
        ];
        issue.IssueAuthorities =
        [
            new IssueAuthority { Id = Guid.NewGuid(), IssueId = issue.Id, AuthorityId = authority.Id },
            new IssueAuthority { Id = Guid.NewGuid(), IssueId = issue.Id, CustomName = "Poliția Locală S5", CustomEmail = "politia@sector5.test" }
        ];

        using var ctx = _dbFactory.CreateContext();
        ctx.UserProfiles.Add(owner);
        ctx.Authorities.Add(authority);
        ctx.Issues.Add(issue);
        await ctx.SaveChangesAsync();

        // As stored, so UpdatedAt is exactly what a client would have read back.
        Issue stored = await ctx.Issues.AsNoTracking().FirstAsync(i => i.Id == issue.Id);
        return new Seeded(owner, stored, authority);
    }

    private async Task<Issue> ReloadAsync(Guid issueId)
    {
        using var ctx = _dbFactory.CreateContext();
        return await ctx.Issues.AsNoTracking()
            .Include(i => i.Photos)
            .Include(i => i.IssueAuthorities)
            .FirstAsync(i => i.Id == issueId);
    }

    /// <summary>
    /// The concurrency token as a client holds it. SQLite hands DateTime back with an unspecified
    /// kind, and the implicit DateTime → DateTimeOffset conversion would read that as local time.
    /// </summary>
    private static DateTimeOffset Token(Issue issue) =>
        new(DateTime.SpecifyKind(issue.UpdatedAt, DateTimeKind.Utc));

    private static JsonElement Json(object result) => JsonSerializer.SerializeToElement(result);

    private static string? Reason(object result) =>
        Json(result).TryGetProperty("reason", out var reason) ? reason.GetString() : null;

    private static bool Ok(object result) => Json(result).GetProperty("ok").GetBoolean();

    private static List<string> PhotoUrlsInOrder(Issue issue) =>
        issue.Photos.OrderBy(p => p.DisplayOrder).Select(p => p.Url).ToList();

    // ── Merge: what the caller leaves out stays as it was ──

    [Fact]
    public async Task UpdateIssue_ChangingOnlyTheTitle_PreservesEveryOtherField()
    {
        var seeded = await SeedAsync();
        ActAs(seeded.Owner);

        var result = await Tools().UpdateIssue(seeded.Issue.Id, Token(seeded.Issue), title: "Titlu nou");

        Ok(result).Should().BeTrue();
        Issue after = await ReloadAsync(seeded.Issue.Id);
        after.Title.Should().Be("Titlu nou");
        after.Description.Should().Be(seeded.Issue.Description);
        after.Category.Should().Be(IssueCategory.Transportation);
        after.Address.Should().Be(seeded.Issue.Address);
        after.District.Should().Be(seeded.Issue.District);
        after.Latitude.Should().Be(seeded.Issue.Latitude);
        after.Longitude.Should().Be(seeded.Issue.Longitude);
        after.Urgency.Should().Be(UrgencyLevel.High);
        after.DesiredOutcome.Should().Be("Ridicarea vehiculului");
        after.CommunityImpact.Should().Be("Spațiul verde este ocupat");
        PhotoUrlsInOrder(after).Should().Equal(PhotoA, PhotoB, PhotoC);
        after.Photos.Single(p => p.IsPrimary).Url.Should().Be(PhotoA);
        after.IssueAuthorities.Should().HaveCount(2);
        after.IssueAuthorities.Should().Contain(a => a.AuthorityId == seeded.Authority.Id);
        after.IssueAuthorities.Should().Contain(a =>
            a.AuthorityId == null && a.CustomName == "Poliția Locală S5" && a.CustomEmail == "politia@sector5.test");
    }

    [Fact]
    public async Task UpdateIssue_OnAnActiveIssue_SendsItBackForApproval()
    {
        var seeded = await SeedAsync(IssueStatus.Active);
        ActAs(seeded.Owner);

        var result = await Tools().UpdateIssue(seeded.Issue.Id, Token(seeded.Issue), title: "Titlu nou");

        Ok(result).Should().BeTrue();
        (await ReloadAsync(seeded.Issue.Id)).Status.Should().Be(IssueStatus.Submitted);
        Json(result).GetProperty("issue").GetProperty("Status").GetInt32().Should().Be((int)IssueStatus.Submitted);
    }

    [Fact]
    public async Task UpdateIssue_PhotoUrls_ReordersAndRemoves_AndTheFirstBecomesPrimary()
    {
        var seeded = await SeedAsync();
        ActAs(seeded.Owner);

        var result = await Tools().UpdateIssue(seeded.Issue.Id, Token(seeded.Issue), photoUrls: [PhotoC, PhotoA]);

        Ok(result).Should().BeTrue();
        Issue after = await ReloadAsync(seeded.Issue.Id);
        PhotoUrlsInOrder(after).Should().Equal(PhotoC, PhotoA);
        after.Photos.Single(p => p.IsPrimary).Url.Should().Be(PhotoC);
    }

    [Fact]
    public async Task UpdateIssue_EmptyValues_ClearTheOptionalFields()
    {
        var seeded = await SeedAsync();
        ActAs(seeded.Owner);

        var result = await Tools().UpdateIssue(seeded.Issue.Id, Token(seeded.Issue),
            desiredOutcome: "", communityImpact: "", photoUrls: [], authorities: []);

        Ok(result).Should().BeTrue();
        Issue after = await ReloadAsync(seeded.Issue.Id);
        after.DesiredOutcome.Should().BeNull();
        after.CommunityImpact.Should().BeNull();
        after.Photos.Should().BeEmpty();
        after.IssueAuthorities.Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateIssue_FullLocation_IsApplied()
    {
        var seeded = await SeedAsync();
        ActAs(seeded.Owner);

        var result = await Tools().UpdateIssue(seeded.Issue.Id, Token(seeded.Issue),
            address: "Strada Nouă 3", district: "Sector 4", latitude: 44.41, longitude: 26.11);

        Ok(result).Should().BeTrue();
        Issue after = await ReloadAsync(seeded.Issue.Id);
        after.Address.Should().Be("Strada Nouă 3");
        after.District.Should().Be("Sector 4");
        after.Latitude.Should().Be(44.41);
        after.Longitude.Should().Be(26.11);
    }

    // ── Rejected before anything is written ──

    [Fact]
    public async Task UpdateIssue_PartialLocation_IsRejected()
    {
        var seeded = await SeedAsync();
        ActAs(seeded.Owner);

        var result = await Tools().UpdateIssue(seeded.Issue.Id, Token(seeded.Issue), address: "Strada Nouă 3");

        Reason(result).Should().Be("invalid_input");
        (await ReloadAsync(seeded.Issue.Id)).Address.Should().Be(seeded.Issue.Address);
    }

    [Theory]
    [InlineData("https://elsewhere.test/new.jpg")]
    [InlineData(PhotoA + "?swap=1")]
    public async Task UpdateIssue_APhotoUrlTheIssueDoesNotHave_IsRejected(string foreignUrl)
    {
        var seeded = await SeedAsync();
        ActAs(seeded.Owner);

        var result = await Tools().UpdateIssue(seeded.Issue.Id, Token(seeded.Issue), photoUrls: [PhotoA, foreignUrl]);

        Reason(result).Should().Be("invalid_input");
        PhotoUrlsInOrder(await ReloadAsync(seeded.Issue.Id)).Should().Equal(PhotoA, PhotoB, PhotoC);
    }

    [Fact]
    public async Task UpdateIssue_WithNoFieldToChange_IsRefused_AndTheIssueStaysPublic()
    {
        var seeded = await SeedAsync(IssueStatus.Active);
        ActAs(seeded.Owner);

        var result = await Tools().UpdateIssue(seeded.Issue.Id, Token(seeded.Issue));

        Reason(result).Should().Be("invalid_input");
        (await ReloadAsync(seeded.Issue.Id)).Status.Should().Be(IssueStatus.Active);
    }

    [Fact]
    public async Task UpdateIssue_PassingOnlyTheValuesItAlreadyHas_IsRefused_AndTheIssueStaysPublic()
    {
        var seeded = await SeedAsync(IssueStatus.Active);
        ActAs(seeded.Owner);

        var result = await Tools().UpdateIssue(seeded.Issue.Id, Token(seeded.Issue),
            title: seeded.Issue.Title, photoUrls: [PhotoA, PhotoB, PhotoC], urgency: UrgencyLevel.High);

        Reason(result).Should().Be("invalid_input");
        Json(result).GetProperty("message").GetString().Should().Contain("Nothing would change");
        (await ReloadAsync(seeded.Issue.Id)).Status.Should().Be(IssueStatus.Active);
    }

    [Fact]
    public async Task UpdateIssue_ANullAuthorityEntry_IsInvalidInput_NotAnException()
    {
        var service = new Mock<IIssueService>();
        service.Setup(s => s.GetIssueByIdAsync(It.IsAny<Guid>(), It.IsAny<Guid?>())).ReturnsAsync(Detail());
        ActAs(TestDataBuilder.CreateUser());

        var result = await Tools(service.Object).UpdateIssue(Guid.NewGuid(), DateTimeOffset.UtcNow,
            authorities: [new IssueAuthorityInput { CustomName = "Primăria", CustomEmail = "p@test.ro" }, null!]);

        Reason(result).Should().Be("invalid_input");
        Json(result).GetProperty("message").GetString().Should().Contain("authorities[1]");
    }

    [Fact]
    public async Task UpdateIssue_ARepeatedPhotoUrl_IsRejected()
    {
        var seeded = await SeedAsync();
        ActAs(seeded.Owner);

        var result = await Tools().UpdateIssue(seeded.Issue.Id, Token(seeded.Issue), photoUrls: [PhotoA, PhotoA]);

        Reason(result).Should().Be("invalid_input");
    }

    [Fact]
    public async Task UpdateIssue_ATitleOverTheLimit_IsRejectedWithoutCallingTheService()
    {
        var service = new Mock<IIssueService>();
        service.Setup(s => s.GetIssueByIdAsync(It.IsAny<Guid>(), It.IsAny<Guid?>())).ReturnsAsync(Detail());
        ActAs(TestDataBuilder.CreateUser());

        var result = await Tools(service.Object).UpdateIssue(Guid.NewGuid(), DateTimeOffset.UtcNow,
            title: new string('x', IssueValidationLimits.MaxTitleLength + 1));

        Reason(result).Should().Be("invalid_input");
        Json(result).GetProperty("message").GetString().Should().Contain("title");
        service.Verify(s => s.UpdateIssueAsync(It.IsAny<Guid>(), It.IsAny<UpdateIssueRequest>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task UpdateIssue_AnInvalidAuthorityEntry_IsRejectedAndNamed()
    {
        var service = new Mock<IIssueService>();
        service.Setup(s => s.GetIssueByIdAsync(It.IsAny<Guid>(), It.IsAny<Guid?>())).ReturnsAsync(Detail());
        ActAs(TestDataBuilder.CreateUser());

        var result = await Tools(service.Object).UpdateIssue(Guid.NewGuid(), DateTimeOffset.UtcNow,
            authorities: [new IssueAuthorityInput { CustomName = "Primăria", CustomEmail = "not-an-email" }]);

        Reason(result).Should().Be("invalid_input");
        Json(result).GetProperty("message").GetString().Should().Contain("authorities[0].customEmail");
        service.Verify(s => s.UpdateIssueAsync(It.IsAny<Guid>(), It.IsAny<UpdateIssueRequest>(), It.IsAny<string>()), Times.Never);
    }

    // ── Concurrency: the caller's token, never a fresh one ──

    [Fact]
    public async Task UpdateIssue_AStaleToken_IsAConflict_AndNothingIsWritten()
    {
        var seeded = await SeedAsync();
        ActAs(seeded.Owner);

        var result = await Tools().UpdateIssue(seeded.Issue.Id, Token(seeded.Issue).AddMinutes(-5), title: "Titlu nou");

        Reason(result).Should().Be("edit_conflict");
        (await ReloadAsync(seeded.Issue.Id)).Title.Should().Be(seeded.Issue.Title);
    }

    [Fact]
    public async Task UpdateIssue_PassesTheCallersTokenThrough_NotTheOneItJustRead()
    {
        var loaded = Detail();
        loaded.UpdatedAt = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
        var callerToken = new DateTimeOffset(2026, 12, 14, 11, 0, 0, TimeSpan.Zero);
        UpdateIssueRequest? sent = null;

        var service = new Mock<IIssueService>();
        service.Setup(s => s.GetIssueByIdAsync(It.IsAny<Guid>(), It.IsAny<Guid?>())).ReturnsAsync(loaded);
        service.Setup(s => s.UpdateIssueAsync(It.IsAny<Guid>(), It.IsAny<UpdateIssueRequest>(), It.IsAny<string>()))
            .Callback<Guid, UpdateIssueRequest, string>((_, request, _) => sent = request)
            .ReturnsAsync(UpdateIssueResult.Failed(UpdateIssueOutcome.ConcurrencyConflict, DomainErrors.IssueEditConflict));
        ActAs(TestDataBuilder.CreateUser());

        var result = await Tools(service.Object).UpdateIssue(Guid.NewGuid(), callerToken, title: "Titlu nou");

        Reason(result).Should().Be("edit_conflict");
        sent!.ExpectedUpdatedAt.Should().Be(callerToken.UtcDateTime);
    }

    [Fact]
    public async Task UpdateIssue_ATokenWithAnOffset_MatchesTheStoredUtcValue()
    {
        var seeded = await SeedAsync();
        ActAs(seeded.Owner);
        var sameInstantInBucharest = Token(seeded.Issue).ToOffset(TimeSpan.FromHours(2));

        var result = await Tools().UpdateIssue(seeded.Issue.Id, sameInstantInBucharest, title: "Titlu nou");

        Ok(result).Should().BeTrue();
    }

    // ── Outcomes the service decides ──

    [Fact]
    public async Task UpdateIssue_SomeoneElsesIssue_IsNotOwner()
    {
        var seeded = await SeedAsync(IssueStatus.Active);
        var stranger = TestDataBuilder.CreateUser();
        using (var ctx = _dbFactory.CreateContext())
        {
            ctx.UserProfiles.Add(stranger);
            await ctx.SaveChangesAsync();
        }
        ActAs(stranger);

        var result = await Tools().UpdateIssue(seeded.Issue.Id, Token(seeded.Issue), title: "Preluat");

        Reason(result).Should().Be("not_owner");
        (await ReloadAsync(seeded.Issue.Id)).Title.Should().Be(seeded.Issue.Title);
    }

    [Theory]
    [InlineData(IssueStatus.Resolved)]
    [InlineData(IssueStatus.Cancelled)]
    public async Task UpdateIssue_ATerminalIssue_IsNotEditable(IssueStatus status)
    {
        var seeded = await SeedAsync(status);
        ActAs(seeded.Owner);

        var result = await Tools().UpdateIssue(seeded.Issue.Id, Token(seeded.Issue), title: "Titlu nou");

        Reason(result).Should().Be("not_editable");
    }

    [Fact]
    public async Task UpdateIssue_AnUnknownIssue_IsNotFound()
    {
        var seeded = await SeedAsync();
        ActAs(seeded.Owner);

        var result = await Tools().UpdateIssue(Guid.NewGuid(), Token(seeded.Issue), title: "Titlu nou");

        Reason(result).Should().Be("not_found");
    }

    [Fact]
    public async Task UpdateIssue_TextModerationBlocks_IsModerationRejected()
    {
        var seeded = await SeedAsync();
        ActAs(seeded.Owner);
        _moderation
            .Setup(m => m.ModerateContentAsync(It.IsAny<string>()))
            .ReturnsAsync(new ContentModerationResponse { IsAllowed = false, BlockReason = "blocked" });

        var result = await Tools().UpdateIssue(seeded.Issue.Id, Token(seeded.Issue), title: "Text blocat");

        Reason(result).Should().Be("moderation_rejected");
        (await ReloadAsync(seeded.Issue.Id)).Title.Should().Be(seeded.Issue.Title);
    }

    [Fact]
    public async Task UpdateIssue_WithoutWriteAuthorization_ReturnsTheGatePayload()
    {
        _citizen.Setup(c => c.ResolveCitizenWriteAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(CitizenAuthResult<IdentifiedCitizenContext>.Rejected("missing_scope", "no"));
        var service = new Mock<IIssueService>(MockBehavior.Strict);

        var result = await Tools(service.Object).UpdateIssue(Guid.NewGuid(), DateTimeOffset.UtcNow, title: "x");

        Reason(result).Should().Be("missing_scope");
    }

    // ── update_issue_status ──

    [Theory]
    [InlineData(DomainErrors.IssueNotFound, "not_found")]
    [InlineData(DomainErrors.UserProfileNotFound, "user_profile_missing")]
    [InlineData(DomainErrors.AccountDeleted, "account_deleted")]
    [InlineData(DomainErrors.ChangeOwnIssueStatusOnly, "not_owner")]
    [InlineData(DomainErrors.IssueStatusConflict, "status_conflict")]
    [InlineData("Cannot change status from Cancelled", "invalid_transition")]
    public async Task UpdateIssueStatus_MapsEachServiceError(string error, string reason)
    {
        var service = new Mock<IIssueService>();
        service.Setup(s => s.UpdateIssueStatusAsync(It.IsAny<Guid>(), It.IsAny<UpdateIssueStatusRequest>(), It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync((false, error));
        ActAs(TestDataBuilder.CreateUser());

        var result = await Tools(service.Object).UpdateIssueStatus(Guid.NewGuid(), IssueStatus.Cancelled);

        Reason(result).Should().Be(reason);
        Json(result).GetProperty("message").GetString().Should().Be(error);
    }

    [Fact]
    public async Task UpdateIssueStatus_NeverActsAsAdmin()
    {
        var user = TestDataBuilder.CreateUser();
        var issueId = Guid.NewGuid();
        var service = new Mock<IIssueService>();
        service.Setup(s => s.UpdateIssueStatusAsync(issueId, It.IsAny<UpdateIssueStatusRequest>(), user.SupabaseUserId, false))
            .ReturnsAsync((true, (string?)null));
        ActAs(user);

        var result = await Tools(service.Object).UpdateIssueStatus(issueId, IssueStatus.Resolved);

        Ok(result).Should().BeTrue();
        service.Verify(s => s.UpdateIssueStatusAsync(issueId,
            It.Is<UpdateIssueStatusRequest>(r => r.Status == IssueStatus.Resolved && r.ResolutionPhotoUrls == null),
            user.SupabaseUserId, false), Times.Once);
        service.Verify(s => s.UpdateIssueStatusAsync(It.IsAny<Guid>(), It.IsAny<UpdateIssueStatusRequest>(), It.IsAny<string>(), true), Times.Never);
    }

    [Fact]
    public async Task UpdateIssueStatus_CancellingForReal_IsTerminal()
    {
        var seeded = await SeedAsync(IssueStatus.Active);
        ActAs(seeded.Owner);

        var cancelled = await Tools().UpdateIssueStatus(seeded.Issue.Id, IssueStatus.Cancelled);
        var reopened = await Tools().UpdateIssueStatus(seeded.Issue.Id, IssueStatus.Active);

        Ok(cancelled).Should().BeTrue();
        Reason(reopened).Should().Be("invalid_transition");
        (await ReloadAsync(seeded.Issue.Id)).Status.Should().Be(IssueStatus.Cancelled);
    }

    // ── create_issue now validates too ──

    [Fact]
    public async Task CreateIssue_ADescriptionUnderTheMinimum_IsRejectedWithoutCallingTheService()
    {
        var service = new Mock<IIssueService>(MockBehavior.Strict);
        ActAs(TestDataBuilder.CreateUser());

        var result = await Tools(service.Object).CreateIssue(
            "Groapă", "scurt", IssueCategory.Infrastructure, "Strada 1", "Sector 1", 44.4, 26.1);

        Reason(result).Should().Be("invalid_input");
        Json(result).GetProperty("message").GetString().Should().Contain("description");
    }

    private static IssueDetailResponse Detail() => new()
    {
        Id = Guid.NewGuid(),
        Title = "Groapă",
        Description = "O groapă adâncă în asfalt",
        Category = IssueCategory.Infrastructure,
        Address = "Strada 1",
        District = "Sector 1",
        Latitude = 44.4,
        Longitude = 26.1,
        Urgency = UrgencyLevel.Medium,
        Status = IssueStatus.Submitted,
        UpdatedAt = DateTime.UtcNow,
        User = new UserBasicResponse()
    };
}
