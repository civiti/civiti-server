using System.Net;
using Civiti.Infrastructure.Configuration;
using Civiti.Infrastructure.Services.Supabase;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Civiti.Tests.Services;

public class SupabaseServiceTests
{
    private static readonly SupabaseConfiguration Config = new()
    {
        Url = "https://project.supabase.test",
        PublishableKey = "sb_publishable_test",
        ServiceRoleKey = "sb_secret_test"
    };

    [Fact]
    public async Task CheckHealthAsync_Should_Send_Only_The_Publishable_Key()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK);

        var healthy = await CreateService(handler).CheckHealthAsync();

        healthy.Should().BeTrue();
        HttpRequestMessage request = handler.Requests.Should().ContainSingle().Subject;
        request.RequestUri.Should().Be("https://project.supabase.test/auth/v1/health");
        request.Headers.GetValues("apikey").Should().Equal("sb_publishable_test");
        request.Headers.Authorization.Should().BeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task CheckHealthAsync_Should_Report_Unhealthy_When_Supabase_Does_Not_Answer_Ok(HttpStatusCode statusCode)
    {
        var healthy = await CreateService(new RecordingHandler(statusCode)).CheckHealthAsync();

        healthy.Should().BeFalse();
    }

    private static SupabaseService CreateService(HttpMessageHandler handler)
    {
        var httpFactory = new Mock<IHttpClientFactory>();
        httpFactory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        return new SupabaseService(NullLogger<SupabaseService>.Instance, Config, httpFactory.Object);
    }

    private sealed class RecordingHandler(HttpStatusCode statusCode) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(statusCode));
        }
    }
}
