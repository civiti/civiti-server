using System.Security.Claims;
using Civiti.Application.Mcp;
using Civiti.Application.Services;
using Civiti.Auth.Authentication;
using Civiti.Infrastructure.Data;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;

namespace Civiti.Auth.Endpoints;

/// <summary>
/// /authorize entry point. Three paths:
///
/// 1. <b>No cookie session</b> — redirect to <c>/Login?returnUrl=/authorize?...</c>. The
///    Login Razor page handles email+password and the "Sign in with Google" button (which
///    bounces through Supabase's PKCE flow and lands on <c>/supabase-callback</c>).
/// 2. <b>Cookie session, but no consent record covering the requested scopes</b> — encrypt
///    the (clientId, allowed-scopes, redirect_uri, state, original-/authorize-URL) tuple via
///    <see cref="ConsentContextProtector"/>, set it in a cookie scoped to <c>/Consent</c>, and
///    redirect to <c>/Consent</c>. The page reads the cookie for every render and POST decision,
///    so a user editing form fields can't reroute the consent to a different client. The
///    Consent page upserts an <c>McpUserClientPreference</c> row on approve and redirects back
///    here using <c>AuthorizeUrl</c> from the cookie, where this path is then satisfied.
///    <b>The exception:</b> when the grant includes a <c>civiti.admin.*</c> scope, or the client
///    is a shared-relay id such as <c>claude-ai-admin</c> (<see cref="FreshApproval.IsRequired"/>),
///    the preference row never counts. Approve sets a one-time <see cref="FreshApproval"/>
///    cookie for this exact request instead, and only that satisfies this path, so every such
///    code follows the consent page and its warning.
/// 3. <b>Cookie session + consent (or scopes don't need consent)</b> — apply
///    <see cref="AdminScopeFilter"/>, build the OpenIddict <see cref="ClaimsPrincipal"/>, set
///    claim destinations, and SignIn so the OpenIddict middleware emits the auth-code redirect.
///    <b>Last check:</b> a code carrying an admin scope is refused with <c>access_denied</c>
///    while the user's MCP admin access is switched off, whatever the consent page showed.
/// </summary>
public static class AuthorizeEndpoint
{
    /// <summary>The <c>error_description</c> sent with <c>access_denied</c> when admin access is off.</summary>
    public const string AdminAccessOffDescription = "MCP admin access is switched off for this account.";

    public static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        AdminScopeFilter adminScopeFilter,
        ConsentContextProtector consentContextProtector,
        FreshApprovalProtector freshApprovalProtector,
        CivitiDbContext dbContext,
        IMcpAdminAccessReader adminAccessReader,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("Civiti.Auth.Endpoints.Authorize");

