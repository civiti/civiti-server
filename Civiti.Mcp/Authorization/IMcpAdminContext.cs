namespace Civiti.Mcp.Authorization;

/// <summary>
/// The one gate every admin tool calls before doing anything (auth-design.md §9). No admin tool
/// checks anything itself, and nothing else in Civiti.Mcp grants admin rights.
/// <para>
/// A call passes only when ALL of these hold, checked in this order:
/// <list type="number">
///   <item>the request is authenticated (<c>unauthenticated</c>);</item>
///   <item>the token carries the scope the tool needs, <c>civiti.admin.read</c> or
///         <c>civiti.admin.write</c> (<c>missing_scope</c>);</item>
///   <item>the token has a <c>sub</c> (<c>missing_subject</c>);</item>
///   <item>the token's role claim is <c>admin</c> (<c>not_admin</c>);</item>
///   <item>a live Civiti profile matches the <c>sub</c> (<c>user_profile_missing</c>);</item>
///   <item>that profile's MCP admin opt-in is on, read from the database on every call
///         (<c>mcp_admin_disabled</c>);</item>
///   <item>the token has an issue time (<c>missing_issued_at</c>) no earlier than the moment the
///         opt-in was last switched on (<c>connected_before_switch_on</c>).</item>
/// </list>
/// The last checks make switching access off, and on again, take effect at once: an access token
/// that was already issued stays valid for up to 15 minutes, but every admin call re-reads the
/// opt-in and when it was last switched on.
/// </para>
/// <para>
/// Fails closed with the same <c>{ok: false, reason, message}</c> shape as the citizen gate. Each
/// message says what to do next; <c>missing_scope</c>, <c>mcp_admin_disabled</c> and
/// <c>connected_before_switch_on</c> point to the
/// civiti.ro page in <see cref="McpAdminContext.AdminAccessPageUrl"/>. Messages carry no user data.
/// </para>
/// </summary>
public interface IMcpAdminContext
{
    Task<CitizenAuthResult<AdminContext>> RequireAdminReadAsync(CancellationToken cancellationToken = default);

    Task<CitizenAuthResult<AdminContext>> RequireAdminWriteAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs the same checks for the <c>whoami</c> diagnostic, refusing nothing: whether an admin
    /// tool call from this token would pass, and if not the reason and message it would get.
    /// Returns null, without reading anything, when the token carries no admin scope, so a
    /// citizen token learns nothing about the account's role or opt-in.
    /// </summary>
    Task<AdminGateStatus?> DescribeAsync(CancellationToken cancellationToken = default);
}

/// <summary>What <see cref="IMcpAdminContext.DescribeAsync"/> found.</summary>
/// <param name="ToolsAvailable">True when an admin tool call for a scope the token has would pass.</param>
/// <param name="Reason">The gate's refusal reason, or null when the tools are available.</param>
/// <param name="Message">The gate's refusal message, word for word, or null.</param>
public sealed record AdminGateStatus(bool ToolsAvailable, string? Reason, string? Message);

/// <summary>An admin who passed <see cref="IMcpAdminContext"/>.</summary>
/// <param name="SupabaseUserId">JWT <c>sub</c>; what <c>IAdminService</c> takes as the admin id.</param>
/// <param name="InternalUserId">Civiti <c>UserProfile.Id</c>.</param>
/// <param name="ClientId">The OAuth client the token was issued to, when the token says; recorded in the audit trail.</param>
public sealed record AdminContext(string SupabaseUserId, Guid InternalUserId, string? ClientId);
