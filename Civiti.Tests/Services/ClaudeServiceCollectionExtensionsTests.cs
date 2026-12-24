using System.Threading.RateLimiting;
using Civiti.Infrastructure.Configuration;
using Civiti.Infrastructure.Services.Claude;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Civiti.Tests.Services;

public class ClaudeServiceCollectionExtensionsTests
{
    private static ServiceProvider BuildProvider(out ClaudeConfiguration bound, Dictionary<string, string?>? settings = null)
    {
        ServiceCollection services = new();
        bound = services.AddClaudeEnhancement(new ConfigurationBuilder().AddInMemoryCollection(settings ?? []).Build());
        return services.BuildServiceProvider();
    }

    [Fact]
    public void AddClaudeEnhancement_KeepsTheTextAndPhotoLimitersApart()
    {
        using ServiceProvider provider = BuildProvider(out _);
        var user = Guid.NewGuid();
        var photos = provider.GetRequiredService<PhotoDraftRateLimiter>();
        var texts = provider.GetRequiredService<PartitionedRateLimiter<Guid>>();

        Enumerable.Range(0, 5).Select(_ => photos.TryAcquire(user)).Should().Equal(true, true, true, false, false);

        // The photo drafts above used none of the ten text requests.
        Enumerable.Range(0, 11).Count(_ => texts.AttemptAcquire(user).IsAcquired).Should().Be(10);
    }

    [Fact]
    public void AddClaudeEnhancement_ReadsThePhotoDraftSettings()
    {
        BuildProvider(out ClaudeConfiguration defaults).Dispose();
        BuildProvider(out ClaudeConfiguration custom, new Dictionary<string, string?>
        {
            ["Claude:PhotoDraftMaxTokens"] = "1",
            ["Claude:PhotoDraftTimeoutSeconds"] = "2",
            ["Claude:PhotoDraftRateLimitPerMinute"] = "3",
            ["Claude:PhotoDraftDailyLimit"] = "4"
        }).Dispose();

        (defaults.PhotoDraftMaxTokens, defaults.PhotoDraftTimeoutSeconds, defaults.PhotoDraftRateLimitPerMinute, defaults.PhotoDraftDailyLimit)
            .Should().Be((4096, 30, 3, 20));
        (custom.PhotoDraftMaxTokens, custom.PhotoDraftTimeoutSeconds, custom.PhotoDraftRateLimitPerMinute, custom.PhotoDraftDailyLimit)
            .Should().Be((1, 2, 3, 4));
    }
}
