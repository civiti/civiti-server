using System.Security.Claims;
using Civiti.Api.Infrastructure.Filters;
using Civiti.Application.Requests.Auth;
using Civiti.Application.Services;
using Civiti.Domain.Exceptions;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Moq;

namespace Civiti.Tests.Filters;

public class EnsureUserProfileFilterTests
{
    private readonly Mock<IUserService> _userService = new();

    private async Task<object?> InvokeAsync(params Claim[] claims)
    {
        var httpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
        return await new EnsureUserProfileFilter(_userService.Object)
            .InvokeAsync(new DefaultEndpointFilterInvocationContext(httpContext), _ => ValueTask.FromResult<object?>("endpoint ran"));
    }

    private void VerifyCreated(Times times) => _userService.Verify(s => s.GetOrCreateUserProfileAsync(
        It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<SignupMetadata?>()), times);

    [Fact]
    public async Task Creates_The_Profile_From_The_Token_When_Missing()
    {
        _userService.Setup(s => s.GetUserIdAsync("sub-1", It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)null);

        var result = await InvokeAsync(
            new Claim("sub", "sub-1"),
            new Claim("email", "ana@example.com"),
            new Claim("user_metadata", """{"full_name":"Ana Pop","avatar_url":"https://example.com/a.png"}"""));

        result.Should().Be("endpoint ran");
        _userService.Verify(s => s.GetOrCreateUserProfileAsync(
            "sub-1", "ana@example.com", "Ana Pop", "https://example.com/a.png", It.IsAny<SignupMetadata?>()), Times.Once);
    }

    [Fact]
    public async Task Leaves_An_Existing_Profile_Alone()
    {
        _userService.Setup(s => s.GetUserIdAsync("sub-1", It.IsAny<CancellationToken>())).ReturnsAsync(Guid.NewGuid());

        var result = await InvokeAsync(new Claim("sub", "sub-1"), new Claim("email", "ana@example.com"));

        result.Should().Be("endpoint ran");
        VerifyCreated(Times.Never());
    }

    [Fact]
    public async Task Lets_The_Endpoint_Answer_For_A_Deleted_Account()
    {
        _userService.Setup(s => s.GetUserIdAsync("sub-1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AccountDeletedException());

        var result = await InvokeAsync(new Claim("sub", "sub-1"), new Claim("email", "ana@example.com"));

        result.Should().Be("endpoint ran");
        VerifyCreated(Times.Never());
    }

    [Fact]
    public async Task Does_Nothing_Without_An_Identity()
    {
        (await InvokeAsync()).Should().Be("endpoint ran");
        _userService.VerifyNoOtherCalls();
    }
}
