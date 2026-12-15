using System.Security.Cryptography;
using System.Text.Json;
using Civiti.Auth.Endpoints;
using Microsoft.AspNetCore.DataProtection;

namespace Civiti.Auth.Authentication;

/// <summary>
/// Tamper-resistant snapshot of the OAuth context that <c>/authorize</c> hands to <c>/Consent</c>.
/// Encrypted via ASP.NET Core Data Protection and stashed in a browser cookie scoped to
/// <c>/Consent</c>; the page reads it for every render and POST decision so a user editing the
/// form's hidden fields can't change which client / scopes / redirect_uri the consent applies to.
///
/// Captures the absolute minimum needed to (a) round-trip back to <c>/authorize</c> on Approve
/// and (b) emit an <c>access_denied</c> redirect to the originating client on Deny — without
/// ever trusting a query-string / form value that travelled through the user-controlled browser.
/// </summary>
/// <param name="AuthorizeUrl">
/// The original <c>/authorize?...</c> path+query string. On Approve we <c>LocalRedirect</c> here
/// so OpenIddict re-evaluates the (now satisfied) consent and mints the auth code.
/// </param>
/// <param name="ClientId">Client identity the consent row is keyed against.</param>
/// <param name="RedirectUri">Client redirect URI used by the Deny flow's access_denied bounce.</param>
/// <param name="State">Original OAuth <c>state</c> param, round-tripped on Deny per RFC 6749.</param>
/// <param name="AllowedScopes">
/// Post-AdminScopeFilter scope set the user is being asked to approve; persisted verbatim into
/// <c>McpUserClientPreference.ScopesGranted</c> on Approve. Pre-filtered server-side so a user
/// can't tamper themselves into civiti.admin.* scopes their role doesn't qualify for.
/// </param>
/// <param name="IssuedAtUnix">Mint time; the protector rejects anything older than 10 min.</param>
/// <param name="Nonce">
/// Per-flow integrity marker. /Consent renders this in a hidden form field on GET; the POST
/// handler compares the form-posted nonce against the cookie-decoded nonce and rejects on
/// mismatch. Without this, two simultaneous /authorize flows for different clients (user has
/// two browser tabs open) would clobber each other's cookies — Tab 1's POST would silently
/// commit consent for Tab 2's client. Knowing the nonce grants no access; it's purely a
/// "this POST belongs to this cookie" assertion.
/// </param>
/// <param name="CodeChallenge">
/// The request's PKCE challenge. Copied into the <see cref="FreshApproval"/> that Approve sets
/// when the grant includes an admin scope, so the approval only covers this one flow.
/// </param>
/// <param name="StrippedAdminScopes">
/// Admin scopes the client asked for that <c>AdminScopeFilter</c> removed at /authorize, so the
/// page can say they can't be granted. Display only; the page re-runs the filter for decisions.
/// </param>
/// <param name="AdminAccessBlocked">
/// Set by <c>/Consent</c> the first time it finds that this request would grant an admin scope
/// while the user's MCP admin access is switched off. From then on every render and Approve of
/// this context shows the blocked page, even if access is switched on in the meantime, so a link
/// someone else started can't be approved by switching access on and reloading. Only Deny remains.
/// </param>
public sealed record ConsentContext(
    string AuthorizeUrl,
    string ClientId,
    string RedirectUri,
    string? State,
    IReadOnlyList<string> AllowedScopes,
    long IssuedAtUnix,
    string Nonce,
    string? CodeChallenge = null,
    IReadOnlyList<string>? StrippedAdminScopes = null,
    bool AdminAccessBlocked = false);

/// <summary>
/// Writes the <see cref="ConsentContext"/> cookie. <c>/authorize</c> sets it and <c>/Consent</c>
/// writes it again when it marks the context blocked; both go through here so the options can't
/// drift apart.
/// </summary>
internal static class ConsentContextCookie
{
    public static void Append(HttpResponse response, string protectedContext, bool secure) =>
        response.Cookies.Append(
            AuthEndpointConstants.ConsentContextCookie,
            protectedContext,
            new CookieOptions
            {
                HttpOnly = true,
                // Lax, NOT Strict. Browsers decide whether to attach a SameSite cookie from the
                // site that *initiated* the navigation, and a same-site 302 partway through the
                // chain doesn't reset that. Every real consent flow is cross-site-initiated:
                // claude.ai's "Connect" → /authorize → 302 /Consent, or Google → Supabase →
                // /supabase-callback → /authorize → 302 /Consent. Under Strict the browser
                // never sends this cookie to /Consent, so every first-time consent dies with
                // "Consent context missing or expired" (the PR #139 regression). Lax still
                // withholds the cookie from cross-site POSTs, so the Approve/Deny submit
                // stays protected, on top of HttpOnly, Path=/Consent, the encrypted 10-min
                // payload, one-time use, the antiforgery token and the form nonce. The
                // session and PKCE cookies are Lax for the same reason.
                SameSite = SameSiteMode.Lax,
                Secure = secure,
                Path = AuthEndpointConstants.ConsentPath,
                // The payload's IssuedAtUnix is what expires it; rewriting the cookie keeps the
                // original mint time, so it never extends the 10 minutes.
                MaxAge = TimeSpan.FromMinutes(10),
            });
}

public sealed class ConsentContextProtector(IDataProtectionProvider provider)
{
    private const string Purpose = "Civiti.Auth.ConsentContext.v1";

    // Same 10-min ceiling as SupabasePkceStateProtector — generous for a slow consent click,
    // tight enough that a stolen cookie is a narrow window. The cookie's MaxAge is set to the
    // same value at the call site for browser-side eviction.
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);

    public string Protect(ConsentContext context)
    {
        var json = JsonSerializer.Serialize(context);
        return _protector.Protect(json);
    }

    // Tolerate small clock drift on the negative side (cookie minted on a server whose clock
    // runs slightly ahead of ours). Without this, a 1-second forward skew rejects valid
    // freshly-minted cookies in horizontally-scaled deployments. 10s matches the window
    // System.IdentityModel.Tokens uses by default.
    private const long ClockSkewToleranceSeconds = 10;

    public ConsentContext? Unprotect(string protectedContext)
    {
        try
        {
            var json = _protector.Unprotect(protectedContext);
            var ctx = JsonSerializer.Deserialize<ConsentContext>(json);
            if (ctx is null) return null;

            var ageSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ctx.IssuedAtUnix;
            if (ageSeconds < -ClockSkewToleranceSeconds || ageSeconds > (long)MaxAge.TotalSeconds) return null;

            return ctx;
        }
        catch (CryptographicException) { return null; }
        catch (JsonException) { return null; }
    }
}
