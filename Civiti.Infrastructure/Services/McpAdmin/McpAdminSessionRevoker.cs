using Civiti.Domain.Entities;
using Civiti.Domain.Time;
using Civiti.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OpenIddict.Abstractions;

namespace Civiti.Infrastructure.Services.McpAdmin;

/// <summary>
/// Ends admin-scoped MCP sessions: stamps <see cref="McpSession.RevokedAt"/> and revokes the
/// session's refresh token, so the client's next refresh fails.
/// <para>
/// Shared by the two places that do this: Civiti.Api's kill-switch, when an admin's MCP access is
/// switched off, and Civiti.Auth's five-minute sweep, which catches anything the kill-switch did
/// not (a direct database change during an incident, a deleted profile).
/// </para>
/// <para>
/// This stops refreshes only. An access token that was already issued stays valid until it
/// expires, up to 15 minutes, because Civiti.Mcp validates tokens without asking Civiti.Auth. The
/// cut-off that takes effect at once is the admin gate in Civiti.Mcp, which reads the opt-in from
/// the database on every call.
/// </para>
/// </summary>
public sealed class McpAdminSessionRevoker(
    CivitiDbContext context,
    IOpenIddictTokenManager tokenManager,
    ILogger<McpAdminSessionRevoker> logger)
{
    public const string AdminAccessDisabledReason = "mcp_admin_disabled";

    public static readonly string[] AdminScopes = ["civiti.admin.read", "civiti.admin.write"];

    /// <summary>Revokes every active admin-scoped session of one user. Returns how many.</summary>
    public async Task<int> RevokeForUserAsync(string supabaseUserId, string reason, CancellationToken cancellationToken)
    {
        List<McpSession> sessions = await ActiveAdminSessions()
            .Where(s => s.SupabaseUserId == supabaseUserId)
            .ToListAsync(cancellationToken);

        return await RevokeAsync(sessions, reason, cancellationToken);
    }

    /// <summary>
    /// Revokes every active admin-scoped session whose user is no longer opted in: the flag is
    /// off or missing, or the profile is gone or deleted. Reads only the database, so it is safe
    /// to run when Supabase is unreachable. Returns how many.
    /// </summary>
    public async Task<int> RevokeWithoutAdminAccessAsync(CancellationToken cancellationToken)
    {
        List<McpSession> sessions = await ActiveAdminSessions()
            .Where(s => !context.UserProfiles
                .IgnoreQueryFilters()
                .Any(u => u.SupabaseUserId == s.SupabaseUserId
                    && !u.IsDeleted
                    && context.McpAdminAccess.Any(a => a.UserProfileId == u.Id && a.Enabled)))
            .ToListAsync(cancellationToken);

        return await RevokeAsync(sessions, AdminAccessDisabledReason, cancellationToken);
    }

    private IQueryable<McpSession> ActiveAdminSessions() =>
        context.McpSessions.Where(s => s.RevokedAt == null
            && AdminScopes.Any(scope => s.ScopesGranted.Contains(scope)));

    private async Task<int> RevokeAsync(List<McpSession> sessions, string reason, CancellationToken cancellationToken)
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
