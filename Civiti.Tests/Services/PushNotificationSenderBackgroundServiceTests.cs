using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using Civiti.Infrastructure.Data;
using Civiti.Infrastructure.Configuration;
using Civiti.Domain.Entities;
using Civiti.Application.Push.Models;
using Civiti.Infrastructure.Services;
using Civiti.Infrastructure.Services.Push;
using Civiti.Tests.Helpers;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;

namespace Civiti.Tests.Services;

public class PushNotificationSenderBackgroundServiceTests : IDisposable
{
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<ILogger<PushNotificationSenderBackgroundService>> _logger = new();
    private readonly ExpoPushConfiguration _config = new() { BatchSize = 100 };

    public void Dispose() => _dbFactory.Dispose();

    private IServiceScopeFactory CreateScopeFactory()
    {
        var factory = new Mock<IServiceScopeFactory>();
        factory.Setup(f => f.CreateScope()).Returns(() =>
        {
            var scope = new Mock<IServiceScope>();
            var sp = new Mock<IServiceProvider>();
            sp.Setup(s => s.GetService(typeof(CivitiDbContext)))
                .Returns(_dbFactory.CreateContext());
            scope.Setup(s => s.ServiceProvider).Returns(sp.Object);
            return scope.Object;
        });
        return factory.Object;
    }

