namespace Civiti.Domain.Entities;

/// <summary>
/// One admin's opt-in to the admin tools on Civiti.Mcp (auth-design.md §9.1). No row means off.
/// <para>
/// A separate table rather than a column on <see cref="UserProfile"/>: Railway starts Civiti.Mcp
/// and Civiti.Auth alongside Civiti.Api, which runs the migrations, so for a short while the new
/// code can run against the old schema. A new column on <c>UserProfiles</c> would make every
/// profile query in those hosts fail in that window, sign-in included; a new table only affects
/// the code that reads it, which is the admin gate, and that fails closed.
/// </para>
/// <para>
/// Never written through MCP. Civiti.Api's admin endpoint sets it, and turning it off also revokes
/// the user's admin-scoped MCP sessions.
/// </para>
/// </summary>
public class McpAdminAccess
{
    public Guid UserProfileId { get; set; }

    public bool Enabled { get; set; }

    public DateTime UpdatedAt { get; set; }

    /// <summary>The admin who last changed it. Equal to <see cref="UserProfileId"/> for an opt-in.</summary>
    public Guid? UpdatedByUserProfileId { get; set; }
}
