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
/// channel, and mark the row delivered once the channel has accepted it.
/// <para>
/// A claim is a conditional update that sets a lease (<see cref="ClaimDuration"/> from the moment
/// of that claim, not from the start of the pass) and a fresh claim token. Every later read and
/// write of the row requires that token, so a dispatcher whose lease ran out and was taken over
/// can neither send the message nor overwrite the new owner's state. Two dispatchers (two
/// Civiti.Api replicas, or a pass overlapping a slow previous one) therefore never hand the same
/// row over twice.
/// </para>
/// <para>
/// A delivered row is kept for <see cref="DeliveredRowRetention"/> rather than deleted at once:
/// the relay checks for its own row before retrying an insert whose acknowledgement it lost, and
/// that check only works while the row still exists. A row whose channel write fails is released
/// with a back-off and retried; after <see cref="MaxAttempts"/> it is left with its error and
/// deleted once older than <see cref="DeadRowRetention"/>.
/// </para>
/// <para>
/// Admin announcements follow this host's own switch: when <see cref="AdminNotifyConfiguration.Enabled"/>
/// is off, no consumer reads the admin-notify channel, so such rows are marked delivered unsent, the
/// same outcome as an announcement this host raises itself while the switch is off.
/// </para>
/// <para>
/// Once a channel has accepted a message, the row's bookkeeping runs to completion even if the
/// host is shutting down: a write cut short would leave the row to be sent again after its lease.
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
    public static readonly TimeSpan DeliveredRowRetention = TimeSpan.FromDays(1);
    public static readonly TimeSpan DeadRowRetention = TimeSpan.FromDays(7);

    /// <summary>
    /// Returns how many rows were handed over. <paramref name="nowUtc"/> is the start of the pass;
    /// each claim adds the time the pass has taken so far.
    /// </summary>
    public async Task<int> DispatchPendingAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();

        List<Guid> candidates = await context.NotificationOutboxMessages
            .AsNoTracking()
            .Where(m => m.DeliveredAt == null
                && m.Attempts < MaxAttempts
                && (m.LockedUntil == null || m.LockedUntil < nowUtc))
            .OrderBy(m => m.CreatedAt)
            .Select(m => m.Id)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);

        var delivered = 0;
        foreach (Guid id in candidates)
        {
            if (await TryDispatchAsync(id, nowUtc + clock.Elapsed, cancellationToken))
            {
                delivered++;
            }
        }

        DateTime end = nowUtc + clock.Elapsed;
        await context.NotificationOutboxMessages
            .Where(m => (m.DeliveredAt != null && m.DeliveredAt < end - DeliveredRowRetention)
                || (m.Attempts >= MaxAttempts && m.CreatedAt < end - DeadRowRetention))
            .ExecuteDeleteAsync(cancellationToken);

        return delivered;
    }

    private async Task<bool> TryDispatchAsync(Guid id, DateTime claimTime, CancellationToken cancellationToken)
    {
        Guid token = Guid.NewGuid();
        DateTime claimedUntil = claimTime + ClaimDuration;
        var claimed = await context.NotificationOutboxMessages
            .Where(m => m.Id == id
                && m.DeliveredAt == null
                && m.Attempts < MaxAttempts
                && (m.LockedUntil == null || m.LockedUntil < claimTime))
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.LockedUntil, claimedUntil)
                .SetProperty(m => m.ClaimToken, token), cancellationToken);

        if (claimed == 0)
        {
            return false;
        }

        // Read under the token: if another dispatcher has since taken the row over, this finds
        // nothing and the message is left to it.
        NotificationOutboxMessage? row = await context.NotificationOutboxMessages
            .AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == id && m.ClaimToken == token, cancellationToken);

        if (row is null)
        {
            return false;
        }

        if (row.Kind == NotificationOutboxKind.AdminNotify && !adminNotifyConfiguration.Enabled)
        {
            logger.LogDebug("Admin notifications are disabled here; dropping outbox row {Id} unsent", row.Id);
            await MarkDeliveredAsync(id, token, claimTime);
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
            await MarkFailedAsync(id, token, MaxAttempts, ex.Message, claimTime);
            return false;
        }

        if (error is null)
        {
            await MarkDeliveredAsync(id, token, claimTime);
            return true;
        }

        var attempts = row.Attempts + 1;
        if (attempts >= MaxAttempts)
        {
            logger.LogError("Outbox row {Id} ({Kind}) failed {Attempts} times and will not be retried: {Error}",
                row.Id, row.Kind, attempts, error);
        }

        await MarkFailedAsync(id, token, attempts, error, claimTime + RetryBackoff);
        return false;
    }

    // From here on the outcome is decided, so the writes that record it are not cancellable.
    private Task<int> MarkDeliveredAsync(Guid id, Guid token, DateTime deliveredAt) =>
        context.NotificationOutboxMessages
            .Where(m => m.Id == id && m.ClaimToken == token)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.DeliveredAt, deliveredAt)
                .SetProperty(m => m.ClaimToken, (Guid?)null), CancellationToken.None);

    private bool WriteToChannel(NotificationOutboxMessage row) => row.Kind switch
    {
        NotificationOutboxKind.Email => emailWriter.TryWrite(NotificationOutboxPayload.DeserializeEmail(row.Payload)),
        NotificationOutboxKind.Push => pushWriter.TryWrite(NotificationOutboxPayload.DeserializePush(row.Payload)),
        NotificationOutboxKind.AdminNotify => adminNotifyWriter.TryWrite(NotificationOutboxPayload.DeserializeAdminNotify(row.Payload)),
        _ => throw new InvalidOperationException($"Unknown outbox kind {row.Kind}.")
    };

    private Task<int> MarkFailedAsync(Guid id, Guid token, int attempts, string error, DateTime lockedUntil)
    {
        var truncated = error.Length > 1000 ? error[..1000] : error;
        return context.NotificationOutboxMessages
            .Where(m => m.Id == id && m.ClaimToken == token)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Attempts, attempts)
                .SetProperty(m => m.LastError, truncated)
                .SetProperty(m => m.LockedUntil, lockedUntil)
                .SetProperty(m => m.ClaimToken, (Guid?)null), CancellationToken.None);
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
