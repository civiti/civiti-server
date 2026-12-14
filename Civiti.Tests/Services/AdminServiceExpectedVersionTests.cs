using System.Data.Common;
using Civiti.Application.Requests.Admin;
using Civiti.Application.Services;
using Civiti.Domain.Constants;
using Civiti.Domain.Entities;
using Civiti.Infrastructure.Services;
using Civiti.Tests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Moq;

namespace Civiti.Tests.Services;

/// <summary>
/// The optional <c>ExpectedUpdatedAt</c> precondition on moderation decisions, the conditional
/// claim rejection now takes, and the origin row an MCP decision leaves next to its audit entry.
/// </summary>
public class AdminServiceExpectedVersionTests : IDisposable
{
    private readonly TestDbContextFactory _dbFactory = new();

    public void Dispose() => _dbFactory.Dispose();

    private AdminService Service(params IInterceptor[] interceptors) => new(
        Mock.Of<ILogger<AdminService>>(), _dbFactory.CreateContext(interceptors),
        Mock.Of<IGamificationService>(), Mock.Of<IActivityService>(), Mock.Of<INotificationService>());

    private async Task<(UserProfile Admin, Issue Issue)> SeedAsync(IssueStatus status = IssueStatus.Submitted)
    {
        var admin = TestDataBuilder.CreateUser(displayName: "Admin");
        var author = TestDataBuilder.CreateUser();
        var issue = TestDataBuilder.CreateIssue(userId: author.Id, status: status);
        using var ctx = _dbFactory.CreateContext();
        ctx.UserProfiles.AddRange(admin, author);
        ctx.Issues.Add(issue);
        await ctx.SaveChangesAsync();
        return (admin, await ctx.Issues.AsNoTracking().FirstAsync(i => i.Id == issue.Id));
    }

    private async Task<Issue> ReloadAsync(Guid id)
    {
        using var ctx = _dbFactory.CreateContext();
        return await ctx.Issues.AsNoTracking().FirstAsync(i => i.Id == id);
    }

    private async Task<int> AdminActionCountAsync(Guid issueId)
    {
        using var ctx = _dbFactory.CreateContext();
        return await ctx.AdminActions.CountAsync(a => a.IssueId == issueId);
    }

    private static DateTime Stale(Issue issue) => issue.UpdatedAt.AddMinutes(-1);

    // ── A matching version goes through ──

    [Fact]
    public async Task Approve_WithTheCurrentVersion_Succeeds_AndRecordsTheOrigin()
    {
        var (admin, issue) = await SeedAsync();
        var pendingId = Guid.NewGuid();

        var result = await Service().ApproveIssueAsync(issue.Id,
            new ApproveIssueRequest { ExpectedUpdatedAt = issue.UpdatedAt },
            admin.SupabaseUserId, new AdminActionOriginInfo("mcp", "claude-code", pendingId));

        result.Success.Should().BeTrue();
        (await ReloadAsync(issue.Id)).Status.Should().Be(IssueStatus.Active);
        using var ctx = _dbFactory.CreateContext();
        AdminAction action = await ctx.AdminActions.SingleAsync(a => a.IssueId == issue.Id);
        AdminActionOrigin origin = await ctx.AdminActionOrigins.SingleAsync();
        origin.AdminActionId.Should().Be(action.Id);
        origin.Source.Should().Be("mcp");
        origin.ClientId.Should().Be("claude-code");
        origin.PendingActionId.Should().Be(pendingId);
    }

    [Fact]
    public async Task Approve_WithoutAnOrigin_LeavesNoOriginRow()
    {
        var (admin, issue) = await SeedAsync();

        (await Service().ApproveIssueAsync(issue.Id, new ApproveIssueRequest(), admin.SupabaseUserId)).Success.Should().BeTrue();

        using var ctx = _dbFactory.CreateContext();
        (await ctx.AdminActionOrigins.CountAsync()).Should().Be(0);
    }

    // ── A stale version changes nothing ──

    [Fact]
    public async Task Approve_WithAStaleVersion_ChangesNothing()
    {
        var (admin, issue) = await SeedAsync();

        var result = await Service().ApproveIssueAsync(issue.Id,
            new ApproveIssueRequest { ExpectedUpdatedAt = Stale(issue) }, admin.SupabaseUserId);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(ErrorCodes.IssueChangedSinceReview);
        (await ReloadAsync(issue.Id)).Status.Should().Be(IssueStatus.Submitted);
        (await AdminActionCountAsync(issue.Id)).Should().Be(0);
    }

    [Fact]
    public async Task Reject_WithAStaleVersion_ChangesNothing()
    {
        var (admin, issue) = await SeedAsync();

        var result = await Service().RejectIssueAsync(issue.Id,
            new RejectIssueRequest { Reason = "Duplicat", ExpectedUpdatedAt = Stale(issue) }, admin.SupabaseUserId);

        result.Code.Should().Be(ErrorCodes.IssueChangedSinceReview);
        (await ReloadAsync(issue.Id)).Status.Should().Be(IssueStatus.Submitted);
        (await AdminActionCountAsync(issue.Id)).Should().Be(0);
    }

