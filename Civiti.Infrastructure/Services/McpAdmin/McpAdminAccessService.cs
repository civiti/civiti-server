using Civiti.Application.Services;
using Civiti.Domain.Entities;
using Civiti.Domain.Time;
using Civiti.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Civiti.Infrastructure.Services.McpAdmin;

/// <inheritdoc />
public sealed class McpAdminAccessReader(CivitiDbContext context) : IMcpAdminAccessReader
{
    public Task<bool> IsEnabledAsync(Guid userProfileId, CancellationToken cancellationToken = default) =>
        context.McpAdminAccess
            .AsNoTracking()
            .AnyAsync(a => a.UserProfileId == userProfileId && a.Enabled, cancellationToken);
}

/// <inheritdoc />
public sealed class McpAdminAccessService(
    CivitiDbContext context,
    McpAdminSessionRevoker revoker) : IMcpAdminAccessService
{
    public async Task<bool?> GetAsync(string targetSupabaseUserId, CancellationToken cancellationToken = default)
    {
        Guid? targetId = await FindProfileIdAsync(targetSupabaseUserId, cancellationToken);
        if (targetId is null)
        {
            return null;
        }

        return await context.McpAdminAccess
            .AsNoTracking()
            .AnyAsync(a => a.UserProfileId == targetId && a.Enabled, cancellationToken);
    }

    public async Task<McpAdminAccessChange> SetAsync(
        string actorSupabaseUserId,
        string targetSupabaseUserId,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        Guid? actorId = await FindProfileIdAsync(actorSupabaseUserId, cancellationToken);
        if (actorId is null)
        {
            return new McpAdminAccessChange(McpAdminAccessChangeOutcome.ActorNotFound, false, 0);
        }

        Guid? targetId = await FindProfileIdAsync(targetSupabaseUserId, cancellationToken);
        if (targetId is null)
        {
            return new McpAdminAccessChange(McpAdminAccessChangeOutcome.TargetNotFound, false, 0);
        }

        McpAdminAccess? row = await context.McpAdminAccess
            .FirstOrDefaultAsync(a => a.UserProfileId == targetId, cancellationToken);

        if (enabled && targetId != actorId)
        {
            return new McpAdminAccessChange(McpAdminAccessChangeOutcome.CannotEnableForAnotherUser, row?.Enabled ?? false, 0);
        }

        if (row is null)
        {
            row = new McpAdminAccess { UserProfileId = targetId.Value };
            context.McpAdminAccess.Add(row);
        }

        row.Enabled = enabled;
        row.UpdatedAt = UtcTimestamp.Now();
        row.UpdatedByUserProfileId = actorId;
        await context.SaveChangesAsync(cancellationToken);

        // Revoke on every switch-off, not only on a true→false change: a repeated call is how an
        // operator makes sure, and revoking already-revoked sessions is a no-op.
        McpRevocation revoked = enabled
            ? new McpRevocation(0, 0)
            : await revoker.RevokeForUserAsync(targetSupabaseUserId, McpAdminSessionRevoker.AdminAccessDisabledReason, cancellationToken);

        return new McpAdminAccessChange(McpAdminAccessChangeOutcome.Success, enabled, revoked.Sessions, revoked.Authorizations);
    }

    private Task<Guid?> FindProfileIdAsync(string supabaseUserId, CancellationToken cancellationToken) =>
        context.UserProfiles
            .AsNoTracking()
            .Where(u => u.SupabaseUserId == supabaseUserId)
            .Select(u => (Guid?)u.Id)
            .FirstOrDefaultAsync(cancellationToken);
}
