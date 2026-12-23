using Civiti.Application.Requests.Activity;
using Civiti.Domain.Entities;
using Civiti.Infrastructure.Services;
using Civiti.Tests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;

namespace Civiti.Tests.Services;

public class ActivityServiceTests : IDisposable
{
    private readonly TestDbContextFactory _dbFactory = new();

    public void Dispose() => _dbFactory.Dispose();

    [Fact]
    public async Task RecordActivity_Should_Record_On_Issue_Of_Deleted_Author()
    {
        var author = TestDataBuilder.CreateUser();
        author.IsDeleted = true;
        var actor = TestDataBuilder.CreateUser(displayName: "Commenter");
        var issue = TestDataBuilder.CreateIssue(userId: author.Id);
        using (var ctx = _dbFactory.CreateContext())
        {
            ctx.UserProfiles.AddRange(author, actor);
            ctx.Issues.Add(issue);
            await ctx.SaveChangesAsync();
        }

        await new ActivityService(Mock.Of<ILogger<ActivityService>>(), _dbFactory.CreateContext())
            .RecordActivityAsync(ActivityType.NewComment, issue.Id, actor.Id);

        using var verifyCtx = _dbFactory.CreateContext();
        var activity = await verifyCtx.Activities.SingleAsync();
        activity.IssueId.Should().Be(issue.Id);
        activity.ActorDisplayName.Should().Be("Commenter");
    }

    [Fact]
    public async Task Feeds_Should_Hide_A_Deleted_Actors_Name_Even_When_The_Activity_Still_Holds_It()
    {
        var owner = TestDataBuilder.CreateUser();
        var deleted = TestDataBuilder.CreateUser(displayName: "Deleted User");
        deleted.IsDeleted = true;
        var active = TestDataBuilder.CreateUser(displayName: "Other User");
        var issue = TestDataBuilder.CreateIssue(userId: owner.Id, status: IssueStatus.Active);
        using (var ctx = _dbFactory.CreateContext())
        {
            ctx.UserProfiles.AddRange(owner, deleted, active);
            ctx.Issues.Add(issue);
            foreach (var (actorId, name) in new[] { (deleted.Id, "Real Name"), (active.Id, "Other User") })
            {
                ctx.Activities.Add(new Activity
                {
                    Type = ActivityType.NewComment,
                    IssueId = issue.Id,
                    IssueOwnerUserId = owner.Id,
                    ActorUserId = actorId,
                    ActorDisplayName = name
                });
            }
            await ctx.SaveChangesAsync();
        }

        var service = new ActivityService(Mock.Of<ILogger<ActivityService>>(), _dbFactory.CreateContext());
        var publicFeed = await service.GetRecentActivitiesAsync(new GetActivitiesRequest());
        var ownerFeed = await service.GetUserActivitiesAsync(owner.Id, new GetActivitiesRequest());

        publicFeed.Items.Select(a => a.ActorDisplayName).Should().BeEquivalentTo("Deleted User", "Other User");
        ownerFeed.Items.Select(a => a.ActorDisplayName).Should().BeEquivalentTo("Deleted User", "Other User");
    }
}
