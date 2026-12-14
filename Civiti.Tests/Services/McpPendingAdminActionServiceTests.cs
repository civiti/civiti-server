using Civiti.Application.Requests.Admin;
using Civiti.Application.Requests.Issues;
using Civiti.Application.Responses.Moderation;
using Civiti.Application.Services;
using Civiti.Domain.Entities;
using Civiti.Infrastructure.Services;
using Civiti.Infrastructure.Services.McpAdmin;
using Civiti.Tests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Civiti.Tests.Services;

/// <summary>
/// The propose → confirm lifecycle of an MCP moderation decision, run against the real
/// <see cref="AdminService"/> so that "nothing was done" is checked on the stored issue.
/// </summary>
public class McpPendingAdminActionServiceTests : IDisposable
{
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<INotificationService> _notifications = new();

    public void Dispose() => _dbFactory.Dispose();

    private McpPendingAdminActionService Service()
    {
        var context = _dbFactory.CreateContext();
        var admin = new AdminService(Mock.Of<ILogger<AdminService>>(), context,
            Mock.Of<IGamificationService>(), Mock.Of<IActivityService>(), _notifications.Object);
        return new McpPendingAdminActionService(context, admin, NullLogger<McpPendingAdminActionService>.Instance);
    }

    private sealed record World(PendingAdminActor Admin, PendingAdminActor OtherAdmin, UserProfile Author, Issue Issue);

    private async Task<World> SeedAsync(IssueStatus status = IssueStatus.Submitted)
    {
        var admin = TestDataBuilder.CreateUser(displayName: "Admin");
        var other = TestDataBuilder.CreateUser(displayName: "Other admin");
        var author = TestDataBuilder.CreateUser();
        var issue = TestDataBuilder.CreateIssue(userId: author.Id, status: status, title: "Groapă pe strada Lungă");
        using var ctx = _dbFactory.CreateContext();
        ctx.UserProfiles.AddRange(admin, other, author);
        ctx.Issues.Add(issue);
        await ctx.SaveChangesAsync();
        return new World(
            new PendingAdminActor(admin.SupabaseUserId, admin.Id, "claude-code"),
            new PendingAdminActor(other.SupabaseUserId, other.Id, "claude-code"),
            author,
            await ctx.Issues.AsNoTracking().FirstAsync(i => i.Id == issue.Id));
    }

    private async Task<Issue> IssueAsync(Guid id)
    {
        using var ctx = _dbFactory.CreateContext();
        return await ctx.Issues.AsNoTracking().FirstAsync(i => i.Id == id);
    }

    /// <summary>The issue's updatedAt as get_pending_issue would show it now.</summary>
    private async Task<DateTime> VersionAsync(Guid issueId) => (await IssueAsync(issueId)).UpdatedAt;

    private async Task<McpPendingAdminAction> PendingAsync(Guid id)
    {
        using var ctx = _dbFactory.CreateContext();
        return await ctx.McpPendingAdminActions.AsNoTracking().FirstAsync(a => a.Id == id);
    }

    private async Task<Guid> ProposeApprovalAsync(World w)
    {
        var proposed = await Service().ProposeAsync(w.Admin, McpPendingAdminActionType.Approve, w.Issue.Id, await VersionAsync(w.Issue.Id), null, "Verificat", default);
        proposed.Outcome.Should().Be(PendingAdminActionOutcome.Proposed);
        return proposed.Proposal!.PendingActionId;
    }

    // ── Propose ──

