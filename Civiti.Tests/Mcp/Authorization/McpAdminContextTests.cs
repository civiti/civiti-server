using System.Security.Claims;
using Civiti.Application.Services;
using Civiti.Domain.Exceptions;
using Civiti.Mcp.Authorization;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OpenIddict.Abstractions;

namespace Civiti.Tests.Mcp.Authorization;

/// <summary>
/// The admin gate's authorization matrix (auth-design.md §9). Each row is a caller the gate must
/// refuse for exactly one reason, plus the one that passes.
/// </summary>
public class McpAdminContextTests
{
    private const string Sub = "7ca37f79-28f5-4d80-be8a-f5c15c315e8f";
    private static readonly Guid ProfileId = Guid.NewGuid();

    private readonly Mock<IUserService> _users = new();
    private readonly Mock<IMcpAdminAccessReader> _access = new();

    public McpAdminContextTests()
    {
        _users.Setup(u => u.GetUserIdAsync(Sub, It.IsAny<CancellationToken>())).ReturnsAsync(ProfileId);
        _access.Setup(a => a.IsEnabledAsync(ProfileId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
    }

    private McpAdminContext Gate(ClaimsPrincipal principal)
    {
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.SetupGet(a => a.HttpContext).Returns(new DefaultHttpContext { User = principal });
        return new McpAdminContext(accessor.Object, _users.Object, _access.Object, NullLogger<McpAdminContext>.Instance);
    }

    private static ClaimsPrincipal Token(string? scope, string? role = "admin", string? sub = Sub, string? clientId = "claude-code")
    {
        var claims = new List<Claim>();
        if (sub is not null) claims.Add(new Claim(OpenIddictConstants.Claims.Subject, sub));
        if (scope is not null) claims.Add(new Claim(OpenIddictConstants.Claims.Scope, scope));
        if (role is not null) claims.Add(new Claim(OpenIddictConstants.Claims.Role, role));
        if (clientId is not null) claims.Add(new Claim(OpenIddictConstants.Claims.ClientId, clientId));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "Bearer"));
    }

    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());

    private static string? ReasonOf(CitizenAuthResult<AdminContext> result) =>
        result.ErrorPayload?.GetType().GetProperty("reason")?.GetValue(result.ErrorPayload) as string;

    public static TheoryData<string, string?, string?, string> RefusedCallers => new()
    {
        // name, scope, role, expected reason (checked on both the read and the write gate)
        { "citizen token", "civiti.read civiti.write", "admin", "missing_scope" },
        { "admin role without an admin scope", "civiti.read", "admin", "missing_scope" },
        { "admin scope without the admin role", "civiti.admin.read civiti.admin.write", "user", "not_admin" },
        { "admin scope without any role claim", "civiti.admin.read civiti.admin.write", null, "not_admin" },
    };

    [Theory]
    [MemberData(nameof(RefusedCallers))]
    public async Task RefusesEachIncompleteCaller(string caller, string? scope, string? role, string reason)
    {
        var gate = Gate(Token(scope, role));

        (await gate.RequireAdminReadAsync()).Should().Match<CitizenAuthResult<AdminContext>>(r => !r.Authorized, caller);
        ReasonOf(await gate.RequireAdminReadAsync()).Should().Be(reason, caller);
        ReasonOf(await gate.RequireAdminWriteAsync()).Should().Be(reason, caller);
        _access.Verify(a => a.IsEnabledAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task NoToken_IsUnauthenticated()
    {
        var gate = Gate(Anonymous);

        ReasonOf(await gate.RequireAdminReadAsync()).Should().Be("unauthenticated");
        ReasonOf(await gate.RequireAdminWriteAsync()).Should().Be("unauthenticated");
    }

    [Fact]
    public async Task NoSubject_IsRefused()
    {
        var gate = Gate(Token("civiti.admin.read civiti.admin.write", sub: null));

        ReasonOf(await gate.RequireAdminReadAsync()).Should().Be("missing_subject");
    }

    [Fact]
    public async Task ScopeAndRole_WithTheOptInOff_IsDisabled()
    {
        _access.Setup(a => a.IsEnabledAsync(ProfileId, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var gate = Gate(Token("civiti.admin.read civiti.admin.write"));

        ReasonOf(await gate.RequireAdminReadAsync()).Should().Be("mcp_admin_disabled");
        ReasonOf(await gate.RequireAdminWriteAsync()).Should().Be("mcp_admin_disabled");
    }

    [Fact]
    public async Task OptInSwitchedOffMidSession_RefusesTheVeryNextCall()
    {
        _access.SetupSequence(a => a.IsEnabledAsync(ProfileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true)
            .ReturnsAsync(false);
        var gate = Gate(Token("civiti.admin.write"));

        (await gate.RequireAdminWriteAsync()).Authorized.Should().BeTrue();
        ReasonOf(await gate.RequireAdminWriteAsync()).Should().Be("mcp_admin_disabled");
    }

    [Fact]
    public async Task NoProfile_IsRefused()
    {
        _users.Setup(u => u.GetUserIdAsync(Sub, It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)null);
        var gate = Gate(Token("civiti.admin.read"));

        ReasonOf(await gate.RequireAdminReadAsync()).Should().Be("user_profile_missing");
    }

    [Fact]
    public async Task DeletedProfile_IsRefused()
    {
        _users.Setup(u => u.GetUserIdAsync(Sub, It.IsAny<CancellationToken>())).ThrowsAsync(new AccountDeletedException());
        var gate = Gate(Token("civiti.admin.read"));

        ReasonOf(await gate.RequireAdminReadAsync()).Should().Be("user_profile_missing");
    }

    [Fact]
    public async Task ReadScopeOnly_PassesReadButNotWrite()
    {
        var gate = Gate(Token("civiti.admin.read"));

        (await gate.RequireAdminReadAsync()).Authorized.Should().BeTrue();
        ReasonOf(await gate.RequireAdminWriteAsync()).Should().Be("missing_scope");
    }

    [Fact]
    public async Task WriteScopeOnly_PassesWriteButNotRead()
    {
        var gate = Gate(Token("civiti.admin.write"));

        (await gate.RequireAdminWriteAsync()).Authorized.Should().BeTrue();
        ReasonOf(await gate.RequireAdminReadAsync()).Should().Be("missing_scope");
    }

    [Fact]
    public async Task EverythingInPlace_PassesWithTheAdminsIdentityAndClient()
    {
        var gate = Gate(Token("civiti.read civiti.admin.read civiti.admin.write", clientId: "claude-code"));

        var result = await gate.RequireAdminWriteAsync();

        result.Authorized.Should().BeTrue();
        result.Context.Should().Be(new AdminContext(Sub, ProfileId, "claude-code"));
    }
}