    private (Guid userId, string token) SeedUserWithToken(bool pushEnabled = true)
    {
        using var db = _dbFactory.CreateContext();
        var user = TestDataBuilder.CreateUser();
        user.PushNotificationsEnabled = pushEnabled;
        db.UserProfiles.Add(user);

        var pushToken = new PushToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            Token = $"ExponentPushToken[{Guid.NewGuid():N}]",
            Platform = PushTokenPlatform.Ios
        };
        db.PushTokens.Add(pushToken);
        db.SaveChanges();
        return (user.Id, pushToken.Token);
    }

    private string AddToken(Guid userId, string name)
    {
        using var db = _dbFactory.CreateContext();
        var token = $"ExponentPushToken[{name}]";
        db.PushTokens.Add(new PushToken
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Token = token,
            Platform = PushTokenPlatform.Ios
        });
        db.SaveChanges();
        return token;
    }

    /// <summary>
    /// Starts the service, writes a single message, and waits deterministically.
    /// For tests expecting HTTP calls, waits for the handler to be invoked
    /// <paramref name="expectedCalls"/> times. Then awaits <c>ExecuteTask</c> so all
    /// post-HTTP processing (e.g. DB deletes) completes before returning.
    /// </summary>
    private async Task<int> StartServiceWithMessageAsync(
        PushNotificationMessage message, TestHttpHandler handler, int expectedCalls = 0)
    {
        var channel = Channel.CreateUnbounded<PushNotificationMessage>();
        await channel.Writer.WriteAsync(message);
        channel.Writer.Complete();

        var httpFactory = new Mock<IHttpClientFactory>();
        httpFactory.Setup(f => f.CreateClient("ExpoPush"))
            .Returns(() => new HttpClient(handler, disposeHandler: false));

        var service = new PushNotificationSenderBackgroundService(
            channel.Reader, CreateScopeFactory(), httpFactory.Object, _config, _logger.Object);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await service.StartAsync(cts.Token);

        if (expectedCalls > 0)
            await handler.WaitForCallsAsync(expectedCalls, TimeSpan.FromSeconds(3));

        // The service exits its loop when the channel completes, so ExecuteTask
        // resolves after all in-flight processing (including post-HTTP DB work)
        // finishes — no cancellation needed, no timing assumptions.
        service.ExecuteTask.Should().NotBeNull("service should have been started");
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));

        return handler.CallCount;
    }

    [Fact]
    public async Task Should_Skip_When_PushNotifications_Disabled()
    {
        var (userId, _) = SeedUserWithToken(pushEnabled: false);
        var handler = TestHttpHandler.AlwaysReturn(OkExpoResponse());

        var calls = await StartServiceWithMessageAsync(
            new PushNotificationMessage(userId, "Title", "Body"), handler);

        calls.Should().Be(0);
    }

    [Fact]
    public async Task ForceSend_Should_Bypass_Preference_Check()
    {
        var (userId, _) = SeedUserWithToken(pushEnabled: false);
        var handler = TestHttpHandler.AlwaysReturn(OkExpoResponse());

        var calls = await StartServiceWithMessageAsync(
            new PushNotificationMessage(userId, "Title", "Body", ForceSend: true), handler,
            expectedCalls: 1);

        calls.Should().Be(1);
    }

    [Fact]
    public async Task Should_Remove_DeviceNotRegistered_Token()
    {
        var (userId, tokenValue) = SeedUserWithToken();
        var handler = TestHttpHandler.AlwaysReturn(DeviceNotRegisteredExpoResponse());

        await StartServiceWithMessageAsync(
            new PushNotificationMessage(userId, "Title", "Body"), handler,
            expectedCalls: 1);

        // Service is already stopped — all processing is complete
        using var db = _dbFactory.CreateContext();
        db.PushTokens.Any(pt => pt.Token == tokenValue).Should().BeFalse();
    }

    [Fact]
    public async Task Should_Retry_Once_On_Http_Error_Then_Succeed()
    {
        var (userId, _) = SeedUserWithToken();
        int attempt = 0;
        var handler = new TestHttpHandler(_ =>
            Interlocked.Increment(ref attempt) == 1
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    { Content = new StringContent("server error") }
                : new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent(OkExpoResponse()) });

        var calls = await StartServiceWithMessageAsync(
            new PushNotificationMessage(userId, "Title", "Body"), handler,
            expectedCalls: 2);

        calls.Should().Be(2);
    }

    [Fact]
    public async Task Should_Log_Error_And_Drop_When_Both_Attempts_Fail()
    {
        var (userId, _) = SeedUserWithToken();
        var handler = new TestHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.InternalServerError)
                { Content = new StringContent("server error") });

        var calls = await StartServiceWithMessageAsync(
            new PushNotificationMessage(userId, "Title", "Body"), handler,
            expectedCalls: 2);

        calls.Should().Be(2);

        _logger.Verify(
            x => x.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, _) => v.ToString()!.Contains("Failed to send push batch")),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task Should_Send_One_By_One_When_Tokens_Belong_To_Different_Projects()
    {
        var (userId, firstToken) = SeedUserWithToken();
        var secondToken = AddToken(userId, "other-project");
        var requests = new ConcurrentQueue<string[]>();
        var handler = new TestHttpHandler(request =>
        {
            var tokens = ReadTokens(request);
            requests.Enqueue(tokens);
            return tokens.Length > 1 ? MixedProjectsResponse(tokens) : Json(HttpStatusCode.OK, OkExpoResponse());
        });

        await StartServiceWithMessageAsync(
            new PushNotificationMessage(userId, "Title", "Body"), handler,
            expectedCalls: 3);

        requests.Should().HaveCount(3);
        requests.First().Should().BeEquivalentTo(firstToken, secondToken);
        requests.Skip(1).Select(r => r.Should().ContainSingle().Subject)
            .Should().BeEquivalentTo(firstToken, secondToken);

        using var db = _dbFactory.CreateContext();
        db.PushTokens.Count(pt => pt.UserId == userId).Should().Be(2);
    }

    [Fact]
    public async Task Should_Remove_Only_The_Stale_Token_When_Sending_One_By_One()
    {
        var (userId, validToken) = SeedUserWithToken();
        var staleToken = AddToken(userId, "stale");
        var handler = new TestHttpHandler(request =>
        {
            var tokens = ReadTokens(request);
            if (tokens.Length > 1) return MixedProjectsResponse(tokens);
            return Json(HttpStatusCode.OK,
                tokens[0] == staleToken ? DeviceNotRegisteredExpoResponse() : OkExpoResponse());
        });

        await StartServiceWithMessageAsync(
            new PushNotificationMessage(userId, "Title", "Body"), handler,
            expectedCalls: 3);

        using var db = _dbFactory.CreateContext();
        db.PushTokens.Where(pt => pt.UserId == userId).Select(pt => pt.Token).ToList()
            .Should().Equal(validToken);
    }

    [Fact]
    public async Task Should_Deliver_To_Other_Tokens_When_One_Is_Refused_On_Its_Own()
    {
        var (userId, _) = SeedUserWithToken();
        var refusedToken = AddToken(userId, "refused");
        AddToken(userId, "third");
        var delivered = new ConcurrentQueue<string>();
        var handler = new TestHttpHandler(request =>
        {
            var tokens = ReadTokens(request);
            if (tokens.Length > 1) return MixedProjectsResponse(tokens);
            if (tokens[0] == refusedToken) return Json(HttpStatusCode.BadRequest, "{}");
            delivered.Enqueue(tokens[0]);
            return Json(HttpStatusCode.OK, OkExpoResponse());
        });

        var calls = await StartServiceWithMessageAsync(
            new PushNotificationMessage(userId, "Title", "Body"), handler,
            expectedCalls: 4);

        calls.Should().Be(4);
        delivered.Should().HaveCount(2).And.NotContain(refusedToken);
    }

    [Fact]
    public async Task Should_Not_Resend_A_Refused_Single_Token()
    {
        var (userId, tokenValue) = SeedUserWithToken();
        var handler = new TestHttpHandler(_ => Json(HttpStatusCode.BadRequest, "{}"));

        var calls = await StartServiceWithMessageAsync(
            new PushNotificationMessage(userId, "Title", "Body"), handler,
            expectedCalls: 1);

        calls.Should().Be(1);
        using var db = _dbFactory.CreateContext();
        db.PushTokens.Any(pt => pt.Token == tokenValue).Should().BeTrue();
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task Should_Retry_The_Whole_Batch_Once_When_Its_Content_Was_Not_Refused(HttpStatusCode statusCode)
    {
        var (userId, _) = SeedUserWithToken();
        AddToken(userId, "second");
        var tokensPerRequest = new ConcurrentQueue<int>();
        var handler = new TestHttpHandler(request =>
        {
            tokensPerRequest.Enqueue(ReadTokens(request).Length);
            return Json(statusCode, "{}");
        });

        await StartServiceWithMessageAsync(
            new PushNotificationMessage(userId, "Title", "Body"), handler,
            expectedCalls: 2);

        tokensPerRequest.Should().Equal(2, 2);
    }

    [Fact]
    public async Task Should_Not_Log_Tokens_Named_In_A_Refusal()
    {
        var (userId, tokenValue) = SeedUserWithToken();
        AddToken(userId, "second-phone");
        var handler = new TestHttpHandler(request =>
        {
            var tokens = ReadTokens(request);
            return tokens.Length > 1 ? MixedProjectsResponse(tokens) : Json(HttpStatusCode.OK, OkExpoResponse());
        });

        await StartServiceWithMessageAsync(
            new PushNotificationMessage(userId, "Title", "Body"), handler,
            expectedCalls: 3);

        var logged = string.Join('\n', _logger.Invocations
            .Where(i => i.Method.Name == nameof(ILogger.Log))
            .Select(i => $"{i.Arguments[2]} {i.Arguments[3]}"));
        logged.Should().Contain("PUSH_TOO_MANY_EXPERIENCE_IDS")
            .And.NotContain(tokenValue).And.NotContain("second-phone");
    }

    private static string[] ReadTokens(HttpRequestMessage request)
    {
        using var body = JsonDocument.Parse(request.Content!.ReadAsStream());
        return body.RootElement.EnumerateArray().Select(m => m.GetProperty("to").GetString()!).ToArray();
    }

    private static HttpResponseMessage Json(HttpStatusCode statusCode, string body) =>
        new(statusCode) { Content = new StringContent(body) };

    /// <summary>Expo's answer when one request holds tokens of more than one project.</summary>
    private static HttpResponseMessage MixedProjectsResponse(string[] tokens) =>
        Json(HttpStatusCode.BadRequest, JsonSerializer.Serialize(new
        {
            errors = new[]
            {
                new
                {
                    code = "PUSH_TOO_MANY_EXPERIENCE_IDS",
                    message = "All push notification messages in the same request must be for the same project.",
                    details = tokens.Select((token, i) => (token, i)).ToDictionary(x => $"@owner/app-{x.i}", x => new[] { x.token })
                }
            }
        }));

    private static string OkExpoResponse() =>
        """{"data":[{"status":"ok"}]}""";

    private static string DeviceNotRegisteredExpoResponse() =>
        """{"data":[{"status":"error","details":{"error":"DeviceNotRegistered"}}]}""";

    private class TestHttpHandler(
        Func<HttpRequestMessage, HttpResponseMessage> factory) : HttpMessageHandler
    {
        private int _callCount;
        private TaskCompletionSource? _tcs;
        private int _targetCalls;

        public int CallCount => Volatile.Read(ref _callCount);

        public static TestHttpHandler AlwaysReturn(string jsonBody) =>
            new(_ => new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(jsonBody) });

        public Task WaitForCallsAsync(int count, TimeSpan timeout)
        {
            _targetCalls = count;
            _tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            if (Volatile.Read(ref _callCount) >= count)
                _tcs.TrySetResult();

            return _tcs.Task.WaitAsync(timeout);
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var result = factory(request);
            if (Interlocked.Increment(ref _callCount) >= _targetCalls)
                _tcs?.TrySetResult();
            return Task.FromResult(result);
        }
    }
}
