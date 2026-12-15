using Civiti.Domain.Entities;
using Civiti.Domain.Time;
using Civiti.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;

namespace Civiti.Infrastructure.Services.McpAdmin;

/// <summary>
/// Ends a user's admin-capable MCP access: revokes every OpenIddict authorization of theirs that
/// carries an admin scope, together with all of its tokens, and stamps the matching
/// <see cref="McpSession"/> rows revoked.
/// <para>
/// Revoking by authorization rather than by the one refresh token an <see cref="McpSession"/> row
/// points at matters: that row is kept per user and client, so a second sign-in from the same
/// client starts a second token chain the row no longer links to. Every code grant gets its own
/// authorization, and every rotated refresh token keeps its authorization id, so revoking the
/// authorization ends all chains at once.
/// </para>
/// <para>
/// Shared by the places that do this: Civiti.Api's kill-switch, when an admin's MCP access is
/// switched off; Civiti.Api again when an admin switches their own access on from off, so a grant
/// approved while it was off can't keep refreshing once access is on; and Civiti.Auth's
/// five-minute sweep, which catches anything the kill-switch did not (a direct database change
/// during an incident, a deleted profile).
/// </para>
/// <para>
/// This stops refreshes only. An access token that was already issued stays valid until it
/// expires, up to 15 minutes, because Civiti.Mcp validates tokens without asking Civiti.Auth. The
/// cut-off that takes effect at once is the admin gate in Civiti.Mcp, which reads the opt-in from
/// the database on every call: it refuses admin calls while access is off, and after a switch-on
/// it refuses any admin-scoped token issued before that switch-on.
/// </para>
/// </summary>
public sealed class McpAdminSessionRevoker(
    CivitiDbContext context,
    IOpenIddictAuthorizationManager authorizationManager,
    IOpenIddictTokenManager tokenManager,
    ILogger<McpAdminSessionRevoker> logger)
{
    public const string AdminAccessDisabledReason = "mcp_admin_disabled";

    /// <summary>Reason stamped when switching access on from off closes the grants made while it was off.</summary>
    public const string AdminAccessEnabledResetReason = "mcp_admin_enabled_reset";

    public static readonly string[] AdminScopes = ["civiti.admin.read", "civiti.admin.write"];

    /// <summary>Revokes all admin-capable MCP access of one user.</summary>
    public async Task<McpRevocation> RevokeForUserAsync(string supabaseUserId, string reason, CancellationToken cancellationToken)
    {
        List<McpSession> sessions = await ActiveAdminSessions()
            .Where(s => s.SupabaseUserId == supabaseUserId)
            .ToListAsync(cancellationToken);

        var authorizations = await RevokeAdminAuthorizationsAsync(supabaseUserId, cancellationToken);
        var stamped = await StampAsync(sessions, reason, cancellationToken);
        return new McpRevocation(stamped, authorizations);
    }

    /// <summary>
    /// Revokes the admin-capable access of everyone who is not opted in (the flag is off or
    /// missing, or the profile is gone or deleted): their admin-scoped session rows, and every
    /// still-valid admin-scoped OpenIddict authorization they hold. Reads only the database, so it
    /// is safe to run when Supabase is unreachable.
    /// <para>
    /// The authorizations are found directly, not through the session rows: a row is kept per user
    /// and client and its scopes are replaced on each sign-in, so a later citizen-only sign-in
    /// hides an earlier admin grant that is still valid.
    /// </para>
    /// </summary>
    public async Task<McpRevocation> RevokeWithoutAdminAccessAsync(CancellationToken cancellationToken)
    {
        // The same test the consent page and /authorize use (McpAdminAccessQueries).
        IQueryable<string> optedInIds = McpAdminAccessQueries.OptedInSupabaseUserIds(context);

        List<McpSession> sessions = await ActiveAdminSessions()
            .Where(s => !optedInIds.Any(id => id == s.SupabaseUserId))
            .ToListAsync(cancellationToken);

        // OpenIddict stores an authorization's scopes as a JSON array of strings.
        List<string> grantHolders = await context.Set<OpenIddictEntityFrameworkCoreAuthorization>()
            .AsNoTracking()
            .Where(a => a.Status == OpenIddictConstants.Statuses.Valid
                && a.Subject != null
                && a.Scopes != null
                && (a.Scopes.Contains("\"civiti.admin.read\"") || a.Scopes.Contains("\"civiti.admin.write\"")))
            .Select(a => a.Subject!)
            .Distinct()
            .ToListAsync(cancellationToken);

        List<string> optedIn = await optedInIds
            .Where(id => grantHolders.Contains(id))
            .ToListAsync(cancellationToken);

        var authorizations = 0;
        foreach (var supabaseUserId in sessions.Select(s => s.SupabaseUserId)
            .Concat(grantHolders.Except(optedIn, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal))
        {
            authorizations += await RevokeAdminAuthorizationsAsync(supabaseUserId, cancellationToken);
        }

        var stamped = await StampAsync(sessions, AdminAccessDisabledReason, cancellationToken);
        return new McpRevocation(stamped, authorizations);
    }

    /// <summary>
    /// Revokes each still-valid authorization of the user that carries an admin scope, and every
    /// token issued under it. Returns how many authorizations were revoked.
    /// </summary>
    private async Task<int> RevokeAdminAuthorizationsAsync(string supabaseUserId, CancellationToken cancellationToken)
    {
        var adminAuthorizations = new List<object>();
        await foreach (object authorization in authorizationManager.FindBySubjectAsync(supabaseUserId, cancellationToken))
        {
            if (!await authorizationManager.HasStatusAsync(authorization, OpenIddictConstants.Statuses.Valid, cancellationToken))
            {
                continue;
            }

            var scopes = await authorizationManager.GetScopesAsync(authorization, cancellationToken);
            if (scopes.Any(scope => AdminScopes.Contains(scope, StringComparer.Ordinal)))
            {
                adminAuthorizations.Add(authorization);
            }
        }

        var revoked = 0;
        foreach (object authorization in adminAuthorizations)
        {
            var id = await authorizationManager.GetIdAsync(authorization, cancellationToken);
            if (await authorizationManager.TryRevokeAsync(authorization, cancellationToken))
            {
                revoked++;
            }

            if (id is not null)
            {
                await tokenManager.RevokeByAuthorizationIdAsync(id, cancellationToken);
            }

            logger.LogInformation("Revoked admin-scoped MCP authorization {AuthorizationId} of sub {Sub}", id, supabaseUserId);
        }

        return revoked;
    }

    private IQueryable<McpSession> ActiveAdminSessions() =>
        context.McpSessions.Where(s => s.RevokedAt == null
            && AdminScopes.Any(scope => s.ScopesGranted.Contains(scope)));

    /// <summary>
    /// Marks the session rows revoked, and revokes each row's linked refresh token too: a session
    /// from before authorizations were checked, or one whose authorization lookup failed, still
    /// loses the chain it points at.
    /// </summary>
    private async Task<int> StampAsync(List<McpSession> sessions, string reason, CancellationToken cancellationToken)
    {
        foreach (McpSession session in sessions)
        {
            session.RevokedAt = UtcTimestamp.Now();
            session.RevokedReason = reason;

            if (session.OpenIddictTokenId is null)
            {
                continue;
            }

            try
            {
                object? token = await tokenManager.FindByIdAsync(session.OpenIddictTokenId, cancellationToken);
                if (token is not null)
                {
                    await tokenManager.TryRevokeAsync(token, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // The session row is still marked revoked below. The refresh token may survive,
                // but the gate refuses the user regardless, because it reads the opt-in itself.
                logger.LogWarning(ex, "Could not revoke refresh token {TokenId} of MCP session {SessionId}",
                    session.OpenIddictTokenId, session.Id);
            }
        }

        if (sessions.Count > 0)
        {
            await context.SaveChangesAsync(cancellationToken);
            foreach (McpSession session in sessions)
            {
                logger.LogInformation("Revoked admin-scoped MCP session {SessionId} (sub {Sub}, reason {Reason})",
                    session.Id, session.SupabaseUserId, reason);
            }
        }

        return sessions.Count;
    }
}

/// <param name="Sessions">McpSession rows marked revoked.</param>
/// <param name="Authorizations">Admin-scoped OpenIddict authorizations revoked, with all their tokens.</param>
public sealed record McpRevocation(int Sessions, int Authorizations);
