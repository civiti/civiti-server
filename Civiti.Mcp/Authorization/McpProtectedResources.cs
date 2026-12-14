using System.Text.Json.Serialization;
using OpenIddict.Abstractions;

namespace Civiti.Mcp.Authorization;

/// <summary>
/// The two OAuth-protected MCP addresses this host serves, and what each one advertises to
/// clients (RFC 9728 protected resource metadata, and the <c>WWW-Authenticate</c> challenge on
/// a 401). Both run the same server and tools; they differ only in which scopes a client is
/// told to request.
///
/// <list type="bullet">
/// <item><c>/mcp</c>, the citizen connector. Advertises <c>civiti.read</c> and
/// <c>civiti.write</c> in the root metadata document and puts no <c>scope</c> on its
/// challenge, so clients request what <c>scopes_supported</c> lists. Unchanged since v1c.</item>
/// <item><c>/mcp/admin</c>, the admin connector. Its own metadata document, at the RFC 9728
/// path-inserted URL, advertises the admin scopes too, and its challenge names the four Civiti
/// scopes plus <c>offline_access</c>, which Claude treats as the scopes to request. Requesting them grants nothing by itself:
/// Civiti.Auth's <c>AdminScopeFilter</c> still strips them unless the client is an allow-listed
/// entry flagged for admin access (<c>claude-ai-admin</c>, <c>claude-code</c>) and the user's
/// role is <c>admin</c>, and every admin tool then runs <see cref="IMcpAdminContext"/>.</item>
/// </list>
///
/// Access tokens carry the fixed <c>civiti-mcp</c> audience whichever <c>resource</c> the client
/// sent, so a token works on both addresses; the admin tools stay hidden without an admin scope
/// (<see cref="McpAdminToolVisibility"/>).
/// </summary>
public static class McpProtectedResources
{
    public const string CitizenPath = "/mcp";
    public const string AdminPath = "/mcp/admin";

    /// <summary>Metadata for <see cref="CitizenPath"/>, at the root well-known URL.</summary>
    public const string MetadataPath = "/.well-known/oauth-protected-resource";

    /// <summary>Metadata for <see cref="AdminPath"/>, at its RFC 9728 §3.1 path-inserted URL.</summary>
    public const string AdminMetadataPath = MetadataPath + AdminPath;

    public static readonly IReadOnlyList<string> CitizenScopes = ["civiti.read", "civiti.write"];

    /// <summary>
    /// What the admin connector asks clients to request. <c>offline_access</c> is included so a
    /// client that requests exactly the challenge's scopes still gets a refresh token: without it
    /// OpenIddict issues none, and the admin would have to sign in and approve again every 15
    /// minutes. Claude appends it anyway when the AS advertises it; other clients may not.
    /// </summary>
    public static readonly IReadOnlyList<string> AdminConnectorScopes =
    [
        "civiti.read",
        "civiti.write",
        McpAdminContext.AdminReadScope,
        McpAdminContext.AdminWriteScope,
        OpenIddictConstants.Scopes.OfflineAccess
    ];

    /// <summary>
    /// True for requests to the admin connector. Routing is case-insensitive, so this is too.
    /// </summary>
    public static bool IsAdminConnectorPath(PathString path) =>
        path.StartsWithSegments(AdminPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>The <c>resource_metadata</c> URL for a 401 on <paramref name="requestPath"/>.</summary>
    public static string MetadataUrl(string publicOrigin, PathString requestPath) =>
        publicOrigin + (IsAdminConnectorPath(requestPath) ? AdminMetadataPath : MetadataPath);

    /// <summary>
    /// The <c>scope</c> for a 401 on <paramref name="requestPath"/>: <see cref="AdminConnectorScopes"/> on the
    /// admin connector, and <c>null</c> (no parameter) on the citizen one, which keeps its
    /// original challenge.
    /// </summary>
    public static string? ChallengeScope(PathString requestPath) =>
        IsAdminConnectorPath(requestPath) ? string.Join(' ', AdminConnectorScopes) : null;

    /// <summary>
    /// The RFC 9728 document for one of the two connectors. <c>resource</c> is the connector's
    /// URL exactly as a user enters it, which Claude requires.
    /// </summary>
    public static ProtectedResourceMetadata Metadata(string publicOrigin, string authorizationServer, bool adminConnector) =>
        new(
            Resource: publicOrigin + (adminConnector ? AdminPath : CitizenPath),
            AuthorizationServers: [authorizationServer],
            ScopesSupported: adminConnector ? AdminConnectorScopes : CitizenScopes,
            BearerMethodsSupported: ["header"]);

    public sealed record ProtectedResourceMetadata(
        [property: JsonPropertyName("resource")] string Resource,
        [property: JsonPropertyName("authorization_servers")] IReadOnlyList<string> AuthorizationServers,
        [property: JsonPropertyName("scopes_supported")] IReadOnlyList<string> ScopesSupported,
        [property: JsonPropertyName("bearer_methods_supported")] IReadOnlyList<string> BearerMethodsSupported);
}
