namespace Civiti.Domain.Entities;

/// <summary>
/// Where an <see cref="AdminAction"/> came from, when it was not the web admin: today only
/// Civiti.Mcp, with the OAuth client and the proposal it executed. No row means the web admin.
/// <para>
/// A separate table rather than columns on <c>AdminActions</c>, for the deploy-order reason given
/// on <see cref="McpAdminAccess"/>: while Civiti.Mcp or Civiti.Auth run new code against an
/// unmigrated database, a new <c>AdminActions</c> column would break every admin action insert,
/// owner edits included.
/// </para>
/// </summary>
public class AdminActionOrigin
{
    public Guid AdminActionId { get; set; }

    /// <summary><c>mcp</c>.</summary>
    public string Source { get; set; } = string.Empty;

    public string? ClientId { get; set; }

    /// <summary>The <see cref="McpPendingAdminAction"/> whose confirm produced this action.</summary>
    public Guid? PendingActionId { get; set; }
}
