using Civiti.Application.Services;
using Civiti.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Civiti.Infrastructure.Services.Claude;

/// <summary>
/// <see cref="IPhotoDraftUsageStore"/> backed by the PhotoDraftUsage table.
/// </summary>
public sealed class PhotoDraftUsageStore(CivitiDbContext context, TimeProvider clock) : IPhotoDraftUsageStore
{
    /// <inheritdoc />
    public async Task<bool> TryCountAsync(Guid userProfileId, int dailyLimit, CancellationToken cancellationToken = default)
    {
        // The insert below always passes for a user without a row, whatever the limit.
        if (dailyLimit < 1)
        {
            return false;
        }

        // Looked up here and not in a static field: a host without time zone data would then fail to
        // build the service, instead of failing this one call, which the caller handles.
        TimeZoneInfo romanianTime = TimeZoneInfo.FindSystemTimeZoneById("Europe/Bucharest");
        DateOnly today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), romanianTime).DateTime);

        // One statement, so the check and the count cannot be split by a parallel request: Postgres
        // locks the row and re-reads it before testing the WHERE. A row from an earlier day starts
        // again at 1. A row from a later day, written by a request that crossed midnight first, keeps
        // its day. When the WHERE fails nothing is written and no row is reported.
        var counted = await context.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO "PhotoDraftUsage" AS u ("UserProfileId", "Day", "Count")
             VALUES ({userProfileId}, {today}, 1)
             ON CONFLICT ("UserProfileId") DO UPDATE SET
                 "Count" = CASE WHEN u."Day" < excluded."Day" THEN 1 ELSE u."Count" + 1 END,
                 "Day" = CASE WHEN u."Day" < excluded."Day" THEN excluded."Day" ELSE u."Day" END
             WHERE u."Day" < excluded."Day" OR u."Count" < {dailyLimit}
             """,
            cancellationToken);

        return counted > 0;
    }
}