    [Fact]
    public async Task Propose_RecordsTheIssueVersion_AndChangesNothing()
    {
        var w = await SeedAsync();

        var result = await Service().ProposeAsync(w.Admin, McpPendingAdminActionType.Approve, w.Issue.Id, await VersionAsync(w.Issue.Id), null, "Verificat", default);

        result.Outcome.Should().Be(PendingAdminActionOutcome.Proposed);
        result.Proposal!.IssueTitle.Should().Be("Groapă pe strada Lungă");
        result.Proposal.IssueStatus.Should().Be(IssueStatus.Submitted);
        result.Proposal.IsReReview.Should().BeFalse();
        result.Proposal.WhatHappens.Should().Contain("publishes");
        result.Proposal.ExpiresAt.Should().BeCloseTo(DateTime.UtcNow + McpPendingAdminActionService.Lifetime, TimeSpan.FromSeconds(30));
        McpPendingAdminAction row = await PendingAsync(result.Proposal.PendingActionId);
        row.ExpectedUpdatedAt.Should().Be(w.Issue.UpdatedAt);
        row.ExpectedStatus.Should().Be(IssueStatus.Submitted);
        row.ClientId.Should().Be("claude-code");
        (await IssueAsync(w.Issue.Id)).Status.Should().Be(IssueStatus.Submitted);
    }

    [Theory]
    [InlineData(McpPendingAdminActionType.Approve)]
    [InlineData(McpPendingAdminActionType.Reject)]
    public async Task Propose_ApprovalOrRejection_OfAnIssueNotAwaitingReview_IsRefused(McpPendingAdminActionType type)
    {
        var w = await SeedAsync(IssueStatus.Active);

        var result = await Service().ProposeAsync(w.Admin, type, w.Issue.Id, await VersionAsync(w.Issue.Id), "Motiv", null, default);

        result.Outcome.Should().Be(PendingAdminActionOutcome.IssueNotReviewable);
    }

    [Fact]
    public async Task Propose_RequestChanges_OnAPublishedIssue_SaysItLeavesThePublicSite()
    {
        var w = await SeedAsync(IssueStatus.Active);

        var result = await Service().ProposeAsync(w.Admin, McpPendingAdminActionType.RequestChanges, w.Issue.Id, await VersionAsync(w.Issue.Id), "O poză mai clară", null, default);

        result.Outcome.Should().Be(PendingAdminActionOutcome.Proposed);
        result.Proposal!.WhatHappens.Should().Contain("off the public site");
    }

