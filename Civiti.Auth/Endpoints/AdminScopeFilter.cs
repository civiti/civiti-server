using System.Text.Json;
using OpenIddict.Abstractions;

namespace Civiti.Auth.Endpoints;

/// <summary>
/// The scope gate, run at /authorize, on the consent page (render and POST) and on every
/// refresh. Two rules, auth-design.md §6:
///
/// <list type="number">
/// <item><b>Only known scope names survive.</b> <c>Program.cs</c> turns off OpenIddict's own
/// scope-name validation, so without this any string would be carried into the token. Names
/// are matched exactly: <c>"\tciviti.admin.read"</c> or <c>"civiti.admin.read\u00a0"</c> is
/// dropped, not treated as an unknown-but-harmless scope, because a consumer that trimmed it
/// would read it as an admin scope that no gate here had checked.</item>
/// <item><b><c>civiti.admin.*</c> needs both</b> (a) the OpenIddict client's
/// <c>AllowsAdminScopes</c> flag from the allow-list seed and (b) the user's Supabase role
/// being <c>admin</c>. Either being false strips the admin scopes before SignIn.</item>
/// </list>
/// </summary>
public sealed class AdminScopeFilter(
    IOpenIddictApplicationManager applicationManager,
    ILogger<AdminScopeFilter> logger)
{
    private const string AllowsAdminScopesProperty = "civiti.allows_admin_scopes";
    private const string AdminRole = "admin";

    private static readonly HashSet<string> AdminScopes = new(StringComparer.Ordinal)
    {
        "civiti.admin.read",
        "civiti.admin.write"
    };

    /// <summary>
    /// Every scope Civiti.Auth may grant. A new scope has to be added here, and if privileged,
    /// to <see cref="AdminScopes"/> too; anything else is stripped.
    /// </summary>
    private static readonly HashSet<string> KnownScopes = new(StringComparer.Ordinal)
    {
        "civiti.read",
        "civiti.write",
        "civiti.admin.read",
        "civiti.admin.write",
        OpenIddictConstants.Scopes.OfflineAccess,
        OpenIddictConstants.Scopes.OpenId
    };

    public async Task<FilterResult> FilterAsync(
        string clientId,
        string? userRole,
        IEnumerable<string> requestedScopes,
        CancellationToken cancellationToken)
    {
        var all = requestedScopes.ToList();
        var unknown = all.Where(s => !KnownScopes.Contains(s)).ToList();
        if (unknown.Count > 0)
        {
            // Escaped so a control character in a scope name can't forge log lines.
            logger.LogWarning(
                "Unknown scopes stripped for client {ClientId}: {Unknown}",
                clientId, string.Join(',', unknown.Select(s => System.Text.Json.JsonSerializer.Serialize(s))));
        }

        var requested = all.Where(KnownScopes.Contains).ToList();
        var adminRequested = requested.Where(AdminScopes.Contains).ToList();

        if (adminRequested.Count == 0)
        {
            return new FilterResult(requested, unknown);
        }

        var clientAllows = await ClientAllowsAdminAsync(clientId, cancellationToken);
        var userIsAdmin = string.Equals(userRole, AdminRole, StringComparison.Ordinal);

        if (clientAllows && userIsAdmin)
        {
            return new FilterResult(requested, unknown);
        }

        var allowed = requested.Where(s => !AdminScopes.Contains(s)).ToList();
        logger.LogInformation(
            "Admin scopes stripped for client {ClientId}, role {Role}, clientAllows={ClientAllows}: stripped={Stripped}",
            clientId, userRole ?? "(none)", clientAllows, string.Join(',', adminRequested));
        return new FilterResult(allowed, [.. adminRequested, .. unknown]);
    }

    private async Task<bool> ClientAllowsAdminAsync(string clientId, CancellationToken cancellationToken)
    {
        var application = await applicationManager.FindByClientIdAsync(clientId, cancellationToken);
        if (application is null)
        {
            return false;
        }

        var properties = await applicationManager.GetPropertiesAsync(application, cancellationToken);
        return properties.TryGetValue(AllowsAdminScopesProperty, out var element)
               && element.ValueKind == JsonValueKind.True;
    }

    /// <summary>
    /// Result of <see cref="FilterAsync"/>. <see cref="Allowed"/> is the scope list to grant;
    /// <see cref="Stripped"/> lists scopes the user requested but couldn't have, useful for the
    /// consent screen to render "We removed: civiti.admin.read because your account isn't an
    /// admin." messaging.
    /// </summary>
    public sealed record FilterResult(IReadOnlyList<string> Allowed, IReadOnlyList<string> Stripped);
}