    [Fact]
    public async Task RequestChanges_WithAStaleVersion_ChangesNothing()
    {
        var (admin, issue) = await SeedAsync();

        var result = await Service().RequestChangesAsync(issue.Id,
            new RequestChangesRequest { RequestedChanges = "O poză", ExpectedUpdatedAt = Stale(issue) }, admin.SupabaseUserId);

        result.Code.Should().Be(ErrorCodes.IssueChangedSinceReview);
        (await ReloadAsync(issue.Id)).Status.Should().Be(IssueStatus.Submitted);
    }

    [Fact]
    public async Task Approve_OfAnIssueNotAwaitingReview_CarriesTheNotReviewableCode()
    {
        var (admin, issue) = await SeedAsync(IssueStatus.Active);

        var result = await Service().ApproveIssueAsync(issue.Id, new ApproveIssueRequest(), admin.SupabaseUserId);

        result.Success.Should().BeFalse();
        result.Code.Should().Be(ErrorCodes.IssueNotReviewable);
    }

    // ── Changes that land between the read and the claim ──

    [Fact]
    public async Task Approve_AnEditLandingBetweenReadAndClaim_IsCaughtByTheClaim()
    {
        var (admin, issue) = await SeedAsync();
        var rival = new RivalWriteInterceptor("""UPDATE "Issues" SET "UpdatedAt" = '2031-01-01 00:00:00'""");

        var result = await Service(rival).ApproveIssueAsync(issue.Id,
            new ApproveIssueRequest { ExpectedUpdatedAt = issue.UpdatedAt }, admin.SupabaseUserId);

        rival.RowsChanged.Should().Be(1, "the test means nothing unless the rival really moved the row");
        result.Code.Should().Be(ErrorCodes.IssueChangedSinceReview);
        (await ReloadAsync(issue.Id)).Status.Should().Be(IssueStatus.Submitted);
        (await AdminActionCountAsync(issue.Id)).Should().Be(0);
    }

    [Fact]
    public async Task Reject_AnEditLandingBetweenReadAndClaim_IsCaughtByTheClaim()
    {
        var (admin, issue) = await SeedAsync();
        var rival = new RivalWriteInterceptor("""UPDATE "Issues" SET "UpdatedAt" = '2031-01-01 00:00:00'""");

        var result = await Service(rival).RejectIssueAsync(issue.Id,
            new RejectIssueRequest { Reason = "Duplicat", ExpectedUpdatedAt = issue.UpdatedAt }, admin.SupabaseUserId);

        rival.RowsChanged.Should().Be(1, "the test means nothing unless the rival really moved the row");
        result.Code.Should().Be(ErrorCodes.IssueChangedSinceReview);
        (await ReloadAsync(issue.Id)).Status.Should().Be(IssueStatus.Submitted);
        (await AdminActionCountAsync(issue.Id)).Should().Be(0);
    }

    [Fact]
    public async Task RequestChanges_AnEditLandingBetweenReadAndClaim_IsCaughtByTheClaim()
    {
        var (admin, issue) = await SeedAsync();
        var rival = new RivalWriteInterceptor("""UPDATE "Issues" SET "UpdatedAt" = '2031-01-01 00:00:00'""");

        var result = await Service(rival).RequestChangesAsync(issue.Id,
            new RequestChangesRequest { RequestedChanges = "O poză", ExpectedUpdatedAt = issue.UpdatedAt }, admin.SupabaseUserId);

        rival.RowsChanged.Should().Be(1, "the test means nothing unless the rival really moved the row");
        result.Code.Should().Be(ErrorCodes.IssueChangedSinceReview);
        (await ReloadAsync(issue.Id)).Status.Should().Be(IssueStatus.Submitted);
        (await AdminActionCountAsync(issue.Id)).Should().Be(0);
    }

    [Fact]
    public async Task Reject_LosingARaceToAnotherDecision_DoesNotOverwriteIt()
    {
        // Before this change rejection had no claim: it would have overwritten the approval.
        var (admin, issue) = await SeedAsync();
        var rival = new RivalWriteInterceptor($"""UPDATE "Issues" SET "Status" = {(int)IssueStatus.Active}""");

        var result = await Service(rival).RejectIssueAsync(issue.Id,
            new RejectIssueRequest { Reason = "Duplicat" }, admin.SupabaseUserId);

        rival.RowsChanged.Should().Be(1, "the test means nothing unless the rival really moved the row");
        result.Success.Should().BeFalse();
        result.Code.Should().Be(ErrorCodes.IssueNotReviewable);
        // The rival ran inside the service's transaction, so the service's rollback undid it as
        // well. What matters is that the rejection never landed.
        (await ReloadAsync(issue.Id)).Status.Should().NotBe(IssueStatus.Rejected);
        (await AdminActionCountAsync(issue.Id)).Should().Be(0);
    }

    /// <summary>Runs a competing write immediately before the service's own claim on the issue.</summary>
    private sealed class RivalWriteInterceptor(string rivalSql) : DbCommandInterceptor
    {
        public int? RowsChanged { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (RowsChanged is null && command.CommandText.Contains("UPDATE \"Issues\"")
                && command.CommandText.Contains("\"Status\""))
            {
                using DbCommand rival = command.Connection!.CreateCommand();
                rival.Transaction = command.Transaction;
                rival.CommandText = rivalSql;
                RowsChanged = rival.ExecuteNonQuery();
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
