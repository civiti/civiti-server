using Civiti.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Civiti.Infrastructure.Services.McpAdmin;

/// <summary>
/// The one definition of "opted in to the MCP admin tools" that everything deciding about admin
/// grants shares: the five-minute sweep, switching access on, the consent page and the last check
/// in <c>/authorize</c>. If they used different tests, a grant one of them let through could be one
/// another would revoke, or the reverse.
/// </summary>
internal static class McpAdminAccessQueries
{
    /// <summary>
    /// Supabase ids of live, non-deleted profiles that have an enabled <c>McpAdminAccess</c> row.
    /// Query filters are ignored so the deleted check is explicit here, not left to the soft-delete
    /// filter on <c>UserProfiles</c>.
    /// </summary>
    public static IQueryable<string> OptedInSupabaseUserIds(CivitiDbContext context) =>
        context.UserProfiles
            .IgnoreQueryFilters()
            .Where(u => !u.IsDeleted && context.McpAdminAccess.Any(a => a.UserProfileId == u.Id && a.Enabled))
            .Select(u => u.SupabaseUserId);
}
