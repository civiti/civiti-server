namespace Civiti.Application.Services;

public interface IAppleTokenRevoker
{
    /// <summary>
    /// Ends the user's Sign in with Apple authorization for the app. Never throws, because a
    /// failure must not stop an account deletion; returns false when nothing was revoked.
    /// </summary>
    /// <param name="authorizationCode">A code from a sign-in made for this request. Apple accepts it once, for five minutes.</param>
    Task<bool> RevokeAsync(string authorizationCode);
}