    [Fact]
    public async Task Propose_OnAVersionOlderThanTheStoredOne_IsRefused_AndRecordsNothing()
    {
        // The admin read the issue, then the owner edited it before the proposal. Proposing must
        // not quietly attach the decision to the newer content.
        var w = await SeedAsync();

        var result = await Service().ProposeAsync(w.Admin, McpPendingAdminActionType.Approve, w.Issue.Id,
            w.Issue.UpdatedAt.AddMinutes(-1), null, null, default);

        result.Outcome.Should().Be(PendingAdminActionOutcome.IssueChanged);
        using var ctx = _dbFactory.CreateContext();
        (await ctx.McpPendingAdminActions.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Propose_RequestChanges_WarnsThatResolutionPhotosWillBeDeleted()
    {
        var w = await SeedAsync(IssueStatus.Resolved);
        using (var ctx = _dbFactory.CreateContext())
        {
            ctx.IssueResolutionPhotos.AddRange(
                new IssueResolutionPhoto { Id = Guid.NewGuid(), IssueId = w.Issue.Id, Url = "https://cdn.test/1.jpg", CreatedAt = DateTime.UtcNow },
                new IssueResolutionPhoto { Id = Guid.NewGuid(), IssueId = w.Issue.Id, Url = "https://cdn.test/2.jpg", CreatedAt = DateTime.UtcNow });
            await ctx.SaveChangesAsync();
        }

        var result = await Service().ProposeAsync(w.Admin, McpPendingAdminActionType.RequestChanges, w.Issue.Id,
            await VersionAsync(w.Issue.Id), "O poză mai clară", null, default);

        result.Proposal!.WhatHappens.Should().Contain("permanently deletes the author's 2 resolution photo(s)");
    }

    [Fact]
    public async Task Propose_AnUnknownIssue_IsNotFound()
    {
        var w = await SeedAsync();

        (await Service().ProposeAsync(w.Admin, McpPendingAdminActionType.Approve, Guid.NewGuid(), DateTime.UtcNow, null, null, default))
            .Outcome.Should().Be(PendingAdminActionOutcome.IssueNotFound);
    }

    [Fact]
    public async Task Propose_ClearsTheAdminsLongSettledProposals()
    {
        var w = await SeedAsync();
        Guid old = await ProposeApprovalAsync(w);
        using (var ctx = _dbFactory.CreateContext())
        {
            var row = await ctx.McpPendingAdminActions.FirstAsync(a => a.Id == old);
            row.ExpiresAt = DateTime.UtcNow - McpPendingAdminActionService.Retention - TimeSpan.FromHours(1);
            await ctx.SaveChangesAsync();
        }

        Guid live = await ProposeApprovalAsync(w);
        // Another admin's old proposal is theirs to clear.
        var othersOld = await Service().ProposeAsync(w.OtherAdmin, McpPendingAdminActionType.Approve, w.Issue.Id, await VersionAsync(w.Issue.Id), null, null, default);
        using (var ctx = _dbFactory.CreateContext())
        {
            var row = await ctx.McpPendingAdminActions.FirstAsync(a => a.Id == othersOld.Proposal!.PendingActionId);
            row.ExpiresAt = DateTime.UtcNow - McpPendingAdminActionService.Retention - TimeSpan.FromHours(1);
            await ctx.SaveChangesAsync();
        }

        await ProposeApprovalAsync(w);

        using var verify = _dbFactory.CreateContext();
        (await verify.McpPendingAdminActions.AnyAsync(a => a.Id == old)).Should().BeFalse();
        (await verify.McpPendingAdminActions.AnyAsync(a => a.Id == live)).Should().BeTrue("a live proposal is never housekeeping");
        (await verify.McpPendingAdminActions.AnyAsync(a => a.Id == othersOld.Proposal!.PendingActionId)).Should().BeTrue();
    }

    // ── Confirm ──

    [Fact]
    public async Task Confirm_Approves_AndRecordsTheMcpOrigin()
    {
        var w = await SeedAsync();
        Guid id = await ProposeApprovalAsync(w);

        var result = await Service().ConfirmAsync(w.Admin with { ClientId = "claude-desktop" }, id);

        result.Outcome.Should().Be(PendingAdminActionOutcome.Applied);
        result.NewStatus.Should().Be("Active");
        (await IssueAsync(w.Issue.Id)).Status.Should().Be(IssueStatus.Active);
        using var ctx = _dbFactory.CreateContext();
        AdminAction action = await ctx.AdminActions.SingleAsync(a => a.IssueId == w.Issue.Id);
        action.Notes.Should().Be("Verificat");
        AdminActionOrigin origin = await ctx.AdminActionOrigins.SingleAsync(o => o.AdminActionId == action.Id);
        origin.Source.Should().Be("mcp");
        origin.ClientId.Should().Be("claude-desktop");
        origin.PendingActionId.Should().Be(id);
        (await PendingAsync(id)).Outcome.Should().Be("applied");
    }

    [Fact]
    public async Task Confirm_Reject_SendsTheReasonThroughTheNormalPath()
    {
        var w = await SeedAsync();
        var proposed = await Service().ProposeAsync(w.Admin, McpPendingAdminActionType.Reject, w.Issue.Id, await VersionAsync(w.Issue.Id), "Duplicat", "intern", default);

        var result = await Service().ConfirmAsync(w.Admin, proposed.Proposal!.PendingActionId);

        result.Outcome.Should().Be(PendingAdminActionOutcome.Applied);
        Issue after = await IssueAsync(w.Issue.Id);
        after.Status.Should().Be(IssueStatus.Rejected);
        after.RejectionReason.Should().Be("Duplicat");
        _notifications.Verify(n => n.NotifyIssueRejectedAsync(It.IsAny<Issue>(), It.IsAny<UserProfile>(), "Duplicat"), Times.Once);
    }

    [Fact]
    public async Task Confirm_RequestChanges_MovesTheIssueToReview()
    {
        var w = await SeedAsync();
        var proposed = await Service().ProposeAsync(w.Admin, McpPendingAdminActionType.RequestChanges, w.Issue.Id, await VersionAsync(w.Issue.Id), "O poză mai clară", null, default);

        (await Service().ConfirmAsync(w.Admin, proposed.Proposal!.PendingActionId)).Outcome.Should().Be(PendingAdminActionOutcome.Applied);

        (await IssueAsync(w.Issue.Id)).Status.Should().Be(IssueStatus.UnderReview);
    }

    [Fact]
    public async Task Confirm_Twice_TheSecondIsAlreadyResolved_AndActsOnce()
    {
        var w = await SeedAsync();
        Guid id = await ProposeApprovalAsync(w);

        var first = await Service().ConfirmAsync(w.Admin, id);
        var second = await Service().ConfirmAsync(w.Admin, id);

        first.Outcome.Should().Be(PendingAdminActionOutcome.Applied);
        second.Outcome.Should().Be(PendingAdminActionOutcome.AlreadyResolved);
        second.Message.Should().Contain("applied");
        using var ctx = _dbFactory.CreateContext();
        (await ctx.AdminActions.CountAsync(a => a.IssueId == w.Issue.Id)).Should().Be(1);
    }

    [Fact]
    public async Task Confirm_ByAnotherAdmin_ReadsAsNotFound_AndLeavesTheProposal()
    {
        var w = await SeedAsync();
        Guid id = await ProposeApprovalAsync(w);

        var result = await Service().ConfirmAsync(w.OtherAdmin, id);

        result.Outcome.Should().Be(PendingAdminActionOutcome.NotFound);
        (await IssueAsync(w.Issue.Id)).Status.Should().Be(IssueStatus.Submitted);
        (await Service().ConfirmAsync(w.Admin, id)).Outcome.Should().Be(PendingAdminActionOutcome.Applied);
    }

    [Fact]
    public async Task Confirm_AnUnknownId_IsNotFound()
    {
        var w = await SeedAsync();

        (await Service().ConfirmAsync(w.Admin, Guid.NewGuid())).Outcome.Should().Be(PendingAdminActionOutcome.NotFound);
    }

    [Fact]
    public async Task Confirm_AfterExpiry_IsExpired_AndChangesNothing()
    {
        var w = await SeedAsync();
        Guid id = await ProposeApprovalAsync(w);
        using (var ctx = _dbFactory.CreateContext())
        {
            var row = await ctx.McpPendingAdminActions.FirstAsync(a => a.Id == id);
            row.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
            await ctx.SaveChangesAsync();
        }

        var result = await Service().ConfirmAsync(w.Admin, id);

        result.Outcome.Should().Be(PendingAdminActionOutcome.Expired);
        (await IssueAsync(w.Issue.Id)).Status.Should().Be(IssueStatus.Submitted);
    }

    [Fact]
    public async Task Confirm_AfterCancel_IsAlreadyResolved()
    {
        var w = await SeedAsync();
        Guid id = await ProposeApprovalAsync(w);

        var cancelled = await Service().CancelAsync(w.Admin, id);
        var confirmed = await Service().ConfirmAsync(w.Admin, id);
        var cancelledAgain = await Service().CancelAsync(w.Admin, id);

        cancelled.Outcome.Should().Be(PendingAdminActionOutcome.Cancelled);
        confirmed.Outcome.Should().Be(PendingAdminActionOutcome.AlreadyResolved);
        cancelledAgain.Outcome.Should().Be(PendingAdminActionOutcome.AlreadyResolved);
        (await IssueAsync(w.Issue.Id)).Status.Should().Be(IssueStatus.Submitted);
    }

    [Fact]
    public async Task Cancel_ByAnotherAdmin_ReadsAsNotFound()
    {
        var w = await SeedAsync();
        Guid id = await ProposeApprovalAsync(w);

        (await Service().CancelAsync(w.OtherAdmin, id)).Outcome.Should().Be(PendingAdminActionOutcome.NotFound);
        (await PendingAsync(id)).CanceledAt.Should().BeNull();
    }

    // ── The issue moved on after the proposal ──

    [Fact]
    public async Task Confirm_AfterTheOwnerEditedTheIssue_DoesNothing()
    {
        var w = await SeedAsync();
        Guid id = await ProposeApprovalAsync(w);

        // The owner edits through the real edit path: the issue stays Submitted, only its content
        // and UpdatedAt change, which is exactly what a status-only check would miss.
        var moderation = new Mock<IContentModerationService>();
        moderation.Setup(m => m.ModerateContentAsync(It.IsAny<string>())).ReturnsAsync(new ContentModerationResponse { IsAllowed = true });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var issues = new IssueService(Mock.Of<ILogger<IssueService>>(), _dbFactory.CreateContext(), Mock.Of<IGamificationService>(), cache,
            Mock.Of<IActivityService>(), Mock.Of<INotificationService>(), Mock.Of<IAdminNotifier>(), moderation.Object);
        var edit = await issues.UpdateIssueAsync(w.Issue.Id, new UpdateIssueRequest
        {
            Title = "Conținut schimbat după propunere",
            Description = w.Issue.Description,
            Category = w.Issue.Category,
            Address = w.Issue.Address,
            District = w.Issue.District ?? string.Empty,
            Latitude = w.Issue.Latitude,
            Longitude = w.Issue.Longitude,
            Resubmit = true,
            ExpectedUpdatedAt = w.Issue.UpdatedAt
        }, w.Author.SupabaseUserId);
        edit.Outcome.Should().Be(UpdateIssueOutcome.Success);

        var result = await Service().ConfirmAsync(w.Admin, id);

        result.Outcome.Should().Be(PendingAdminActionOutcome.IssueChanged);
        Issue after = await IssueAsync(w.Issue.Id);
        after.Status.Should().Be(IssueStatus.Submitted);
        after.Title.Should().Be("Conținut schimbat după propunere");
        (await PendingAsync(id)).Outcome.Should().Be("issue_changed");
        var retry = await Service().ConfirmAsync(w.Admin, id);
        retry.Outcome.Should().Be(PendingAdminActionOutcome.AlreadyResolved,
            "a proposal is used up by its confirm even when the decision did not go through");
        retry.Message.Should().Contain("did not apply", "a retry must not read as though the decision was made");
    }

    [Fact]
    public async Task Confirm_AfterAnotherAdminDecidedFirst_DoesNothing()
    {
        var w = await SeedAsync();
        Guid id = await ProposeApprovalAsync(w);
        var otherAdminService = new AdminService(Mock.Of<ILogger<AdminService>>(), _dbFactory.CreateContext(),
            Mock.Of<IGamificationService>(), Mock.Of<IActivityService>(), Mock.Of<INotificationService>());
        (await otherAdminService.RejectIssueAsync(w.Issue.Id, new RejectIssueRequest { Reason = "Duplicat" }, w.OtherAdmin.SupabaseUserId))
            .Success.Should().BeTrue();

        var result = await Service().ConfirmAsync(w.Admin, id);

        result.Outcome.Should().Be(PendingAdminActionOutcome.IssueChanged);
        (await IssueAsync(w.Issue.Id)).Status.Should().Be(IssueStatus.Rejected);
    }

    [Fact]
    public async Task Propose_OnAnEditOfAPublishedIssue_FlagsTheReReview()
    {
        var w = await SeedAsync();
        Guid first = await ProposeApprovalAsync(w);
        (await Service().ConfirmAsync(w.Admin, first)).Outcome.Should().Be(PendingAdminActionOutcome.Applied);
        using (var ctx = _dbFactory.CreateContext())
        {
            var issue = await ctx.Issues.FirstAsync(i => i.Id == w.Issue.Id);
            issue.Status = IssueStatus.Submitted;
            issue.UpdatedAt = DateTime.UtcNow;
            await ctx.SaveChangesAsync();
        }

        var result = await Service().ProposeAsync(w.Admin, McpPendingAdminActionType.Approve, w.Issue.Id, await VersionAsync(w.Issue.Id), null, null, default);

        result.Proposal!.IsReReview.Should().BeTrue();
        result.Proposal.WhatHappens.Should().Contain("already published");
    }
}
