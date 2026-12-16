using System.ComponentModel;
using System.Text.Json.Serialization;
using Civiti.Mcp.Authorization;
using ModelContextProtocol.Server;
using OpenIddict.Abstractions;

namespace Civiti.Mcp.Tools;

/// <summary>
/// Connection check, served on every mount: <c>/mcp</c>, <c>/mcp/admin</c> and <c>/mcp/public</c>.
/// Says whether the request is signed in and which Civiti scopes the token carries. Only on a token
/// that carries an admin scope does it add whether the admin tools are available and, if not, the
/// admin gate's own reason and message (<see cref="IMcpAdminContext.DescribeAsync"/>).
/// <para>
/// It returns no account identifiers: no <c>sub</c>, role, issuer or audience (#116). A token
/// without an admin scope gets the same answer whatever the account's role, so no connected app
/// learns from it who is an admin, and nothing is read from the database for it.
/// </para>
/// </summary>
[McpServerToolType]
public sealed class WhoAmITools(IHttpContextAccessor httpContextAccessor, IMcpAdminContext adminContext)
{
    /// <summary>
    /// Every scope Civiti.Auth can grant, in the order whoami lists them. A copy of
    /// <c>AdminScopeFilter.KnownScopes</c> in Civiti.Auth, which Civiti.Mcp doesn't reference;
    /// <c>WhoAmIToolsTests</c> fails if the two sets differ.
    /// </summary>
    private static readonly string[] KnownScopes = new[]
    {
        McpAdminContext.AdminReadScope,
        McpAdminContext.AdminWriteScope,
        "civiti.read",
        "civiti.write",
        OpenIddictConstants.Scopes.OfflineAccess,
        OpenIddictConstants.Scopes.OpenId
    }.Order(StringComparer.Ordinal).ToArray();

    [McpServerTool(Name = "whoami")]
    [Description("Check this connection: whether it is signed in, which Civiti scopes it has and, on an admin connection, whether the admin tools are available and why not. Returns no account identifiers.")]
    public async Task<object> WhoAmI(CancellationToken cancellationToken = default)
    {
        var user = httpContextAccessor.HttpContext?.User;
        if (user?.Identity is not { IsAuthenticated: true })
        {
            return new { authenticated = false };
        }

        // Matched the way the gates match them: the space-separated "scope" claim is split on
        // spaces, OpenIddict's per-scope claims are read too, and names compare exactly. Anything
        // that isn't a known Civiti scope is left out.
        var scopes = KnownScopes.Where(user.HasCivitiScope).ToArray();

        AdminGateStatus? admin = await adminContext.DescribeAsync(cancellationToken);
        if (admin is null)
        {
            return new { authenticated = true, scopes };
        }

        return new
        {
            authenticated = true,
            scopes,
            admin = new AdminStatus(admin.ToolsAvailable, admin.Reason, admin.Message)
        };
    }

    /// <summary>
    /// The admin part of the answer. <c>reason</c> and <c>message</c> are written even when null
    /// (the MCP serializer otherwise omits nulls), so the shape is the same either way.
    /// </summary>
    internal sealed record AdminStatus(
        [property: JsonPropertyName("toolsAvailable")] bool ToolsAvailable,
        [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Reason,
        [property: JsonPropertyName("message"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Message);
}
