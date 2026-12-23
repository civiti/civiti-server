using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Civiti.Api.Endpoints;
using Civiti.Api.Infrastructure.Configuration;
using Civiti.Application.Responses.Places;
using Civiti.Application.Services;
using Civiti.Infrastructure.Services.Places;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Civiti.Tests.Endpoints;

/// <summary>
/// The mobile app is written against these answers, so they are checked as they go over the wire. The
/// host has only these endpoints: no configuration is read and no database is needed.
/// </summary>
public class PlacesEndpointsTests
{
    [Fact]
    public async Task Suggest_Should_Have_The_Agreed_Shape()
    {
        await using Host host = await Host.StartAsync();

        var (status, body) = await host.GetAsync("/api/places/suggest?q=Re%C8%99i%C8%9Ba%2014&limit=1");

        status.Should().Be(HttpStatusCode.OK);
        body.Should().Be("""
            {"items":[{"label":"Strada Reșița 14","secondaryText":"Sector 4","kind":"address","address":"Strada Reșița 14, București","latitude":44.38429,"longitude":26.10154,"district":"Sector 4","isExact":true}],"attribution":"© OpenStreetMap contributors (ODbL). Limitele sectoarelor: ANCPI (CC BY 4.0)"}
            """);
    }

    [Fact]
    public async Task Reverse_Should_Have_The_Agreed_Shape()
    {
        await using Host host = await Host.StartAsync();

        var (status, body) = await host.GetAsync("/api/places/reverse?lat=44.44682&lng=26.10389");

        status.Should().Be(HttpStatusCode.OK);
        body.Should().Be("""
            {"inServiceArea":true,"district":"Sector 1","address":"Bulevardul Dacia 71, București","street":"Bulevardul Dacia","houseNumber":"71","distanceMeters":17,"nearDistrictBorder":true,"nearbyDistricts":["Sector 2"],"attribution":"© OpenStreetMap contributors (ODbL). Limitele sectoarelor: ANCPI (CC BY 4.0)"}
            """);
    }

    [Fact]
    public async Task Reverse_Should_Answer_Outside_The_City_With_Nulls()
    {
        await using Host host = await Host.StartAsync();

        var (status, body) = await host.GetAsync("/api/places/reverse?lat=46.7712&lng=23.6236");

        status.Should().Be(HttpStatusCode.OK);
        body.Should().StartWith("""
            {"inServiceArea":false,"district":null,"address":null,"street":null,"houseNumber":null,"distanceMeters":null,"nearDistrictBorder":false,"nearbyDistricts":[],"attribution":
            """.Trim());
    }

