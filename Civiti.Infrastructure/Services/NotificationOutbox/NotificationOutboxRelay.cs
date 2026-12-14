using System.Threading.Channels;
using Civiti.Application.Email.Models;
using Civiti.Application.Notifications;
using Civiti.Application.Push.Models;
using Civiti.Domain.Entities;
using Civiti.Domain.Time;
using Civiti.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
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
                await PersistWithRetryAsync(NotificationOutboxPayload.CreateRow(kind, serialize(message), UtcTimestamp.Now()), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown.
        }
    }

    /// <summary>
    /// The row, and so its id, is built once per message. A retry after a failed attempt first
    /// checks whether that id is already stored: an insert can succeed and still report failure
    /// when the connection drops before the acknowledgement, and inserting again would send the
    /// notification twice. (The dispatcher keeps delivered rows for a day, so the check still
    /// finds a row that was delivered in the meantime.)
    /// </summary>
    private async Task PersistWithRetryAsync(NotificationOutboxMessage row, CancellationToken stoppingToken)
    {
        NotificationOutboxKind kind = row.Kind;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await AppendOnceAsync(row, stoppingToken);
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

    /// <summary>
    /// Inserts the row in its own scope unless a row with its id is already stored. Returns
    /// whether it inserted. Public for tests.
    /// </summary>
    public async Task<bool> AppendOnceAsync(NotificationOutboxMessage row, CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CivitiDbContext>();
        if (await context.NotificationOutboxMessages.AnyAsync(m => m.Id == row.Id, cancellationToken))
        {
            return false;
        }

        context.NotificationOutboxMessages.Add(new NotificationOutboxMessage
        {
            Id = row.Id,
            Kind = row.Kind,
            Payload = row.Payload,
            CreatedAt = row.CreatedAt
        });
        await context.SaveChangesAsync(cancellationToken);
        return true;
    }
}
