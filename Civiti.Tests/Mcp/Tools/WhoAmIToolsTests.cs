using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Civiti.Application.Services;
using Civiti.Auth.Endpoints;
using Civiti.Mcp.Authorization;
using Civiti.Mcp.Serialization;
using Civiti.Mcp.Tools;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OpenIddict.Abstractions;

namespace Civiti.Tests.Mcp.Tools;

/// <summary>
/// whoami is the connection check every agent guide starts with. It says whether the request is
/// signed in and which Civiti scopes it has, and only for an admin-scoped token whether the admin
/// tools are available, from the admin gate itself. It returns no account identifiers (#116).
/// </summary>
public class WhoAmIToolsTests
{
    private const string Sub = "7ca37f79-28f5-4d80-be8a-f5c15c315e8f";
    private const string Issuer = "https://civiti-auth.example/";
    private static readonly Guid ProfileId = Guid.NewGuid();
    private static readonly JsonSerializerOptions Options = UntrustedAwareSerializerOptions.Build();

    private static readonly DateTime SwitchedOnAt = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

    private readonly Mock<IUserService> _users = new();
    private readonly Mock<IMcpAdminAccessReader> _access = new();

    public WhoAmIToolsTests()
    {
        _users.Setup(u => u.GetUserIdAsync(Sub, It.IsAny<CancellationToken>())).ReturnsAsync(ProfileId);
        _access.Setup(a => a.EnabledSinceAsync(ProfileId, It.IsAny<CancellationToken>())).ReturnsAsync(SwitchedOnAt);
    }

    /// <summary>Calls whoami as the MCP server would, with the real admin gate, and returns its JSON.</summary>
    private async Task<JsonElement> WhoAmIAsync(ClaimsPrincipal principal)
    {
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.SetupGet(a => a.HttpContext).Returns(new DefaultHttpContext { User = principal });
        var gate = new McpAdminContext(accessor.Object, _users.Object, _access.Object, NullLogger<McpAdminContext>.Instance);

        var result = await new WhoAmITools(accessor.Object, gate).WhoAmI(CancellationToken.None);

        return JsonDocument.Parse(JsonSerializer.Serialize(result, Options)).RootElement;
    }

