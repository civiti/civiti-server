using System.Security.Claims;
using Civiti.Api.Infrastructure.Extensions;
using FluentAssertions;

namespace Civiti.Tests.Auth;

public class ClaimsPrincipalExtensionsTests
{
    [Theory]
    // Google and Apple
    [InlineData("""{"full_name":"Ana Pop","name":"ana"}""", "Ana Pop")]
    // Email sign-up in the mobile app: the local part of the address must not become public
    [InlineData("""{"display_name":"Ana"}""", "Ana")]
    [InlineData("""{"name":"Ana P."}""", "Ana P.")]
    [InlineData("""{}""", "ana.pop1987")]
    public void GetDisplayName_Prefers_The_Name_The_User_Gave(string userMetadata, string expected)
    {
        ClaimsPrincipal user = new(new ClaimsIdentity(
        [
            new Claim("user_metadata", userMetadata),
            new Claim("email", "ana.pop1987@example.com")
        ]));

        user.GetDisplayName().Should().Be(expected);
    }
}
