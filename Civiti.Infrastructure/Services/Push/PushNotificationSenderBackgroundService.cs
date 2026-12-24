using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Civiti.Infrastructure.Data;
using Civiti.Infrastructure.Configuration;
using Civiti.Application.Push.Models;
using Microsoft.EntityFrameworkCore;

namespace Civiti.Infrastructure.Services.Push;

/// <summary>
/// Background service that drains the push notification channel, resolves user tokens,
/// batches them, and sends via the Expo Push API. Mirrors EmailSenderBackgroundService.
/// </summary>
public class PushNotificationSenderBackgroundService(
    ChannelReader<PushNotificationMessage> channelReader,
    IServiceScopeFactory scopeFactory,
    IHttpClientFactory httpClientFactory,
    ExpoPushConfiguration config,
    ILogger<PushNotificationSenderBackgroundService> logger) : BackgroundService
{
    private const string ExpoPushUrl = "https://exp.host/--/api/v2/push/send";
    private const int MaxErrorBodyLength = 500;
    private const int MaxSendAttempts = 2;

    // Expo names the tokens of a refused request in its answer; they must not reach the logs.
    private static readonly Regex PushTokenPattern = new(@"(Expo(?:nent)?PushToken)\[[^\]]*\]?", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Push notification sender background service starting");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await foreach (PushNotificationMessage message in channelReader.ReadAllAsync(stoppingToken))
                {
                    try
                    {
                        await ProcessMessageAsync(message, stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException oce || oce.CancellationToken != stoppingToken)
                    {
                        logger.LogError(ex, "Failed to process push notification for user {UserId}", message.UserId);
                    }
                }

                // ReadAllAsync returned normally — channel is complete, all messages processed.
                break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogCritical(ex, "Push notification sender crashed — restarting in 5 seconds");
                try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
        }

        logger.LogInformation("Push notification sender background service stopping");
    }

    private async Task ProcessMessageAsync(PushNotificationMessage message, CancellationToken ct)
    {
        using IServiceScope scope = scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CivitiDbContext>();

        // Re-check preference at delivery time (user may have toggled since enqueue)
        if (!message.ForceSend)
        {
            bool enabled = await context.UserProfiles
                .Where(up => up.Id == message.UserId)
                .Select(up => up.PushNotificationsEnabled)
                .FirstOrDefaultAsync(ct);

            if (!enabled) return;
        }

        // Resolve user's push tokens
        List<string> tokens = await context.PushTokens
            .Where(pt => pt.UserId == message.UserId)
            .Select(pt => pt.Token)
            .ToListAsync(ct);

        if (tokens.Count == 0) return;

        // Build Expo payloads
        var payloads = tokens.Select(token => BuildPayload(token, message)).ToList();

        // Send in batches — each batch is independently error-handled
        using var client = httpClientFactory.CreateClient("ExpoPush");
        if (!string.IsNullOrWhiteSpace(config.AccessToken))
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", config.AccessToken);
        }

        var staleTokens = new List<string>();
        for (int i = 0; i < payloads.Count; i += config.BatchSize)
        {
            var batch = payloads.Skip(i).Take(config.BatchSize).ToList();
            staleTokens.AddRange(await DeliverBatchAsync(client, batch, i / config.BatchSize, message.UserId, ct));
        }

        // Remove stale tokens using the already-open context
        if (staleTokens.Count > 0)
        {
            try
            {
                await context.PushTokens
                    .Where(pt => staleTokens.Contains(pt.Token))
                    .ExecuteDeleteAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException oce || oce.CancellationToken != ct)
            {
                logger.LogWarning(ex, "Failed to remove {Count} stale push token(s) for user {UserId}; will retry on next delivery.",
                    staleTokens.Count, message.UserId);
            }
        }
    }

    /// <summary>
    /// Sends a batch, retrying once when the failure may be temporary, and returns its stale tokens.
    /// Expo refuses a whole request over a single token, for instance when the user's phones run app
    /// builds from different Expo projects. A refused request delivers nothing, so its tokens are then
    /// sent one by one and only the ones Expo refuses miss the notification.
    /// </summary>
    private async Task<List<string>> DeliverBatchAsync(
        HttpClient client, List<ExpoPushPayload> batch, int batchIndex, Guid userId, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await SendBatchAsync(client, batch, ct);
            }
            catch (HttpRequestException ex) when (batch.Count > 1 && IsRefusedForContent(ex.StatusCode))
            {
                logger.LogWarning(ex, "Expo refused push batch {BatchIndex} (HTTP {StatusCode}), sending its {TokenCount} tokens one by one",
                    batchIndex, ex.StatusCode, batch.Count);
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException oce || oce.CancellationToken != ct)
            {
                HttpStatusCode? statusCode = (ex as HttpRequestException)?.StatusCode;
                if (attempt < MaxSendAttempts && !IsRefusedForContent(statusCode))
                {
                    logger.LogWarning(ex, "First attempt failed for push batch {BatchIndex} (HTTP {StatusCode}), retrying once...",
                        batchIndex, statusCode);
                    continue;
                }

                logger.LogError(ex, "Failed to send push batch {BatchIndex} for user {UserId} ({TokenCount} tokens, HTTP {StatusCode})",
                    batchIndex, userId, batch.Count, statusCode);
                return [];
            }
        }

        var staleTokens = new List<string>();
        foreach (ExpoPushPayload payload in batch)
            staleTokens.AddRange(await DeliverBatchAsync(client, [payload], batchIndex, userId, ct));

        return staleTokens;
    }

    /// <summary>
    /// True when Expo refused what the request contains, so sending the same request again cannot help.
    /// Credential problems, timeouts and rate limits say nothing about the content.
    /// </summary>
    private static bool IsRefusedForContent(HttpStatusCode? statusCode) =>
        (int?)statusCode is >= 400 and < 500
        && statusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests);

    private static ExpoPushPayload BuildPayload(string token, PushNotificationMessage message)
    {
        Dictionary<string, object>? data = null;
        if (message.Route != null)
        {
            var routeData = new Dictionary<string, string> { ["screen"] = message.Route.Screen };
            if (message.Route.IssueId != null)
                routeData["issueId"] = message.Route.IssueId;

            data = new Dictionary<string, object> { ["route"] = routeData };
        }

        return new ExpoPushPayload
        {
            To = token,
            Title = message.Title,
            Body = message.Body,
            Sound = "default",
            Data = data
        };
    }

    /// <summary>
    /// Sends a batch to Expo and returns any stale tokens (DeviceNotRegistered) for removal.
    /// </summary>
    private async Task<List<string>> SendBatchAsync(HttpClient client, List<ExpoPushPayload> batch, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(batch, JsonOptions);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");

        HttpResponseMessage response = await client.PostAsync(ExpoPushUrl, content, ct);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException(
                $"Expo push API returned {response.StatusCode}: {ForLog(body)}",
                inner: null,
                response.StatusCode);
        }

        // Parse response to collect stale tokens
        var responseBody = await response.Content.ReadAsStringAsync(ct);
        return CollectStaleTokens(responseBody, batch);
    }

    private List<string> CollectStaleTokens(string responseBody, List<ExpoPushPayload> batch)
    {
        var staleTokens = new List<string>();
        try
        {
            var result = JsonSerializer.Deserialize<ExpoPushResponse>(responseBody, JsonOptions);
            if (result?.Data == null) return staleTokens;

            for (int i = 0; i < result.Data.Count && i < batch.Count; i++)
            {
                var ticket = result.Data[i];
                if (ticket.Status == "ok") continue;

                if (ticket.Details?.Error == "DeviceNotRegistered")
                {
                    staleTokens.Add(batch[i].To);
                    logger.LogInformation("Push token no longer registered, removing (token ending ...{Suffix})",
                        batch[i].To.Length > 8 ? batch[i].To[^8..] : batch[i].To);
                }
                else
                {
                    logger.LogError("Expo push ticket error for token ending ...{Suffix}: {Error} (status: {Status})",
                        batch[i].To.Length > 8 ? batch[i].To[^8..] : batch[i].To,
                        ticket.Details?.Error ?? "unknown", ticket.Status);
                }
            }
        }
        catch (JsonException ex)
        {
            logger.LogError(ex, "Failed to parse Expo push response. Raw body: {ResponseBody}", ForLog(responseBody));
        }
        return staleTokens;
    }

    private static string ForLog(string responseBody)
    {
        var withoutTokens = PushTokenPattern.Replace(responseBody, "$1[…]");
        return withoutTokens.Length > MaxErrorBodyLength ? withoutTokens[..MaxErrorBodyLength] + "…" : withoutTokens;
    }

    // DTOs for Expo Push API
    private sealed class ExpoPushPayload
    {
        public string To { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
        public string? Sound { get; set; }
        public Dictionary<string, object>? Data { get; set; }
    }

    private sealed class ExpoPushResponse
    {
        public List<ExpoPushTicket>? Data { get; set; }
    }

    private sealed class ExpoPushTicket
    {
        public string Status { get; set; } = string.Empty;
        public ExpoPushTicketDetails? Details { get; set; }
    }

    private sealed class ExpoPushTicketDetails
    {
        public string? Error { get; set; }
    }
}
