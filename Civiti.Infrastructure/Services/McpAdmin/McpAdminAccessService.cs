using Civiti.Application.Services;
using Civiti.Domain.Entities;
using Civiti.Domain.Time;
using Civiti.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Civiti.Infrastructure.Services.McpAdmin;

/// <inheritdoc />
public sealed class McpAdminAccessReader(CivitiDbContext context) : IMcpAdminAccessReader
{
    public Task<DateTime?> EnabledSinceAsync(Guid userProfileId, CancellationToken cancellationToken = default) =>
        context.McpAdminAccess
            .AsNoTracking()
            .Where(a => a.UserProfileId == userProfileId && a.Enabled)
            .Select(a => (DateTime?)a.UpdatedAt)
            .FirstOrDefaultAsync(cancellationToken);

    public Task<bool> IsEnabledForSupabaseUserAsync(string supabaseUserId, CancellationToken cancellationToken = default) =>
        McpAdminAccessQueries.OptedInSupabaseUserIds(context).AnyAsync(id => id == supabaseUserId, cancellationToken);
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

        McpRevocation revoked;
        if (enabled)
        {
            // Here the actor is the target. Switching on from off is a full reset of the user's
            // admin connections. A grant approved while access was off, for example from an
            // /authorize link someone else started and forwarded, or one approved before an earlier
            // switch-off, must not work once access is on:
            // - its refresh tokens: revoked here, because the sweep spares everyone who is opted in;
            // - its access tokens: the write stamps UpdatedAt, and the MCP admin gate refuses any
            //   admin-scoped token issued before that time (McpAdminContext).
            // The revoke runs before the write, so if it fails nothing is stored and access stays
            // off. Switching on when access is already on writes nothing: it revokes nothing and
            // keeps UpdatedAt, so a repeated call doesn't end the admin's live connections. If a
            // switch-off lands between the read and here, it wins, which fails safe.
            bool alreadyOn = await McpAdminAccessQueries.OptedInSupabaseUserIds(context)
                .AnyAsync(id => id == targetSupabaseUserId, cancellationToken);
            if (alreadyOn)
            {
                return new McpAdminAccessChange(McpAdminAccessChangeOutcome.Success, true, 0, 0);
            }

            revoked = await revoker.RevokeForUserAsync(targetSupabaseUserId, McpAdminSessionRevoker.AdminAccessEnabledResetReason, cancellationToken);
            await WriteAsync(targetId.Value, enabled, actorId.Value, cancellationToken);
        }
        else
        {
            await WriteAsync(targetId.Value, enabled, actorId.Value, cancellationToken);

            // Revoke on every switch-off, not only on a true→false change: a repeated call is how an
            // operator makes sure, and revoking already-revoked sessions is a no-op.
            revoked = await revoker.RevokeForUserAsync(targetSupabaseUserId, McpAdminSessionRevoker.AdminAccessDisabledReason, cancellationToken);
        }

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
