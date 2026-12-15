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

    /// <summary>
    /// The civiti.ro page where an admin switches MCP admin access on and finds the steps to add
    /// the admin connector. Pinned here, not built from the email or poster settings: refusals send
    /// admins to it, so it must not follow a stale or wrong frontend address.
    /// </summary>
    public const string AdminAccessPageUrl = "https://civiti.ro/admin/asistent-ai";

    /// <summary>The page's address and, for a person reading it aloud, where it is in the site.</summary>
    private const string AdminAccessPage = AdminAccessPageUrl + " (civiti.ro → Admin → Asistent AI)";

    // Refusal messages say what to do next. They carry no user data.
    private const string UnauthenticatedMessage = "Bearer token required.";
    private const string MissingSubjectMessage = "Bearer token has no sub claim.";
    private const string NotAdminMessage = "Admin tools are for Civiti admins only, and this account isn't one.";
    private const string ProfileMissingMessage =
        "No active Civiti profile is linked to this account, so the admin tools aren't available.";
    private const string MissingIssuedAtMessage = "Bearer token has no issue time.";
    private const string ConnectedBeforeSwitchOnMessage =
        "This admin connection was made before MCP admin access was last switched on, so it can't use "
        + "the admin tools. Disconnect the Civiti admin connector and connect it again; the steps are at "
        + AdminAccessPage + ".";
    private const string AccessOffMessage =
        "MCP admin access is switched off for this account. The account's owner can switch it on at "
        + AdminAccessPage + ", then connect the admin connector again. It can't be switched on from here.";

    private static string MissingScopeMessage(string scope) =>
        $"This connection wasn't granted '{scope}'. Admin tools need the separate Civiti admin connector; the steps are at {AdminAccessPage}.";

    public Task<CitizenAuthResult<AdminContext>> RequireAdminReadAsync(CancellationToken cancellationToken = default)
        => RequireAsync(AdminReadScope, cancellationToken);

    public Task<CitizenAuthResult<AdminContext>> RequireAdminWriteAsync(CancellationToken cancellationToken = default)
        => RequireAsync(AdminWriteScope, cancellationToken);

    public async Task<AdminGateStatus?> DescribeAsync(CancellationToken cancellationToken = default)
    {
        ClaimsPrincipal? user = httpContextAccessor.HttpContext?.User;
        if (user?.Identity is not { IsAuthenticated: true } || !McpAdminToolVisibility.HasAdminScope(user))
        {
            return null;
        }

        // Evaluate the gate for a scope the token has, so the scope check passes and every other
        // check, reason and message is exactly what that admin tool call would get.
        var scope = user.HasCivitiScope(AdminReadScope) ? AdminReadScope : AdminWriteScope;
        Evaluation evaluation = await EvaluateAsync(user, scope, isToolCall: false, cancellationToken);
        if (evaluation.Context is null)
        {
            // Not a refused call, so not a warning; but leave a trace. Without it, whoever holds an
            // admin-scoped token that is still valid after a switch-off could poll this quietly
            // to see when access comes back on, which an admin tool call would log.
            logger.LogInformation("MCP whoami on an admin-scoped token: sub {Sub} (client {ClientId}) would be refused with {Reason}",
                user.FindFirst(OpenIddictConstants.Claims.Subject)?.Value, ClientIdOf(user), evaluation.Reason);
        }

        return new AdminGateStatus(evaluation.Context is not null, evaluation.Reason, evaluation.Message);
    }

    private async Task<CitizenAuthResult<AdminContext>> RequireAsync(string requiredScope, CancellationToken cancellationToken)
    {
        Evaluation evaluation = await EvaluateAsync(
            httpContextAccessor.HttpContext?.User, requiredScope, isToolCall: true, cancellationToken);
        return evaluation.Context is not null
            ? CitizenAuthResult<AdminContext>.FromContext(evaluation.Context)
            : CitizenAuthResult<AdminContext>.Rejected(evaluation.Reason!, evaluation.Message!);
    }

    /// <summary>
    /// The gate's checks, in order; the first that fails decides the reason. Shared by the tool
    /// gate and <see cref="DescribeAsync"/>, so the two can never disagree. Only a tool call logs
    /// its refusal here, as a warning; <see cref="DescribeAsync"/> logs its own at Information.
    /// </summary>
    private async Task<Evaluation> EvaluateAsync(
        ClaimsPrincipal? user, string requiredScope, bool isToolCall, CancellationToken cancellationToken)
    {
        if (user?.Identity is not { IsAuthenticated: true })
        {
            return Evaluation.Refused("unauthenticated", UnauthenticatedMessage);
        }

        if (!user.HasCivitiScope(requiredScope))
        {
            return Evaluation.Refused("missing_scope", MissingScopeMessage(requiredScope));
        }

        var sub = user.FindFirst(OpenIddictConstants.Claims.Subject)?.Value;
        if (string.IsNullOrEmpty(sub))
        {
            return Evaluation.Refused("missing_subject", MissingSubjectMessage);
        }

        // Civiti.Auth stamps the Supabase role at sign-in and on every refresh, and its sweep
        // revokes sessions whose user stopped being an admin.
        if (!user.FindAll(OpenIddictConstants.Claims.Role).Any(c => string.Equals(c.Value, AdminRole, StringComparison.Ordinal)))
        {
            if (isToolCall)
            {
                logger.LogWarning("MCP admin call refused: sub {Sub} holds {Scope} without the admin role", sub, requiredScope);
            }
            return Evaluation.Refused("not_admin", NotAdminMessage);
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
            return Evaluation.Refused("user_profile_missing", ProfileMissingMessage);
        }

        DateTime? enabledSince = await accessReader.EnabledSinceAsync(internalId.Value, cancellationToken);
        if (enabledSince is null)
        {
            if (isToolCall)
            {
                logger.LogWarning("MCP admin call refused: admin {Sub} has not enabled MCP admin access", sub);
            }
            return Evaluation.Refused("mcp_admin_disabled", AccessOffMessage);
        }

        // Switching access on is a full reset: a token issued before the latest switch-on belongs to
        // a connection made while access was off, or before an earlier switch-off, and both must
        // stay closed. Switch-on revokes their refresh tokens; this ends their access tokens, which
        // would otherwise stay valid until they expire (up to 15 minutes). iat has whole-second
        // precision, so a token from the same second as the switch-on is refused too; nobody can
        // switch on and finish connecting within a second. iat comes from Civiti.Auth's clock and
        // the stored time from Civiti.Api's, both NTP-synced hosts, so any skew is far smaller
        // than the time an admin needs to connect after switching on.
        DateTimeOffset? issuedAt = user.GetCreationDate();
        if (issuedAt is null)
        {
            return Evaluation.Refused("missing_issued_at", MissingIssuedAtMessage);
        }

        if (issuedAt.Value < new DateTimeOffset(DateTime.SpecifyKind(enabledSince.Value, DateTimeKind.Utc)))
        {
            if (isToolCall)
            {
                logger.LogWarning("MCP admin call refused: admin {Sub} (client {ClientId}) used a token issued before MCP admin access was last switched on",
                    sub, ClientIdOf(user));
            }
            return Evaluation.Refused("connected_before_switch_on", ConnectedBeforeSwitchOnMessage);
        }

        return new Evaluation(new AdminContext(sub, internalId.Value, ClientIdOf(user)), null, null);
    }

    /// <summary>
    /// The OAuth client the token belongs to. RFC 9068 tokens carry <c>client_id</c>; OpenIddict
    /// also records the presenters privately. Used for the audit trail only, never for access.
    /// </summary>
    private static string? ClientIdOf(ClaimsPrincipal user) =>
        user.FindFirst(OpenIddictConstants.Claims.ClientId)?.Value
        ?? user.FindFirst(OpenIddictConstants.Claims.Private.Presenter)?.Value
        ?? user.FindFirst(OpenIddictConstants.Claims.AuthorizedParty)?.Value;

    /// <summary>Either <see cref="Context"/> (passed) or <see cref="Reason"/> and <see cref="Message"/> (refused).</summary>
    private sealed record Evaluation(AdminContext? Context, string? Reason, string? Message)
    {
        public static Evaluation Refused(string reason, string message) => new(null, reason, message);
    }
}
