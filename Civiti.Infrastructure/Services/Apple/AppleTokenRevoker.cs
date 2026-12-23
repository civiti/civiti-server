using System.Buffers.Text;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Civiti.Application.Services;
using Civiti.Infrastructure.Configuration;

namespace Civiti.Infrastructure.Services.Apple;

/// <summary>
/// Exchanges an authorization code for a refresh token and revokes it. The code is only ever
/// used for this, so no Apple token is stored.
/// </summary>
public sealed class AppleTokenRevoker(
    AppleSignInConfiguration config,
    IHttpClientFactory httpClientFactory,
    ILogger<AppleTokenRevoker> logger) : IAppleTokenRevoker
{
    public const string HttpClientName = "AppleSignIn";
    private const string Issuer = "https://appleid.apple.com";

    public async Task<bool> RevokeAsync(string authorizationCode)
    {
        if (!config.IsConfigured)
        {
            logger.LogWarning("Sign in with Apple is not configured, so the user's Apple authorization was not revoked.");
            return false;
        }

        try
        {
            using HttpClient client = httpClientFactory.CreateClient(HttpClientName);
            var clientSecret = CreateClientSecret();

            using HttpResponseMessage tokenResponse = await PostAsync(client, "/auth/token", new()
            {
                ["client_id"] = config.ClientId,
                ["client_secret"] = clientSecret,
                ["code"] = authorizationCode,
                ["grant_type"] = "authorization_code"
            });
            JsonElement tokens = await tokenResponse.Content.ReadFromJsonAsync<JsonElement>();

            using HttpResponseMessage revokeResponse = await PostAsync(client, "/auth/revoke", new()
            {
                ["client_id"] = config.ClientId,
                ["client_secret"] = clientSecret,
                ["token"] = tokens.GetProperty("refresh_token").GetString()!,
                ["token_type_hint"] = "refresh_token"
            });
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not revoke a Sign in with Apple authorization.");
            return false;
        }
    }

    private static async Task<HttpResponseMessage> PostAsync(
        HttpClient client, string path, Dictionary<string, string> form)
    {
        HttpResponseMessage response = await client.PostAsync(Issuer + path, new FormUrlEncodedContent(form));
        if (response.IsSuccessStatusCode) return response;

        // Apple names the cause here, such as invalid_client or invalid_grant. It repeats no secrets.
        var body = await response.Content.ReadAsStringAsync();
        response.Dispose();
        throw new HttpRequestException($"Apple answered {path} with {(int)response.StatusCode}: {body}");
    }

    private string CreateClientSecret()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var header = Encode(new { alg = "ES256", kid = config.KeyId });
        var claims = Encode(new
        {
            iss = config.TeamId,
            iat = now.ToUnixTimeSeconds(),
            exp = now.AddMinutes(5).ToUnixTimeSeconds(),
            aud = Issuer,
            sub = config.ClientId
        });

        using ECDsa key = ECDsa.Create();
        key.ImportFromPem(Encoding.UTF8.GetString(Convert.FromBase64String(config.PrivateKey!.Trim())));
        var signature = key.SignData(Encoding.ASCII.GetBytes($"{header}.{claims}"), HashAlgorithmName.SHA256);
        return $"{header}.{claims}.{Base64Url.EncodeToString(signature)}";
    }

    private static string Encode(object value) =>
        Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));
}
