using System.Threading.Channels;
using Civiti.Application.Email.Models;
using Civiti.Application.Notifications;
using Civiti.Application.Push.Models;
using Civiti.Domain.Entities;
using Civiti.Domain.Time;
using Civiti.Infrastructure.Configuration;
using Civiti.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Civiti.Infrastructure.Services.NotificationOutbox;

/// <summary>
/// One pass over the outbox: claim each eligible row, write its message into this host's own
/// channel, and delete the row once the channel has accepted it.
/// <para>
/// The claim is a conditional update, so two dispatchers (two Civiti.Api replicas, or a pass that
/// overlaps a slow previous one) never hand the same row over twice. A row whose channel write
/// fails is released with a back-off and retried; after <see cref="MaxAttempts"/> it is left in
/// place with its error, and deleted once it is older than <see cref="DeadRowRetention"/>.
/// </para>
/// <para>
/// Admin announcements follow this host's own switch: when <see cref="AdminNotifyConfiguration.Enabled"/>
/// is off, no consumer reads the admin-notify channel, so such rows are deleted unsent, the same
/// outcome as an announcement this host raises itself while the switch is off.
/// </para>
/// <para>
/// Once a channel has accepted a message, the row's bookkeeping runs to completion even if the
/// host is shutting down: a delete cut short would leave the row to be sent a second time after
/// its claim expires.
/// </para>
/// </summary>
public sealed class NotificationOutboxDispatcher(
    CivitiDbContext context,
    ChannelWriter<EmailNotification> emailWriter,
    ChannelWriter<PushNotificationMessage> pushWriter,
    ChannelWriter<AdminNotifyRequest> adminNotifyWriter,
    AdminNotifyConfiguration adminNotifyConfiguration,
    ILogger<NotificationOutboxDispatcher> logger)
{
    public const int MaxAttempts = 5;
    public const int BatchSize = 100;
    public static readonly TimeSpan ClaimDuration = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan RetryBackoff = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DeadRowRetention = TimeSpan.FromDays(7);

    /// <summary>Returns how many rows were handed over.</summary>
    public async Task<int> DispatchPendingAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        List<Guid> candidates = await context.NotificationOutboxMessages
            .AsNoTracking()
            .Where(m => m.Attempts < MaxAttempts && (m.LockedUntil == null || m.LockedUntil < nowUtc))
            .OrderBy(m => m.CreatedAt)
            .Select(m => m.Id)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);

        var delivered = 0;
        foreach (Guid id in candidates)
        {
            if (await TryDispatchAsync(id, nowUtc, cancellationToken))
            {
                delivered++;
            }
        }

        await context.NotificationOutboxMessages
            .Where(m => m.Attempts >= MaxAttempts && m.CreatedAt < nowUtc - DeadRowRetention)
            .ExecuteDeleteAsync(cancellationToken);

        return delivered;
    }

    private async Task<bool> TryDispatchAsync(Guid id, DateTime nowUtc, CancellationToken cancellationToken)
    {
        DateTime claimedUntil = nowUtc + ClaimDuration;
        var claimed = await context.NotificationOutboxMessages
            .Where(m => m.Id == id
                && m.Attempts < MaxAttempts
                && (m.LockedUntil == null || m.LockedUntil < nowUtc))
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.LockedUntil, claimedUntil), cancellationToken);

        if (claimed == 0)
        {
            return false;
        }

        NotificationOutboxMessage? row = await context.NotificationOutboxMessages
            .AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == id, cancellationToken);

        if (row is null)
        {
            return false;
        }

        if (row.Kind == NotificationOutboxKind.AdminNotify && !adminNotifyConfiguration.Enabled)
        {
            logger.LogDebug("Admin notifications are disabled here; dropping outbox row {Id} unsent", row.Id);
            await DeleteAsync(id);
            return false;
        }

        string? error;
        try
        {
            error = WriteToChannel(row) ? null : "The channel did not accept the message (full or closed).";
        }
        catch (Exception ex)
        {
            // A payload this host cannot read will never become readable: stop retrying it.
            logger.LogError(ex, "Outbox row {Id} ({Kind}) has an unreadable payload; giving up on it", row.Id, row.Kind);
            await MarkFailedAsync(id, MaxAttempts, ex.Message, nowUtc);
            return false;
        }

        if (error is null)
        {
            await DeleteAsync(id);
            return true;
        }

        var attempts = row.Attempts + 1;
        if (attempts >= MaxAttempts)
        {
            logger.LogError("Outbox row {Id} ({Kind}) failed {Attempts} times and will not be retried: {Error}",
                row.Id, row.Kind, attempts, error);
        }

        await MarkFailedAsync(id, attempts, error, nowUtc + RetryBackoff);
        return false;
    }

    // From here on the outcome is decided, so the writes that record it are not cancellable.
    private Task<int> DeleteAsync(Guid id) =>
        context.NotificationOutboxMessages
            .Where(m => m.Id == id)
            .ExecuteDeleteAsync(CancellationToken.None);

    private bool WriteToChannel(NotificationOutboxMessage row) => row.Kind switch
    {
        NotificationOutboxKind.Email => emailWriter.TryWrite(NotificationOutboxPayload.DeserializeEmail(row.Payload)),
        NotificationOutboxKind.Push => pushWriter.TryWrite(NotificationOutboxPayload.DeserializePush(row.Payload)),
        NotificationOutboxKind.AdminNotify => adminNotifyWriter.TryWrite(NotificationOutboxPayload.DeserializeAdminNotify(row.Payload)),
        _ => throw new InvalidOperationException($"Unknown outbox kind {row.Kind}.")
    };

    private Task<int> MarkFailedAsync(Guid id, int attempts, string error, DateTime lockedUntil)
    {
        var truncated = error.Length > 1000 ? error[..1000] : error;
        return context.NotificationOutboxMessages
            .Where(m => m.Id == id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Attempts, attempts)
                .SetProperty(m => m.LastError, truncated)
                .SetProperty(m => m.LockedUntil, lockedUntil), CancellationToken.None);
    }
}

/// <summary>
/// Runs <see cref="NotificationOutboxDispatcher"/> every few seconds in the host that delivers
/// notifications (Civiti.Api).
/// </summary>
public sealed class NotificationOutboxDispatcherService(
    IServiceScopeFactory scopeFactory,
    ILogger<NotificationOutboxDispatcherService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
                var dispatcher = scope.ServiceProvider.GetRequiredService<NotificationOutboxDispatcher>();
                await dispatcher.DispatchPendingAsync(UtcTimestamp.Now(), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // One failed pass (database blip) must not stop the loop.
                logger.LogError(ex, "Notification outbox pass failed; retrying on the next tick");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
