using System.Security.Claims;
using Civiti.Application.Services;
using Civiti.Domain.Exceptions;
using Microsoft.Extensions.Logging;
using OpenIddict.Abstractions;

namespace Civiti.Mcp.Authorization;

/// <inheritdoc />
public sealed class McpAdminContext(
    IHttpContextAccessor httpContextAccessor,
    IUserService userService,
    IMcpAdminAccessReader accessReader,
    ILogger<McpAdminContext> logger) : IMcpAdminContext
{
    public const string AdminReadScope = "civiti.admin.read";
    public const string AdminWriteScope = "civiti.admin.write";
    private const string AdminRole = "admin";

    public Task<CitizenAuthResult<AdminContext>> RequireAdminReadAsync(CancellationToken cancellationToken = default)
        => RequireAsync(AdminReadScope, cancellationToken);

    public Task<CitizenAuthResult<AdminContext>> RequireAdminWriteAsync(CancellationToken cancellationToken = default)
        => RequireAsync(AdminWriteScope, cancellationToken);

    private async Task<CitizenAuthResult<AdminContext>> RequireAsync(string requiredScope, CancellationToken cancellationToken)
    {
        ClaimsPrincipal? user = httpContextAccessor.HttpContext?.User;
        if (user?.Identity is not { IsAuthenticated: true })
        {
            return Reject("unauthenticated", "Bearer token required.");
        }

        if (!user.HasCivitiScope(requiredScope))
        {
            return Reject("missing_scope", $"Required scope '{requiredScope}' was not granted on this token.");
        }

        var sub = user.FindFirst(OpenIddictConstants.Claims.Subject)?.Value;
        if (string.IsNullOrEmpty(sub))
        {
            return Reject("missing_subject", "Bearer token has no sub claim.");
        }

        // Civiti.Auth stamps the Supabase role at sign-in and on every refresh, and its sweep
        // revokes sessions whose user stopped being an admin.
        if (!user.FindAll(OpenIddictConstants.Claims.Role).Any(c => string.Equals(c.Value, AdminRole, StringComparison.Ordinal)))
        {
            logger.LogWarning("MCP admin call refused: sub {Sub} holds {Scope} without the admin role", sub, requiredScope);
            return Reject("not_admin", "Admin tools require the admin role.");
        }

        Guid? internalId;
        try
        {
            internalId = await userService.GetUserIdAsync(sub, cancellationToken);
        }
        catch (AccountDeletedException)
        {
            internalId = null;
        }

        if (internalId is null)
        {
            return Reject("user_profile_missing", "No active Civiti profile is linked to this account.");
        }

        if (!await accessReader.IsEnabledAsync(internalId.Value, cancellationToken))
        {
            logger.LogWarning("MCP admin call refused: admin {Sub} has not enabled MCP admin access", sub);
            return Reject("mcp_admin_disabled",
                "MCP admin access is switched off for this account. An admin switches it on for themselves in Civiti; it can't be changed from here.");
        }

        return CitizenAuthResult<AdminContext>.FromContext(new AdminContext(sub, internalId.Value, ClientIdOf(user)));
    }

    /// <summary>
    /// The OAuth client the token belongs to. RFC 9068 tokens carry <c>client_id</c>; OpenIddict
    /// also records the presenters privately. Used for the audit trail only, never for access.
    /// </summary>
    private static string? ClientIdOf(ClaimsPrincipal user) =>
        user.FindFirst(OpenIddictConstants.Claims.ClientId)?.Value
        ?? user.FindFirst(OpenIddictConstants.Claims.Private.Presenter)?.Value
        ?? user.FindFirst(OpenIddictConstants.Claims.AuthorizedParty)?.Value;

    private static CitizenAuthResult<AdminContext> Reject(string reason, string message) =>
        CitizenAuthResult<AdminContext>.Rejected(reason, message);
}