    [Theory]
    [InlineData("/api/places/suggest")]
    [InlineData("/api/places/suggest?q=")]
    [InlineData("/api/places/suggest?q=r")]
    public async Task Suggest_Should_Answer_Too_Little_Text_With_An_Empty_List(string url)
    {
        await using Host host = await Host.StartAsync();

        var (status, body) = await host.GetAsync(url);

        status.Should().Be(HttpStatusCode.OK);
        body.Should().StartWith("""{"items":[],"attribution":""");
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-3, 1)]
    [InlineData(3, 3)]
    [InlineData(500, 10)]
    public async Task Suggest_Should_Keep_The_Limit_In_Range(int limit, int expected)
    {
        await using Host host = await Host.StartAsync();

        var (_, body) = await host.GetAsync($"/api/places/suggest?q=strada&limit={limit}");

        JsonDocument.Parse(body).RootElement.GetProperty("items").GetArrayLength().Should().Be(expected);
    }

    [Theory]
    [InlineData("/api/places/reverse")]
    [InlineData("/api/places/reverse?lat=44.4")]
    [InlineData("/api/places/reverse?lng=26.1")]
    [InlineData("/api/places/reverse?lat=NaN&lng=26.1")]
    [InlineData("/api/places/reverse?lat=44.4&lng=Infinity")]
    [InlineData("/api/places/reverse?lat=-Infinity&lng=26.1")]
    [InlineData("/api/places/reverse?lat=90.01&lng=26.1")]
    [InlineData("/api/places/reverse?lat=44.4&lng=-180.01")]
    [InlineData("/api/places/reverse?lat=1e999&lng=26.1")]
    [InlineData("/api/places/suggest?q=resita&lat=44.4")]
    [InlineData("/api/places/suggest?q=resita&lat=NaN&lng=NaN")]
    [InlineData("/api/places/suggest?q=resita&lat=444&lng=26.1")]
    public async Task Should_Refuse_Impossible_Positions(string url)
    {
        await using Host host = await Host.StartAsync();

        var (status, body) = await host.GetAsync(url);

        status.Should().Be(HttpStatusCode.BadRequest);
        body.Should().StartWith("""{"error":"lat and lng must be given together""");
    }

    [Theory]
    [InlineData("/api/places/reverse?lat=abc&lng=26.1")]
    [InlineData("/api/places/suggest?q=resita&limit=many")]
    public async Task Should_Refuse_Text_Where_A_Number_Belongs(string url)
    {
        await using Host host = await Host.StartAsync();

        (await host.GetAsync(url)).Status.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Suggest_Should_Refuse_Text_That_Is_Too_Long()
    {
        await using Host host = await Host.StartAsync();

        (await host.GetAsync($"/api/places/suggest?q={new string('a', 120)}")).Status.Should().Be(HttpStatusCode.OK);
        var (status, body) = await host.GetAsync($"/api/places/suggest?q={new string('a', 121)}");

        status.Should().Be(HttpStatusCode.BadRequest);
        body.Should().Be("""{"error":"q must be at most 120 characters"}""");
    }

    [Theory]
    [InlineData("/api/places/suggest?q=resita")]
    [InlineData("/api/places/reverse?lat=44.4&lng=26.1")]
    public async Task Should_Need_A_Signed_In_User(string url)
    {
        await using Host host = await Host.StartAsync();

        (await host.GetAsync(url, signedIn: false)).Status.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("/api/places/suggest?q=resita")]
    [InlineData("/api/places/reverse?lat=44.4&lng=26.1")]
    public async Task Should_Say_When_The_Data_Is_Unavailable(string url)
    {
        await using Host host = await Host.StartAsync(new Broken());

        var (status, body) = await host.GetAsync(url);

        status.Should().Be(HttpStatusCode.ServiceUnavailable);
        body.Should().Be("""{"error":"Address search is temporarily unavailable"}""");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Should_Keep_The_Query_Out_Of_The_Log(bool filtered)
    {
        Recorder recorder = new();
        LoggerConfiguration configuration = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(recorder);
        if (filtered)
        {
            configuration.Filter.ByExcluding(PlacesLogFilter.HasPrivateQuery);
        }

        await using (Host host = await Host.StartAsync(logger: configuration.CreateLogger()))
        {
            await host.GetAsync("/api/places/suggest?q=resita&lat=44.38429&lng=26.10154");
            await host.GetAsync("/API/places/reverse?lat=44.38429&lng=26.10154");
            await host.GetAsync("/api/places/reverse?lat=44.38429&lng=999");
            await host.GetAsync("/api/places/reverse?lat=44.38429&lng=26.10154", signedIn: false);
        }

        recorder.Lines.Should().NotBeEmpty();
        // The unfiltered run shows that the test would notice.
        recorder.Lines.Any(line => line.Contains("resita") || line.Contains("44.38429")).Should().Be(!filtered);
    }

    private sealed class Recorder : ILogEventSink
    {
        public ConcurrentQueue<string> Lines { get; } = [];

        public void Emit(LogEvent logEvent) => Lines.Enqueue(
            $"{logEvent.RenderMessage()} {string.Join(' ', logEvent.Properties.Values)} {logEvent.Exception}");
    }

    private sealed class Broken : IPlaceSearch
    {
        public Task<PlaceSuggestionsResponse> SuggestAsync(
            string? query, double? latitude, double? longitude, int limit, CancellationToken cancellationToken) =>
            throw new PlaceSearchUnavailableException(new InvalidDataException("damaged"));

        public Task<PlaceReverseResponse> ReverseAsync(double latitude, double longitude, CancellationToken cancellationToken) =>
            throw new PlaceSearchUnavailableException(new InvalidDataException("damaged"));
    }

    private sealed class Host : IAsyncDisposable
    {
        private static readonly OsmPlaceSearch Shipped = new(NullLogger<OsmPlaceSearch>.Instance);

        private readonly WebApplication _app;
        private readonly HttpClient _client;

        private Host(WebApplication app)
        {
            _app = app;
            _client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        }

        public static async Task<Host> StartAsync(IPlaceSearch? places = null, Serilog.ILogger? logger = null)
        {
            WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
            builder.WebHost.UseKestrelCore().UseUrls("http://127.0.0.1:0");
            builder.Services.AddRoutingCore();
            if (logger is not null)
            {
                builder.Host.UseSerilog(logger, dispose: true);
            }
            builder.Services.AddSingleton(places ?? Shipped);
            builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, HeaderAuthentication>("Test", null);
            builder.Services.AddAuthorization();
            // As in Program.cs.
            builder.Services.ConfigureHttpJsonOptions(options =>
            {
                options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: true));
                options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                options.SerializerOptions.NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals;
            });

            WebApplication app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapPlacesEndpoints();
            await app.StartAsync();
            return new Host(app);
        }

        public async Task<(HttpStatusCode Status, string Body)> GetAsync(string url, bool signedIn = true)
        {
            using HttpRequestMessage request = new(HttpMethod.Get, url);
            if (signedIn)
            {
                request.Headers.Add("X-Test-User", "somebody");
            }
            using HttpResponseMessage response = await _client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            // Letters such as "ș" are sent as \u0219; written out here to keep the tests readable.
            return (response.StatusCode, body.Length == 0 ? body : JsonNode.Parse(body)!.ToJsonString(Readable));
        }

        private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.DisposeAsync();
        }
    }

    private sealed class HeaderAuthentication(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-User", out var user))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }
            ClaimsPrincipal principal = new(new ClaimsIdentity([new Claim("sub", user.ToString())], Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}