        var oidcRequest = httpContext.GetOpenIddictServerRequest();
        if (oidcRequest is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid OAuth request",
                detail: "OpenIddict request context is unavailable.");
        }

        var cookieAuth = await httpContext.AuthenticateAsync(AuthEndpointConstants.CookieScheme);
        if (!cookieAuth.Succeeded || cookieAuth.Principal is null)
        {
            // Path 1 — no session, send the user to /Login. Login.cshtml handles both
            // email+password and the Google PKCE redirect.
            var returnUrl = $"{AuthEndpointConstants.AuthorizePath}{httpContext.Request.QueryString}";
            logger.LogInformation("/authorize: no cookie session, redirecting to /Login");
            return Results.Redirect($"/Login?returnUrl={Uri.EscapeDataString(returnUrl)}");
        }

        var supabaseUserId = cookieAuth.Principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(supabaseUserId))
        {
            logger.LogWarning("/authorize: cookie session missing NameIdentifier claim");
            return Results.Forbid(
                authenticationSchemes: new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme });
        }

        var role = cookieAuth.Principal.FindFirst(ClaimTypes.Role)?.Value;
        var clientId = oidcRequest.ClientId ?? string.Empty;
        var requestedScopes = oidcRequest.GetScopes();

        // §6 admin gating runs early so the consent screen + final SignIn agree on the same
        // scope set; the Consent page re-runs the filter on POST to defeat any client-side
        // tampering of the form.
        var filter = await adminScopeFilter.FilterAsync(clientId, role, requestedScopes, cancellationToken);
        var allowedScopes = filter.Allowed.ToList();

        // A code carrying an admin scope, or for a shared-relay client id, needs the user's
        // approval of this very request, just given on /Consent; a remembered
        // McpUserClientPreference row never covers it. Those ids are public and their code goes
        // to claude.ai, so with remembered consent a link someone else started would be approved
        // silently (auth-design.md §7, §9).
        var hasConsent = FreshApproval.IsRequired(clientId, allowedScopes)
            ? ConsumeFreshApproval(httpContext, freshApprovalProtector, supabaseUserId, clientId, oidcRequest, allowedScopes, logger)
            : await HasConsentForScopesAsync(dbContext, supabaseUserId, clientId, allowedScopes, cancellationToken);
        if (!hasConsent)
        {
            // Path 2 — drive the user through the consent screen, which will bounce back here
            // with the McpUserClientPreference row in place. The OAuth context (clientId, scopes,
            // redirect_uri, state, original /authorize URL) travels in a Data-Protection-encrypted
            // cookie scoped to /Consent rather than as form fields the user can edit. v1b.4(a)
            // hardening: without this, a user could submit /Consent for one (clientId, scopes)
            // tuple while the form rendered another, pre-approving access for a different client.
            // The canonical lowercase path, not Request.Path: routing accepts /Authorize, but the
            // FreshApproval cookie's Path=/authorize is matched case-sensitively by browsers, so
            // returning to /Authorize after Approve would loop back to /Consent.
            var authorizeUrl = $"{AuthEndpointConstants.AuthorizePath}{httpContext.Request.QueryString}";
            var ctx = new ConsentContext(
                AuthorizeUrl: authorizeUrl,
                ClientId: clientId,
                RedirectUri: oidcRequest.RedirectUri ?? string.Empty,
                State: oidcRequest.State,
                AllowedScopes: allowedScopes,
                IssuedAtUnix: DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Nonce: Guid.NewGuid().ToString("N"),
                CodeChallenge: oidcRequest.CodeChallenge,
                // Only the admin ones: unknown names in Stripped could be anything a client sent.
                StrippedAdminScopes: filter.Stripped.Where(s => FreshApproval.IncludesAdminScope([s])).ToList());
            ConsentContextCookie.Append(httpContext.Response, consentContextProtector.Protect(ctx), httpContext.Request.IsHttps);

            logger.LogInformation(
                "/authorize: cookie session present but no consent covering scopes [{Scopes}] for client {ClientId}; redirecting to /Consent",
                string.Join(',', allowedScopes), clientId);
            return Results.Redirect(AuthEndpointConstants.ConsentPath);
        }

        // Path 3 — issue the authorization code.

        // The authoritative opt-in check: no code with an admin scope while MCP admin access is
        // off. The consent page blocks such approvals too, but access can be switched off between
        // Approve and this point, and a code issued then would be an admin grant the user never
        // switched on. Refuse rather than strip the admin scopes: a stripped grant from a
        // forwarded admin-connector link would still hand someone else citizen access. Same test
        // as the sweep (IMcpAdminAccessReader.IsEnabledForSupabaseUserAsync).
        if (FreshApproval.IncludesAdminScope(allowedScopes)
            && !await adminAccessReader.IsEnabledForSupabaseUserAsync(supabaseUserId, cancellationToken))
        {
            logger.LogWarning(
                "/authorize: refusing admin scopes for sub {Sub}, client {ClientId}: MCP admin access is switched off",
                supabaseUserId, clientId);
            return Results.Forbid(
                properties: new AuthenticationProperties(new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [OpenIddictServerAspNetCoreConstants.Properties.Error] = OpenIddictConstants.Errors.AccessDenied,
                    [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = AdminAccessOffDescription
                }),
                authenticationSchemes: [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);
        }

        var identity = new ClaimsIdentity(
            authenticationType: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme,
            nameType: OpenIddictConstants.Claims.Name,
            roleType: OpenIddictConstants.Claims.Role);
        identity.AddClaim(new Claim(OpenIddictConstants.Claims.Subject, supabaseUserId));
        if (!string.IsNullOrEmpty(role))
        {
            identity.AddClaim(new Claim(OpenIddictConstants.Claims.Role, role));
        }

        foreach (var claim in identity.Claims)
        {
            claim.SetDestinations(GetDestinations(claim));
        }

        var principal = new ClaimsPrincipal(identity);
        principal.SetScopes(allowedScopes);
        // Pin the access token's aud claim to the constant "civiti-mcp" regardless of any
        // RFC 8707 resource= parameter the client sent. Civiti.Mcp's validator only accepts
        // that audience. This pin is load-bearing — Civiti.Auth/Program.cs removes
        // OpenIddict's ValidateResources handlers, so without this call the token's aud
        // would track the request's resource= verbatim and Civiti.Mcp would reject every
        // token. See the doc comment on McpResourceIdentifiers.Audience for the full picture.
        principal.SetResources(McpResourceIdentifiers.Audience);

        logger.LogInformation(
            "/authorize: issuing authorization code for sub {Sub}, scopes {Scopes}",
            supabaseUserId, string.Join(',', allowedScopes));

        return Results.SignIn(principal, authenticationScheme: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    /// <summary>
    /// Reads and always deletes the <see cref="FreshApproval"/> cookie, then reports whether it
    /// covers this request. Deleting it on every read keeps it single-use, so it can't approve a
    /// second request, even one that would match.
    /// </summary>
    private static bool ConsumeFreshApproval(
        HttpContext httpContext,
        FreshApprovalProtector protector,
        string supabaseUserId,
        string clientId,
        OpenIddictRequest oidcRequest,
        IReadOnlyCollection<string> allowedScopes,
        ILogger logger)
    {
        if (!httpContext.Request.Cookies.TryGetValue(AuthEndpointConstants.FreshApprovalCookie, out var raw)
            || string.IsNullOrEmpty(raw))
        {
            return false;
        }

        httpContext.Response.Cookies.Delete(
            AuthEndpointConstants.FreshApprovalCookie,
            new CookieOptions { Path = AuthEndpointConstants.AuthorizePath });

        var approval = protector.Unprotect(raw);
        var covers = approval is not null && approval.Covers(
            supabaseUserId, clientId, oidcRequest.RedirectUri, oidcRequest.State, oidcRequest.CodeChallenge, allowedScopes);
        if (!covers)
        {
            logger.LogWarning(
                "/authorize: fresh-approval cookie present but doesn't cover this request (client {ClientId}); asking for consent again",
                clientId);
        }
        return covers;
    }

    private static async Task<bool> HasConsentForScopesAsync(
        CivitiDbContext dbContext,
        string supabaseUserId,
        string clientId,
        IReadOnlyCollection<string> requestedScopes,
        CancellationToken cancellationToken)
    {
        var preference = await dbContext.McpUserClientPreferences
            .AsNoTracking()
            .FirstOrDefaultAsync(
                p => p.SupabaseUserId == supabaseUserId && p.ClientId == clientId,
                cancellationToken);

        if (preference is null) return false;

        // requestedScopes empty (e.g. openid-only) is vacuously covered by any pref row, which
        // is the right call: if the user has previously granted *anything* to this client, they
        // shouldn't see a second consent for an identity-only request.
        var granted = preference.ScopesGranted.ToHashSet(StringComparer.Ordinal);
        return requestedScopes.All(granted.Contains);
    }

    private static IEnumerable<string> GetDestinations(Claim claim) => claim.Type switch
    {
        OpenIddictConstants.Claims.Subject =>
            new[] { OpenIddictConstants.Destinations.AccessToken, OpenIddictConstants.Destinations.IdentityToken },
        OpenIddictConstants.Claims.Role =>
            new[] { OpenIddictConstants.Destinations.AccessToken },
        _ => new[] { OpenIddictConstants.Destinations.AccessToken }
    };
}
