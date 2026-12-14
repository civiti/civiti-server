using System.ComponentModel.DataAnnotations;

namespace Civiti.Application.Requests.Admin;

/// <summary>
/// Switches a user's access to the admin tools on Civiti.Mcp on or off.
/// An admin can switch it on only for themselves; any admin can switch anyone's off, which also
/// revokes that user's admin-scoped MCP sessions.
/// </summary>
public class SetMcpAdminAccessRequest
{
    /// <example>false</example>
    [Required]
    public bool? Enabled { get; set; }
}
