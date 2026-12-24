using Civiti.Domain.Entities;
using Civiti.Infrastructure.Services.Claude;
using Civiti.Tests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Civiti.Tests.Services;

/// <summary>
/// The daily count against a real (SQLite) table. SQLite shares the upsert syntax with Postgres, but
/// one connection cannot show parallel requests; the statement being a single one is what covers them.
/// </summary>
public class PhotoDraftUsageStoreTests : IDisposable
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);

    private readonly TestDbContextFactory _dbFactory = new();

    public void Dispose() => _dbFactory.Dispose();

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private async Task<Guid> SeedUserAsync()
    {
        var user = TestDataBuilder.CreateUser();
        await using var ctx = _dbFactory.CreateContext();
        ctx.UserProfiles.Add(user);
        await ctx.SaveChangesAsync();
        return user.Id;
    }

    private async Task<bool> TryCountAsync(Guid userId, DateTimeOffset now, int limit = 3)
    {
        await using var ctx = _dbFactory.CreateContext();
        return await new PhotoDraftUsageStore(ctx, new FixedClock(now)).TryCountAsync(userId, limit);
    }

    private async Task<PhotoDraftUsage?> GetRowAsync(Guid userId)
    {
        await using var ctx = _dbFactory.CreateContext();
        return await ctx.PhotoDraftUsage.AsNoTracking().SingleOrDefaultAsync(u => u.UserProfileId == userId);
    }

    [Fact]
    public async Task TryCountAsync_StopsAtTheLimit_AndDoesNotCountRefusedRequests()
    {
        var userId = await SeedUserAsync();

        List<bool> results = [];
        for (var i = 0; i < 5; i++)
        {
            results.Add(await TryCountAsync(userId, Noon));
        }

        results.Should().Equal(true, true, true, false, false);
        (await GetRowAsync(userId))!.Count.Should().Be(3);
    }

    [Fact]
    public async Task TryCountAsync_CountsEachUserApart()
    {
        var first = await SeedUserAsync();
        var second = await SeedUserAsync();

        (await TryCountAsync(first, Noon, limit: 1)).Should().BeTrue();
        (await TryCountAsync(first, Noon, limit: 1)).Should().BeFalse();
        (await TryCountAsync(second, Noon, limit: 1)).Should().BeTrue();
    }

    [Fact]
    public async Task TryCountAsync_StartsAgainAtMidnightInRomania_InTheSameRow()
    {
        var userId = await SeedUserAsync();
        (await TryCountAsync(userId, Noon, limit: 1)).Should().BeTrue();

        // 23:59 in Bucharest in winter, then 00:01.
        (await TryCountAsync(userId, new DateTimeOffset(2026, 12, 23, 21, 59, 0, TimeSpan.Zero), limit: 1)).Should().BeFalse();
        (await TryCountAsync(userId, new DateTimeOffset(2026, 12, 23, 22, 1, 0, TimeSpan.Zero), limit: 1)).Should().BeTrue();

        PhotoDraftUsage? row = await GetRowAsync(userId);
        row!.Day.Should().Be(new DateOnly(2026, 12, 24));
        row.Count.Should().Be(1);
    }

    [Fact]
    public async Task TryCountAsync_FollowsSummerTime()
    {
        var userId = await SeedUserAsync();

        // 21:30 UTC is already 00:30 of the next day in summer.
        await TryCountAsync(userId, new DateTimeOffset(2026, 7, 1, 21, 30, 0, TimeSpan.Zero));

        (await GetRowAsync(userId))!.Day.Should().Be(new DateOnly(2026, 7, 2));
    }

    [Fact]
    public async Task TryCountAsync_WhenAnotherRequestCrossedMidnightFirst_DoesNotGoBackADay()
    {
        var userId = await SeedUserAsync();
        await TryCountAsync(userId, new DateTimeOffset(2026, 12, 23, 22, 0, 1, TimeSpan.Zero), limit: 1);

        (await TryCountAsync(userId, new DateTimeOffset(2026, 12, 23, 21, 59, 59, TimeSpan.Zero), limit: 1)).Should().BeFalse();

        (await GetRowAsync(userId))!.Day.Should().Be(new DateOnly(2026, 12, 24));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task TryCountAsync_WithoutAPositiveLimit_AllowsNothing(int limit)
    {
        var userId = await SeedUserAsync();

        (await TryCountAsync(userId, Noon, limit)).Should().BeFalse();
        (await GetRowAsync(userId)).Should().BeNull();
    }
}
