using System.Net;
using System.Text;
using System.Text.Json;
using Anthropic.SDK;
using Civiti.Infrastructure.Configuration;

namespace Civiti.Tests.Helpers;

/// <summary>
/// Stands in for the Claude API under the real <see cref="AnthropicClient"/>, so tests see what goes
/// over the wire without a live call. Answers with an empty thinking block followed by
/// <paramref name="text"/>, as current models do.
/// </summary>
public sealed class FakeAnthropicHandler(string stopReason, string text) : HttpMessageHandler
{
    private const string ThinkingThenText = """[{"type":"thinking","thinking":"","signature":"sig"},{"type":"text","text":"__TEXT__"}]""";

    public List<string> RequestBodies { get; } = [];

    /// <summary>Anything but 200 answers with <see cref="ErrorBody"/> instead of a message.</summary>
    public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;

    public string ErrorBody { get; init; } = """{"type":"error","error":{"type":"api_error","message":"boom"}}""";

    /// <summary>Never answers, so the caller's own timeout has to end the call.</summary>
    public bool Hangs { get; init; }

    public AnthropicClient CreateClient() => new(new APIAuthentication("sk-test"), new HttpClient(this));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        RequestBodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));

        if (Hangs)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        if (Status != HttpStatusCode.OK)
        {
            return Respond(Status, ErrorBody);
        }

        var content = ThinkingThenText.Replace("__TEXT__", JsonEncodedText.Encode(text).ToString());
        return Respond(HttpStatusCode.OK,
            $$$"""{"id":"msg_test","type":"message","role":"assistant","model":"{{{ClaudeConfiguration.Model}}}","content":{{{content}}},"stop_reason":"{{{stopReason}}}","usage":{"input_tokens":10,"output_tokens":10}}""");
    }

    private static HttpResponseMessage Respond(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };
}
