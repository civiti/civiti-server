using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Civiti.Auth.Authentication;

/// <summary>
/// Proof that an admin just approved one specific authorization request on <c>/Consent</c>.
/// <c>/authorize</c> issues a code carrying a <c>civiti.admin.*</c> scope only against this
/// marker, never against a remembered <c>McpUserClientPreference</c> row.
///
/// Why: the admin clients' ids are public, and <c>claude-ai-admin</c>'s code goes to claude.ai,
/// which redeems it for whichever Claude account started the flow. Anyone can start that flow
/// in their own account and send the <c>/authorize</c> link to an admin. With remembered consent
/// an admin who had approved once would get no page at all, and the code would be issued
/// silently. Requiring this marker means every admin-scoped code follows the consent page and
/// its warning, for that exact request.
///
/// The marker travels in a Data-Protection-encrypted, <c>HttpOnly</c> cookie scoped to
/// <c>/authorize</c>, is valid for two minutes, and is consumed by the first <c>/authorize</c>
/// request that reads it, whether or not it matches.
/// </summary>
/// <param name="SupabaseUserId">The admin who approved.</param>
/// <param name="ClientId">The client the approval is for.</param>
/// <param name="RedirectUri">The request's <c>redirect_uri</c>.</param>
/// <param name="State">The request's <c>state</c>, which identifies the client's flow.</param>
/// <param name="CodeChallenge">The request's PKCE challenge, which binds the code to one verifier.</param>
/// <param name="Scopes">The scopes approved, after <c>AdminScopeFilter</c>.</param>
/// <param name="IssuedAtUnix">Mint time; anything older than two minutes is rejected.</param>
public sealed record AdminApproval(
    string SupabaseUserId,
    string ClientId,
    string RedirectUri,
    string? State,
    string? CodeChallenge,
    IReadOnlyList<string> Scopes,
    long IssuedAtUnix)
{
    private const string AdminScopePrefix = "civiti.admin.";

    /// <summary>True when <paramref name="scopes"/> includes any <c>civiti.admin.*</c> scope.</summary>
    public static bool IncludesAdminScope(IEnumerable<string> scopes) =>
        scopes.Any(s => s.StartsWith(AdminScopePrefix, StringComparison.Ordinal));

    /// <summary>
    /// True when this approval covers the request now being authorized: same user, client,
    /// redirect, state and PKCE challenge, and every scope about to be granted was approved.
    /// </summary>
    public bool Covers(
        string supabaseUserId,
        string clientId,
        string? redirectUri,
        string? state,
        string? codeChallenge,
        IEnumerable<string> scopes) =>
        string.Equals(SupabaseUserId, supabaseUserId, StringComparison.Ordinal)
        && string.Equals(ClientId, clientId, StringComparison.Ordinal)
        && string.Equals(RedirectUri, redirectUri ?? string.Empty, StringComparison.Ordinal)
        && string.Equals(State, state, StringComparison.Ordinal)
        && string.Equals(CodeChallenge, codeChallenge, StringComparison.Ordinal)
        && scopes.All(Scopes.Contains);
}

public sealed class AdminApprovalProtector(IDataProtectionProvider provider)
{
    private const string Purpose = "Civiti.Auth.AdminApproval.v1";

    /// <summary>
    /// Long enough for the redirect from <c>/Consent</c> back to <c>/authorize</c>, short enough
    /// that a marker left behind by an abandoned flow is useless.
    /// </summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(2);

    private const long ClockSkewToleranceSeconds = 10;

    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);

    public string Protect(AdminApproval approval) => _protector.Protect(JsonSerializer.Serialize(approval));

    public AdminApproval? Unprotect(string protectedApproval)
    {
        try
        {
            var approval = JsonSerializer.Deserialize<AdminApproval>(_protector.Unprotect(protectedApproval));
            if (approval is null) return null;

            var ageSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - approval.IssuedAtUnix;
            if (ageSeconds < -ClockSkewToleranceSeconds || ageSeconds > (long)MaxAge.TotalSeconds) return null;

            return approval;
        }
        catch (CryptographicException) { return null; }
        catch (JsonException) { return null; }
    }
}
