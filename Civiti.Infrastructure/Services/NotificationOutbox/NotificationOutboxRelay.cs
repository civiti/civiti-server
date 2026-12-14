using System.Threading.Channels;
using Civiti.Application.Email.Models;
using Civiti.Application.Notifications;
using Civiti.Application.Push.Models;
using Civiti.Domain.Entities;
using Civiti.Domain.Time;
using Civiti.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Civiti.Infrastructure.Services.NotificationOutbox;

/// <summary>
/// Runs in a host that produces notifications but does not deliver them (Civiti.Mcp). Drains the
/// email, push and admin-notify channels into <see cref="NotificationOutboxMessage"/> rows, which
/// <see cref="NotificationOutboxDispatcherService"/> in Civiti.Api hands to its own senders.
/// <para>
/// Without this the producers' writes went into channels with no reader, so every notification
/// raised through Civiti.Mcp was dropped silently. What is left: a message is lost if the process
/// stops between the channel write and the insert, and one whose insert keeps failing for the
/// whole retry schedule (about five minutes) is dropped with an error log. The schedule outlasts
/// the window in which this host can run before Civiti.Api has created the table on a deploy.
/// While a message is being retried, later ones wait in the channel.
/// </para>
/// </summary>
public sealed class NotificationOutboxRelay(
    ChannelReader<EmailNotification> emailReader,
    ChannelReader<PushNotificationMessage> pushReader,
    ChannelReader<AdminNotifyRequest> adminNotifyReader,
    IServiceScopeFactory scopeFactory,
    ILogger<NotificationOutboxRelay> logger) : BackgroundService
{
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60)
    ];

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(
            DrainAsync(emailReader, NotificationOutboxKind.Email, NotificationOutboxPayload.Serialize, stoppingToken),
            DrainAsync(pushReader, NotificationOutboxKind.Push, NotificationOutboxPayload.Serialize, stoppingToken),
            DrainAsync(adminNotifyReader, NotificationOutboxKind.AdminNotify, NotificationOutboxPayload.Serialize, stoppingToken));

    private async Task DrainAsync<T>(
        ChannelReader<T> reader,
        NotificationOutboxKind kind,
        Func<T, string> serialize,
        CancellationToken stoppingToken)
    {
        try
        {
            await foreach (T message in reader.ReadAllAsync(stoppingToken))
            {
                await PersistWithRetryAsync(kind, serialize(message), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown.
        }
    }

    private async Task PersistWithRetryAsync(NotificationOutboxKind kind, string payload, CancellationToken stoppingToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await AppendAsync(kind, payload, stoppingToken);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < RetryDelays.Length)
            {
                logger.LogWarning(ex, "Could not store a {Kind} notification in the outbox; retrying", kind);
                await Task.Delay(RetryDelays[attempt], stoppingToken);
            }
            catch (Exception ex)
            {
                // The payload is not logged: an email payload holds the recipient's address and
                // the rendered body.
                logger.LogError(ex, "Dropped a {Kind} notification: the outbox insert kept failing", kind);
                return;
            }
        }
    }

    /// <summary>Inserts one row in its own scope. Public for tests.</summary>
    public async Task AppendAsync(NotificationOutboxKind kind, string payload, CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CivitiDbContext>();
        context.NotificationOutboxMessages.Add(
            NotificationOutboxPayload.CreateRow(kind, payload, UtcTimestamp.Now()));
        await context.SaveChangesAsync(cancellationToken);
    }
}
