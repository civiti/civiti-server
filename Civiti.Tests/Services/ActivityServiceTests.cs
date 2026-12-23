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
}
