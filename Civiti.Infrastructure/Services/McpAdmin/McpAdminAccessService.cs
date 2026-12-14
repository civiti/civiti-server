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

        if (enabled && targetId != actorId)
        {
            bool current = await context.McpAdminAccess
                .AsNoTracking()
                .AnyAsync(a => a.UserProfileId == targetId && a.Enabled, cancellationToken);
            return new McpAdminAccessChange(McpAdminAccessChangeOutcome.CannotEnableForAnotherUser, current, 0);
        }

        await WriteAsync(targetId.Value, enabled, actorId.Value, cancellationToken);

        // Revoke on every switch-off, not only on a true→false change: a repeated call is how an
        // operator makes sure, and revoking already-revoked sessions is a no-op.
        McpRevocation revoked = enabled
            ? new McpRevocation(0, 0)
            : await revoker.RevokeForUserAsync(targetSupabaseUserId, McpAdminSessionRevoker.AdminAccessDisabledReason, cancellationToken);

        return new McpAdminAccessChange(McpAdminAccessChangeOutcome.Success, enabled, revoked.Sessions, revoked.Authorizations);
    }

    /// <summary>
    /// Stores the value unconditionally. A tracked load-then-assign would skip the column when the
    /// value assigned equals the one loaded, so a switch-off racing a switch-on could report
    /// success and leave access on. An UPDATE that always sets the value can't, and the last
    /// request wins. Without a row yet, insert one; if a concurrent request inserted it first, the
    /// insert fails on the key and the update runs again.
    /// </summary>
    private async Task WriteAsync(Guid targetId, bool enabled, Guid actorId, CancellationToken cancellationToken)
    {
        DateTime now = UtcTimestamp.Now();
        if (await UpdateAsync() > 0)
        {
            return;
        }

        context.McpAdminAccess.Add(new McpAdminAccess
        {
            UserProfileId = targetId,
            Enabled = enabled,
            UpdatedAt = now,
            UpdatedByUserProfileId = actorId
        });

        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            context.ChangeTracker.Clear();
            if (await UpdateAsync() == 0)
            {
                throw;
            }
        }

        Task<int> UpdateAsync() => context.McpAdminAccess
            .Where(a => a.UserProfileId == targetId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.Enabled, enabled)
                .SetProperty(a => a.UpdatedAt, now)
                .SetProperty(a => a.UpdatedByUserProfileId, (Guid?)actorId), cancellationToken);
    }

    private Task<Guid?> FindProfileIdAsync(string supabaseUserId, CancellationToken cancellationToken) =>
        context.UserProfiles
            .AsNoTracking()
            .Where(u => u.SupabaseUserId == supabaseUserId)
            .Select(u => (Guid?)u.Id)
            .FirstOrDefaultAsync(cancellationToken);
}
