using System.Security.Claims;
using Civiti.Application.Services;
using Civiti.Domain.Exceptions;
using Civiti.Mcp.Authorization;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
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

    /// <summary>When access was last switched on. The fraction matters: a token's iat is whole seconds.</summary>
    private static readonly DateTime SwitchedOnAt = new(2026, 12, 15, 10, 0, 0, 500, DateTimeKind.Utc);

    /// <summary>Marks a token with no iat at all.</summary>
    private static readonly DateTimeOffset NoIssueTime = DateTimeOffset.MinValue;

    private readonly Mock<IUserService> _users = new();
    private readonly Mock<IMcpAdminAccessReader> _access = new();

    public McpAdminContextTests()
    {
        _users.Setup(u => u.GetUserIdAsync(Sub, It.IsAny<CancellationToken>())).ReturnsAsync(ProfileId);
        _access.Setup(a => a.EnabledSinceAsync(ProfileId, It.IsAny<CancellationToken>())).ReturnsAsync(SwitchedOnAt);
    }

    private McpAdminContext Gate(ClaimsPrincipal principal, ILogger<McpAdminContext>? logger = null)
    {
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.SetupGet(a => a.HttpContext).Returns(new DefaultHttpContext { User = principal });
        return new McpAdminContext(accessor.Object, _users.Object, _access.Object, logger ?? NullLogger<McpAdminContext>.Instance);
    }

    /// <param name="issuedAt">The token's iat; by default five minutes after <see cref="SwitchedOnAt"/>.
    /// <see cref="NoIssueTime"/> leaves it out.</param>
    private static ClaimsPrincipal Token(
        string? scope, string? role = "admin", string? sub = Sub, string? clientId = "claude-code", DateTimeOffset? issuedAt = null)
    {
        var claims = new List<Claim>();
        if (sub is not null) claims.Add(new Claim(OpenIddictConstants.Claims.Subject, sub));
        if (scope is not null) claims.Add(new Claim(OpenIddictConstants.Claims.Scope, scope));
        if (role is not null) claims.Add(new Claim(OpenIddictConstants.Claims.Role, role));
        if (clientId is not null) claims.Add(new Claim(OpenIddictConstants.Claims.ClientId, clientId));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "Bearer"));
        if (issuedAt != NoIssueTime)
        {
            // OpenIddict validation maps a JWT's iat to this private claim, at whole-second precision.
            principal.SetCreationDate(issuedAt ?? new DateTimeOffset(SwitchedOnAt).AddMinutes(5));
        }
        return principal;
    }

    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());

    private static string? ReasonOf(CitizenAuthResult<AdminContext> result) =>
        result.ErrorPayload?.GetType().GetProperty("reason")?.GetValue(result.ErrorPayload) as string;

    private static string? MessageOf(CitizenAuthResult<AdminContext> result) =>
        result.ErrorPayload?.GetType().GetProperty("message")?.GetValue(result.ErrorPayload) as string;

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
        _access.Verify(a => a.EnabledSinceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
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
        _access.Setup(a => a.EnabledSinceAsync(ProfileId, It.IsAny<CancellationToken>())).ReturnsAsync((DateTime?)null);
        var gate = Gate(Token("civiti.admin.read civiti.admin.write"));

        ReasonOf(await gate.RequireAdminReadAsync()).Should().Be("mcp_admin_disabled");
        ReasonOf(await gate.RequireAdminWriteAsync()).Should().Be("mcp_admin_disabled");
    }

    [Fact]
    public async Task OptInSwitchedOffMidSession_RefusesTheVeryNextCall()
    {
        _access.SetupSequence(a => a.EnabledSinceAsync(ProfileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SwitchedOnAt)
            .ReturnsAsync((DateTime?)null);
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

    // ── Messages: each refusal says what to do next ──────────────────────────────────

    [Fact]
    public async Task EachRefusal_SaysWhatToDoNext()
    {
        ReasonAndMessage(await Gate(Anonymous).RequireAdminReadAsync())
            .Should().Be(("unauthenticated", "Bearer token required."));

        ReasonAndMessage(await Gate(Token("civiti.read civiti.write")).RequireAdminReadAsync())
            .Should().Be(("missing_scope",
                "This connection wasn't granted 'civiti.admin.read'. Admin tools need the separate Civiti admin connector; "
                + "the steps are at https://civiti.ro/admin/asistent-ai (civiti.ro → Admin → Asistent AI)."));
        ReasonAndMessage(await Gate(Token("civiti.read civiti.write")).RequireAdminWriteAsync())
            .Should().Be(("missing_scope",
                "This connection wasn't granted 'civiti.admin.write'. Admin tools need the separate Civiti admin connector; "
                + "the steps are at https://civiti.ro/admin/asistent-ai (civiti.ro → Admin → Asistent AI)."));

        ReasonAndMessage(await Gate(Token("civiti.admin.read", sub: null)).RequireAdminReadAsync())
            .Should().Be(("missing_subject", "Bearer token has no sub claim."));

        ReasonAndMessage(await Gate(Token("civiti.admin.read", role: "user")).RequireAdminReadAsync())
            .Should().Be(("not_admin", "Admin tools are for Civiti admins only, and this account isn't one."));

        _users.Setup(u => u.GetUserIdAsync(Sub, It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)null);
        ReasonAndMessage(await Gate(Token("civiti.admin.read")).RequireAdminReadAsync())
            .Should().Be(("user_profile_missing",
                "No active Civiti profile is linked to this account, so the admin tools aren't available."));

        _users.Setup(u => u.GetUserIdAsync(Sub, It.IsAny<CancellationToken>())).ReturnsAsync(ProfileId);
        _access.Setup(a => a.EnabledSinceAsync(ProfileId, It.IsAny<CancellationToken>())).ReturnsAsync((DateTime?)null);
        ReasonAndMessage(await Gate(Token("civiti.admin.read")).RequireAdminReadAsync())
            .Should().Be(("mcp_admin_disabled",
                "MCP admin access is switched off for this account. The account's owner can switch it on at "
                + "https://civiti.ro/admin/asistent-ai (civiti.ro → Admin → Asistent AI), then connect the admin connector again. "
                + "It can't be switched on from here."));
    }

    // ── Switching on is a full reset: tokens from before it are refused ───────────────

    [Fact]
    public async Task ATokenIssuedBeforeTheLastSwitchOn_IsRefused()
    {
        // Made while access was off, or before an earlier switch-off. Switch-on revoked its refresh
        // token; this ends the access token it still holds.
        var gate = Gate(Token("civiti.admin.read civiti.admin.write", issuedAt: new DateTimeOffset(SwitchedOnAt).AddMinutes(-3)));

        ReasonAndMessage(await gate.RequireAdminReadAsync()).Should().Be(("connected_before_switch_on",
            "This admin connection was made before MCP admin access was last switched on, so it can't use the admin tools. "
            + "Disconnect the Civiti admin connector and connect it again; the steps are at "
            + "https://civiti.ro/admin/asistent-ai (civiti.ro → Admin → Asistent AI)."));
        ReasonOf(await gate.RequireAdminWriteAsync()).Should().Be("connected_before_switch_on");
    }

    [Theory]
    // iat is whole seconds; access was switched on at 10:00:00.500.
    [InlineData("10:00:00", false)] // the same second, so possibly before: refused
    [InlineData("10:00:01", true)]  // the next second: passes
    [InlineData("09:59:59", false)]
    public async Task TheSwitchOnBoundary_IsPinned(string issuedAtUtc, bool passes)
    {
        var issuedAt = new DateTimeOffset(DateTime.Parse($"2026-12-15T{issuedAtUtc}Z").ToUniversalTime());

        var result = await Gate(Token("civiti.admin.read", issuedAt: issuedAt)).RequireAdminReadAsync();

        result.Authorized.Should().Be(passes);
        if (!passes)
        {
            ReasonOf(result).Should().Be("connected_before_switch_on");
        }
    }

    [Fact]
    public async Task TheSwitchOnTime_IsComparedAsUtc_WhateverKindTheDatabaseReturns()
    {
        // SQLite hands back DateTimeKind.Unspecified; it is still UTC.
        _access.Setup(a => a.EnabledSinceAsync(ProfileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(DateTime.SpecifyKind(SwitchedOnAt, DateTimeKind.Unspecified));

        (await Gate(Token("civiti.admin.read")).RequireAdminReadAsync()).Authorized.Should().BeTrue();
        ReasonOf(await Gate(Token("civiti.admin.read", issuedAt: new DateTimeOffset(SwitchedOnAt).AddMinutes(-1))).RequireAdminReadAsync())
            .Should().Be("connected_before_switch_on");
    }

    [Fact]
    public async Task ATokenWithoutAnIssueTime_IsRefused()
    {
        var gate = Gate(Token("civiti.admin.read civiti.admin.write", issuedAt: NoIssueTime));

        ReasonAndMessage(await gate.RequireAdminReadAsync()).Should().Be(("missing_issued_at", "Bearer token has no issue time."));
        ReasonOf(await gate.RequireAdminWriteAsync()).Should().Be("missing_issued_at");
    }

    [Fact]
    public async Task ATokenFromBeforeTheSwitchOn_LogsTheRefusal()
    {
        var logger = new Mock<ILogger<McpAdminContext>>();

        await Gate(Token("civiti.admin.read", issuedAt: new DateTimeOffset(SwitchedOnAt).AddMinutes(-1)), logger.Object)
            .RequireAdminReadAsync();

        logger.Verify(l => l.Log(
            LogLevel.Warning,
            It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state.ToString()!.Contains(Sub) && state.ToString()!.Contains("claude-code")),
            It.IsAny<Exception?>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    private static (string?, string?) ReasonAndMessage(CitizenAuthResult<AdminContext> result) =>
        (ReasonOf(result), MessageOf(result));

    // ── DescribeAsync: the same checks, for whoami ───────────────────────────────────

    public static TheoryData<string, string?, string?, bool?, bool> AdminScopedCallers => new()
    {
        // name, role, sub, opt-in (null = no profile), passes
        { "admin, opted in", "admin", Sub, true, true },
        { "admin, access off", "admin", Sub, false, false },
        { "admin, opted in, token from before the switch-on", "admin", "before-switch-on", true, false },
        { "admin, no profile", "admin", Sub, null, false },
        { "not an admin", "user", Sub, true, false },
        { "no role claim", null, Sub, true, false },
        { "no sub", "admin", null, true, false },
    };

    [Theory]
    [MemberData(nameof(AdminScopedCallers))]
    public async Task Describe_GivesTheGatesOwnVerdict(string caller, string? role, string? sub, bool? optIn, bool passes)
    {
        if (optIn is null)
        {
            _users.Setup(u => u.GetUserIdAsync(Sub, It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)null);
        }
        else
        {
            _access.Setup(a => a.EnabledSinceAsync(ProfileId, It.IsAny<CancellationToken>())).ReturnsAsync(optIn.Value ? SwitchedOnAt : null);
        }

        foreach (var scope in new[] { "civiti.admin.read", "civiti.admin.write" })
        {
            var gate = sub == "before-switch-on"
                ? Gate(Token($"civiti.read {scope}", role, Sub, issuedAt: new DateTimeOffset(SwitchedOnAt).AddMinutes(-1)))
                : Gate(Token($"civiti.read {scope}", role, sub));
            var call = scope == "civiti.admin.read" ? await gate.RequireAdminReadAsync() : await gate.RequireAdminWriteAsync();

            var status = await gate.DescribeAsync();

            status.Should().NotBeNull(caller);
            status!.ToolsAvailable.Should().Be(passes, caller);
            status.ToolsAvailable.Should().Be(call.Authorized, caller);
            status.Reason.Should().Be(ReasonOf(call), caller);
            status.Message.Should().Be(MessageOf(call), caller);
        }
    }

    [Theory]
    [InlineData("civiti.read civiti.write offline_access", "admin")]
    [InlineData("civiti.read", "user")]
    [InlineData("\tciviti.admin.read", "admin")]
    public async Task Describe_SaysNothing_WithoutAnAdminScope(string scope, string role)
    {
        var status = await Gate(Token(scope, role)).DescribeAsync();

        status.Should().BeNull();
        _users.Verify(u => u.GetUserIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _access.Verify(a => a.EnabledSinceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Describe_SaysNothing_WhenAnonymous()
    {
        (await Gate(Anonymous).DescribeAsync()).Should().BeNull();
    }

    /// <summary>
    /// An admin tool call logs its refusal; whoami must too, or whoever holds an admin-scoped token
    /// after a switch-off could poll it quietly to see when access comes back on.
    /// </summary>
    [Fact]
    public async Task Describe_LogsARefusal_AtInformation()
    {
        _access.Setup(a => a.EnabledSinceAsync(ProfileId, It.IsAny<CancellationToken>())).ReturnsAsync((DateTime?)null);
        var logger = new Mock<ILogger<McpAdminContext>>();

        await Gate(Token("civiti.read civiti.admin.read"), logger.Object).DescribeAsync();

        logger.Verify(l => l.Log(
            LogLevel.Information,
            It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state.ToString()!.Contains("mcp_admin_disabled")
                && state.ToString()!.Contains(Sub)
                && state.ToString()!.Contains("claude-code")),
            It.IsAny<Exception?>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
        logger.Verify(l => l.Log(
            LogLevel.Warning,
            It.IsAny<EventId>(),
            It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception?>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Never);
    }

    [Fact]
    public async Task Describe_LogsNothing_WhenTheToolsAreAvailable()
    {
        var logger = new Mock<ILogger<McpAdminContext>>();

        var status = await Gate(Token("civiti.read civiti.admin.read"), logger.Object).DescribeAsync();

        status!.ToolsAvailable.Should().BeTrue();
        logger.Verify(l => l.Log(
            It.IsAny<LogLevel>(),
            It.IsAny<EventId>(),
            It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception?>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Never);
    }
}