    /// <summary>A validated token as OpenIddict.Validation surfaces it: the RFC 9068 claims plus the private scope claims.</summary>
    private static ClaimsPrincipal Token(
        string scope, string? role = "admin", string? clientId = "claude-ai-admin", DateTimeOffset? issuedAt = null)
    {
        var claims = new List<Claim>
        {
            new(OpenIddictConstants.Claims.Subject, Sub),
            new(OpenIddictConstants.Claims.Scope, scope),
            new(OpenIddictConstants.Claims.Audience, "civiti-mcp"),
            new(OpenIddictConstants.Claims.Issuer, Issuer),
        };
        claims.AddRange(scope.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => new Claim(OpenIddictConstants.Claims.Private.Scope, s)));
        if (role is not null) claims.Add(new Claim(OpenIddictConstants.Claims.Role, role));
        if (clientId is not null) claims.Add(new Claim(OpenIddictConstants.Claims.ClientId, clientId));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "Bearer"));
        // OpenIddict validation maps the JWT's iat to this private claim.
        return principal.SetCreationDate(issuedAt ?? new DateTimeOffset(SwitchedOnAt).AddMinutes(5));
    }

    private static string[] Scopes(JsonElement json) =>
        json.GetProperty("scopes").EnumerateArray().Select(e => e.GetString()!).ToArray();

    [Fact]
    public async Task Anonymous_IsNotAuthenticated_AndNothingElse()
    {
        var json = await WhoAmIAsync(new ClaimsPrincipal(new ClaimsIdentity()));

        json.GetRawText().Should().Be("""{"authenticated":false}""");
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("user")]
    public async Task ACitizenToken_GetsItsScopes_AndNoAdminField_WhateverTheRole(string role)
    {
        // OpenIddict puts all scopes in one space-separated "scope" claim; whoami used to return
        // that string as a single entry.
        var json = await WhoAmIAsync(Token("civiti.read civiti.write offline_access", role, clientId: "dcr-client"));

        json.GetProperty("authenticated").GetBoolean().Should().BeTrue();
        Scopes(json).Should().Equal("civiti.read", "civiti.write", "offline_access");
        json.TryGetProperty("admin", out _).Should().BeFalse("a token without an admin scope learns nothing about the account's role");
        _users.Verify(u => u.GetUserIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _access.Verify(a => a.EnabledSinceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Scopes_AreSplitDeduplicatedSorted_AndOnlyKnownOnes()
    {
        var principal = Token("offline_access civiti.write civiti.read civiti.read \tciviti.admin.read unknown.scope");

        var json = await WhoAmIAsync(principal);

        Scopes(json).Should().Equal("civiti.read", "civiti.write", "offline_access");
        json.TryGetProperty("admin", out _).Should().BeFalse("\"\\tciviti.admin.read\" isn't an admin scope to any gate");
    }

    [Fact]
    public async Task AnAdminToken_WithAccessOn_HasTheAdminToolsAvailable()
    {
        var json = await WhoAmIAsync(Token("civiti.read civiti.write civiti.admin.read civiti.admin.write offline_access"));

        Scopes(json).Should().Equal("civiti.admin.read", "civiti.admin.write", "civiti.read", "civiti.write", "offline_access");
        var admin = json.GetProperty("admin");
        admin.GetRawText().Should().Be("""{"toolsAvailable":true,"reason":null,"message":null}""");
    }

    [Fact]
    public async Task AnAdminToken_WithAccessOff_GetsTheGatesReasonAndMessage()
    {
        _access.Setup(a => a.EnabledSinceAsync(ProfileId, It.IsAny<CancellationToken>())).ReturnsAsync((DateTime?)null);

        var admin = (await WhoAmIAsync(Token("civiti.read civiti.admin.read civiti.admin.write"))).GetProperty("admin");

        admin.GetProperty("toolsAvailable").GetBoolean().Should().BeFalse();
        admin.GetProperty("reason").GetString().Should().Be("mcp_admin_disabled");
        admin.GetProperty("message").GetString().Should().Be(
            "MCP admin access is switched off for this account. The account's owner can switch it on at "
            + "https://civiti.ro/admin/asistent-ai (civiti.ro → Admin → Asistent AI), then connect the admin connector again. "
            + "It can't be switched on from here.");
    }

    [Fact]
    public async Task AnAdminToken_FromBeforeTheLastSwitchOn_GetsTheGatesReason()
    {
        var token = Token("civiti.read civiti.admin.read", issuedAt: new DateTimeOffset(SwitchedOnAt).AddMinutes(-1));

        var admin = (await WhoAmIAsync(token)).GetProperty("admin");

        admin.GetProperty("toolsAvailable").GetBoolean().Should().BeFalse();
        admin.GetProperty("reason").GetString().Should().Be("connected_before_switch_on");
        admin.GetProperty("message").GetString().Should().StartWith("This admin connection was made before MCP admin access was last switched on");
    }

    [Fact]
    public async Task AnAdminScope_WithoutTheAdminRole_SaysNotAdmin()
    {
        var admin = (await WhoAmIAsync(Token("civiti.admin.write", role: "user"))).GetProperty("admin");

        admin.GetProperty("toolsAvailable").GetBoolean().Should().BeFalse();
        admin.GetProperty("reason").GetString().Should().Be("not_admin");
    }

    [Fact]
    public async Task ATokenWithoutAClientId_StillWorks()
    {
        var admin = (await WhoAmIAsync(Token("civiti.admin.read", clientId: null))).GetProperty("admin");

        admin.GetProperty("toolsAvailable").GetBoolean().Should().BeTrue();
    }

    [Theory]
    [InlineData("civiti.read civiti.write")]
    [InlineData("civiti.read civiti.admin.read civiti.admin.write")]
    public async Task ReturnsNoAccountIdentifiers(string scope)
    {
        _access.Setup(a => a.EnabledSinceAsync(ProfileId, It.IsAny<CancellationToken>())).ReturnsAsync((DateTime?)null);

        var json = await WhoAmIAsync(Token(scope));

        foreach (var name in new[] { "sub", "role", "issuer", "audience" })
        {
            json.TryGetProperty(name, out _).Should().BeFalse(name);
        }
        json.GetRawText().Should().NotContain(Sub).And.NotContain(Issuer).And.NotContain("civiti-mcp");
        json.GetRawText().Should().NotContain(ProfileId.ToString());
    }

    /// <summary>
    /// whoami keeps its own copy of the scopes Civiti.Auth can grant, because Civiti.Mcp doesn't
    /// reference Civiti.Auth. A scope added to <c>AdminScopeFilter</c> alone would never be listed.
    /// </summary>
    [Fact]
    public void KnownScopes_AreExactlyTheScopesCivitiAuthCanGrant()
    {
        static IEnumerable<string> KnownScopesOf(Type type) =>
            (IEnumerable<string>)type.GetField("KnownScopes", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        KnownScopesOf(typeof(WhoAmITools)).Should().BeEquivalentTo(KnownScopesOf(typeof(AdminScopeFilter)));
    }
}
