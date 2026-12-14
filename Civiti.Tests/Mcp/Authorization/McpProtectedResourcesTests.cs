using System.Text.Json;
using Civiti.Mcp.Authorization;
using FluentAssertions;
using Microsoft.AspNetCore.Http;

namespace Civiti.Tests.Mcp.Authorization;

/// <summary>
/// What each MCP connector advertises. The citizen connector (/mcp) must keep exactly what it
/// advertised before the admin connector existed; the admin connector (/mcp/admin) names the
/// admin scopes so Claude requests them.
/// </summary>
public class McpProtectedResourcesTests
{
    private const string Origin = "https://mcp.example.test";
    private const string Issuer = "https://auth.example.test";

    [Theory]
    [InlineData("/mcp/admin", true)]
    [InlineData("/MCP/Admin", true)]
    [InlineData("/mcp/admin/", true)]
    [InlineData("/mcp", false)]
    [InlineData("/mcp/public", false)]
    [InlineData("/mcp/administrator", false)]
    [InlineData("/mcp/adminx", false)]
    [InlineData("/", false)]
    public void IsAdminConnectorPath_MatchesOnlyTheAdminMount(string path, bool expected)
    {
        McpProtectedResources.IsAdminConnectorPath(new PathString(path)).Should().Be(expected);
    }

    [Fact]
    public void CitizenChallenge_IsUnchanged_RootMetadataAndNoScope()
    {
        McpProtectedResources.MetadataUrl(Origin, new PathString("/mcp"))
            .Should().Be($"{Origin}/.well-known/oauth-protected-resource");
        McpProtectedResources.ChallengeScope(new PathString("/mcp")).Should().BeNull();
    }

    [Fact]
    public void AdminChallenge_PointsAtItsOwnMetadataAndNamesAllFourScopes()
    {
        McpProtectedResources.MetadataUrl(Origin, new PathString("/mcp/admin"))
            .Should().Be($"{Origin}/.well-known/oauth-protected-resource/mcp/admin");
        McpProtectedResources.ChallengeScope(new PathString("/mcp/admin"))
            .Should().Be("civiti.read civiti.write civiti.admin.read civiti.admin.write");
    }

    [Fact]
    public void CitizenMetadata_SerializesToTheSameDocumentAsBefore()
    {
        var json = JsonSerializer.Serialize(McpProtectedResources.Metadata(Origin, Issuer, adminConnector: false));

        json.Should().Be(
            "{\"resource\":\"https://mcp.example.test/mcp\","
            + "\"authorization_servers\":[\"https://auth.example.test\"],"
            + "\"scopes_supported\":[\"civiti.read\",\"civiti.write\"],"
            + "\"bearer_methods_supported\":[\"header\"]}");
    }

    [Fact]
    public void AdminMetadata_HasTheAdminResourceAndAdvertisesTheAdminScopes()
    {
        var json = JsonSerializer.Serialize(McpProtectedResources.Metadata(Origin, Issuer, adminConnector: true));

        json.Should().Be(
            "{\"resource\":\"https://mcp.example.test/mcp/admin\","
            + "\"authorization_servers\":[\"https://auth.example.test\"],"
            + "\"scopes_supported\":[\"civiti.read\",\"civiti.write\",\"civiti.admin.read\",\"civiti.admin.write\"],"
            + "\"bearer_methods_supported\":[\"header\"]}");
    }

    [Fact]
    public void AdminConnectorScopes_UseTheGateScopeNames()
    {
        // The challenge must name exactly the scopes IMcpAdminContext checks for.
        McpProtectedResources.AdminConnectorScopes.Should()
            .Contain(McpAdminContext.AdminReadScope).And.Contain(McpAdminContext.AdminWriteScope);
    }
}
