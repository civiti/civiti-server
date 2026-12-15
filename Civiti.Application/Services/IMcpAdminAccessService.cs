namespace Civiti.Application.Services;

/// <summary>
/// Reads an admin's opt-in to the admin tools on Civiti.Mcp. The MCP admin gate calls this on
/// every admin tool call, uncached, so turning access off takes effect on the next call.
/// </summary>
public interface IMcpAdminAccessReader
{
    /// <summary>True only when an enabled row exists for this profile.</summary>
    Task<bool> IsEnabledAsync(Guid userProfileId, CancellationToken cancellationToken = default);

    /// <summary>
    /// True only when a live, non-deleted profile with this Supabase id has access switched on.
    /// This is the same test the five-minute sweep uses to decide whom to revoke, so Civiti.Auth's
    /// consent page and <c>/authorize</c> can never let through a grant the sweep would revoke.
    /// </summary>
    Task<bool> IsEnabledForSupabaseUserAsync(string supabaseUserId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Reads and changes an admin's opt-in to the admin tools on Civiti.Mcp (auth-design.md §9.1).
/// Lives in Civiti.Api only: switching access off revokes the user's admin-scoped MCP sessions,
/// which needs OpenIddict's token manager.
/// </summary>
public interface IMcpAdminAccessService
{
    /// <summary>Null when no (non-deleted) profile has this Supabase id.</summary>
    Task<bool?> GetAsync(string targetSupabaseUserId, CancellationToken cancellationToken = default);

    /// <summary>
    /// An admin may switch access on only for themselves, so nobody is opted in to agent-driven
    /// moderation by someone else. Any admin may switch anyone's access off: that is the
    /// kill-switch for a compromised or departing colleague. Switching off revokes every active
    /// admin-scoped MCP session the target holds, in the same call. Switching on from off does
    /// the same, before access is stored as on, so no admin grant approved while access was off
    /// can refresh afterwards. Neither ends an access token already issued: it stays valid until it
    /// expires, up to 15 minutes, and the MCP admin gate checks only this switch, so such a token
    /// passes again once access is on.
    /// </summary>
    Task<McpAdminAccessChange> SetAsync(
        string actorSupabaseUserId,
        string targetSupabaseUserId,
        bool enabled,
        CancellationToken cancellationToken = default);
}

public enum McpAdminAccessChangeOutcome
{
    Success,
    ActorNotFound,
    TargetNotFound,

    /// <summary>Only the admin concerned can switch their own access on.</summary>
    CannotEnableForAnotherUser
}

/// <param name="Outcome">Whether the change was made.</param>
/// <param name="Enabled">The stored value after the call (on failure, the value it still has).</param>
/// <param name="RevokedSessions">Admin-scoped MCP session rows marked revoked by the change (switching off, or switching on from off).</param>
/// <param name="RevokedAuthorizations">Admin-scoped OAuth authorizations revoked, each with all its tokens.</param>
public sealed record McpAdminAccessChange(McpAdminAccessChangeOutcome Outcome, bool Enabled, int RevokedSessions, int RevokedAuthorizations = 0);
