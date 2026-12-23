using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Civiti.Infrastructure.Configuration;
using Civiti.Infrastructure.Services.Apple;
using FluentAssertions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Civiti.Tests.Services;

public class AppleTokenRevokerTests
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly FakeApple _apple = new();

    private sealed class FakeApple : HttpMessageHandler
    {
        public List<(string Url, Dictionary<string, string> Form)> Requests { get; } = [];
        public HttpStatusCode TokenStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode RevokeStatus { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
            Requests.Add((request.RequestUri!.ToString(), form.ToDictionary(p => p.Key, p => p.Value.ToString())));

            var isTokenRequest = request.RequestUri.AbsolutePath == "/auth/token";
            return new HttpResponseMessage(isTokenRequest ? TokenStatus : RevokeStatus)
            {
                Content = new StringContent(isTokenRequest ? """{"access_token":"access","refresh_token":"refresh"}""" : "")
            };
        }
    }

    private AppleTokenRevoker CreateRevoker(string? privateKey = null)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(AppleTokenRevoker.HttpClientName)).Returns(() => new HttpClient(_apple, disposeHandler: false));
        var config = new AppleSignInConfiguration
        {
            TeamId = "TEAM123456",
            KeyId = "KEY1234567",
            PrivateKey = privateKey ?? Convert.ToBase64String(Encoding.UTF8.GetBytes(_key.ExportPkcs8PrivateKeyPem()))
        };
        return new AppleTokenRevoker(config, factory.Object, new Mock<ILogger<AppleTokenRevoker>>().Object);
    }

    [Fact]
    public async Task RevokeAsync_ExchangesTheCode_AndRevokesTheRefreshToken()
    {
        (await CreateRevoker().RevokeAsync("the-code")).Should().BeTrue();

        _apple.Requests.Select(r => r.Url).Should().Equal(
            "https://appleid.apple.com/auth/token", "https://appleid.apple.com/auth/revoke");
        _apple.Requests[0].Form.Should().Contain("code", "the-code")
            .And.Contain("grant_type", "authorization_code")
            .And.Contain("client_id", "com.sorvas.civiti");
        _apple.Requests[1].Form.Should().Contain("token", "refresh")
            .And.Contain("token_type_hint", "refresh_token")
            .And.Contain("client_id", "com.sorvas.civiti");
    }

    [Fact]
    public async Task RevokeAsync_SignsTheClientSecretAsAppleRequires()
    {
        await CreateRevoker().RevokeAsync("the-code");

        var parts = _apple.Requests[0].Form["client_secret"].Split('.');
        _key.VerifyData(
            Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256)
            .Should().BeTrue();

        var header = JsonSerializer.Deserialize<JsonElement>(Base64Url.DecodeFromChars(parts[0]));
        header.GetProperty("alg").GetString().Should().Be("ES256");
        header.GetProperty("kid").GetString().Should().Be("KEY1234567");

        var claims = JsonSerializer.Deserialize<JsonElement>(Base64Url.DecodeFromChars(parts[1]));
        claims.GetProperty("iss").GetString().Should().Be("TEAM123456");
        claims.GetProperty("sub").GetString().Should().Be("com.sorvas.civiti");
        claims.GetProperty("aud").GetString().Should().Be("https://appleid.apple.com");
        claims.GetProperty("exp").GetInt64().Should().BeGreaterThan(claims.GetProperty("iat").GetInt64());
    }

    [Fact]
    public async Task RevokeAsync_ReturnsFalse_WhenAppleRefusesTheCode()
    {
        _apple.TokenStatus = HttpStatusCode.BadRequest;

        (await CreateRevoker().RevokeAsync("used-code")).Should().BeFalse();
        _apple.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task RevokeAsync_ReturnsFalse_WhenAppleRefusesToRevoke()
    {
        _apple.RevokeStatus = HttpStatusCode.BadRequest;

        (await CreateRevoker().RevokeAsync("the-code")).Should().BeFalse();
        _apple.Requests.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a key")]
    public async Task RevokeAsync_ReturnsFalse_WhenTheKeyIsMissingOrBroken(string privateKey)
    {
        (await CreateRevoker(privateKey).RevokeAsync("the-code")).Should().BeFalse();
        _apple.Requests.Should().BeEmpty();
    }
}
