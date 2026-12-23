using System.Threading.Channels;
using Civiti.Application.Email.Models;
using Civiti.Application.Push.Models;
using Civiti.Application.Services;
using Civiti.Infrastructure.Configuration;
using Civiti.Infrastructure.Email.Templates;
using Civiti.Infrastructure.Services;
using Civiti.Tests.Helpers;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Moq;

namespace Civiti.Tests.Services;

public class NotificationServiceTests : IDisposable
{
    private readonly TestDbContextFactory _dbFactory = new();

    public void Dispose() => _dbFactory.Dispose();

    [Fact]
    public async Task ChangesRequested_Email_Should_Link_To_The_Edit_Page()
    {
        var author = TestDataBuilder.CreateUser();
        author.IssueUpdatesEnabled = true;
        var issue = TestDataBuilder.CreateIssue(userId: author.Id);
        var templates = new Mock<IEmailTemplateService>();
        templates.Setup(t => t.Render(It.IsAny<EmailNotificationType>(), It.IsAny<Dictionary<string, string>>()))
            .Returns(("subject", "body"));
        using var cache = new MemoryCache(new MemoryCacheOptions());

        await new NotificationService(
                Mock.Of<ILogger<NotificationService>>(), templates.Object,
                Channel.CreateUnbounded<EmailNotification>().Writer,
                Channel.CreateUnbounded<PushNotificationMessage>().Writer,
                new ResendConfiguration { FrontendBaseUrl = "https://civiti.ro" }, cache, _dbFactory.CreateContext())
            .NotifyChangesRequestedAsync(issue, author, "Add a photo");

        templates.Verify(t => t.Render(
            EmailNotificationType.ChangesRequested,
            It.Is<Dictionary<string, string>>(d =>
                d[EmailDataKeys.CtaUrl] == $"https://civiti.ro/edit-issue/{issue.Id}")), Times.Once);
    }
}
