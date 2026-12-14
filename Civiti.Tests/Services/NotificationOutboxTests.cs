using System.Data.Common;
using System.Threading.Channels;
using Civiti.Application.Email.Models;
using Civiti.Application.Notifications;
using Civiti.Application.Push.Models;
using Civiti.Domain.Entities;
using Civiti.Infrastructure.Configuration;
using Civiti.Infrastructure.Data;
using Civiti.Infrastructure.Services.NotificationOutbox;
using Civiti.Tests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Civiti.Tests.Services;

/// <summary>
/// The hand-off that lets Civiti.Mcp's notifications reach Civiti.Api's senders: the relay
/// persists channel messages, the dispatcher replays them into the delivering host's channels.
/// </summary>
public class NotificationOutboxTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);

    private readonly TestDbContextFactory _dbFactory = new();

    public void Dispose() => _dbFactory.Dispose();

    private static EmailNotification Email() =>
        new("ana@test.ro", "Problemă aprobată", "<p>Aprobată</p>", EmailNotificationType.IssueApproved);

    private static PushNotificationMessage Push() =>
        new(Guid.NewGuid(), "Problemă aprobată", "Este publică", new PushRoute("issue", Guid.NewGuid().ToString()), ForceSend: true);

    private static AdminNotifyRequest AdminNotify() => new(Guid.NewGuid(), AdminNotifyEventType.NewIssueSubmitted);

    private async Task<Guid> SeedRowAsync(NotificationOutboxKind kind, string payload, Action<NotificationOutboxMessage>? customize = null)
    {
        var row = NotificationOutboxPayload.CreateRow(kind, payload, Now.AddMinutes(-1));
        customize?.Invoke(row);
        using var ctx = _dbFactory.CreateContext();
        ctx.NotificationOutboxMessages.Add(row);
        await ctx.SaveChangesAsync();
        return row.Id;
    }

    private async Task<NotificationOutboxMessage?> FindAsync(Guid id)
    {
        using var ctx = _dbFactory.CreateContext();
        return await ctx.NotificationOutboxMessages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id);
    }

    /// <summary>Bounded in Wait mode, as Civiti.Api creates all three, so TryWrite reports a full channel.</summary>
    private sealed class Channels(int capacity = 10)
    {
        public Channel<EmailNotification> Email { get; } = Channel.CreateBounded<EmailNotification>(
            new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.Wait });
        public Channel<PushNotificationMessage> Push { get; } = Channel.CreateBounded<PushNotificationMessage>(
            new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.Wait });
        public Channel<AdminNotifyRequest> AdminNotify { get; } = Channel.CreateBounded<AdminNotifyRequest>(
            new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.Wait });
    }

    private NotificationOutboxDispatcher Dispatcher(Channels channels, CivitiDbContext? context = null, bool adminNotifyEnabled = true) => new(
        context ?? _dbFactory.CreateContext(),
        channels.Email.Writer, channels.Push.Writer, channels.AdminNotify.Writer,
        new AdminNotifyConfiguration { Enabled = adminNotifyEnabled },
        NullLogger<NotificationOutboxDispatcher>.Instance);

    // ── Payload ──

    [Fact]
    public void Payload_RoundTripsEveryKind()
    {
        var email = Email();
        var push = Push();
        var admin = AdminNotify();

        NotificationOutboxPayload.DeserializeEmail(NotificationOutboxPayload.Serialize(email)).Should().Be(email);
        NotificationOutboxPayload.DeserializePush(NotificationOutboxPayload.Serialize(push)).Should().Be(push);
        NotificationOutboxPayload.DeserializeAdminNotify(NotificationOutboxPayload.Serialize(admin)).Should().Be(admin);
    }

    // ── Relay (Civiti.Mcp side) ──

    [Fact]
    public async Task Relay_PersistsEveryMessageFromAllThreeChannels()
    {
        var channels = new Channels();
        var services = new ServiceCollection();
        services.AddScoped(_ => _dbFactory.CreateContext());
        await using ServiceProvider provider = services.BuildServiceProvider();
        var relay = new NotificationOutboxRelay(
            channels.Email.Reader, channels.Push.Reader, channels.AdminNotify.Reader,
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<NotificationOutboxRelay>.Instance);

        var email = Email();
        var push = Push();
        var admin = AdminNotify();
        channels.Email.Writer.TryWrite(email);
        channels.Push.Writer.TryWrite(push);
        channels.AdminNotify.Writer.TryWrite(admin);
        channels.Email.Writer.Complete();
        channels.Push.Writer.Complete();
        channels.AdminNotify.Writer.Complete();

        await relay.StartAsync(CancellationToken.None);
        await relay.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));

        using var ctx = _dbFactory.CreateContext();
        List<NotificationOutboxMessage> rows = await ctx.NotificationOutboxMessages.AsNoTracking().ToListAsync();
        rows.Should().HaveCount(3);
        NotificationOutboxPayload.DeserializeEmail(rows.Single(r => r.Kind == NotificationOutboxKind.Email).Payload).Should().Be(email);
        NotificationOutboxPayload.DeserializePush(rows.Single(r => r.Kind == NotificationOutboxKind.Push).Payload).Should().Be(push);
        NotificationOutboxPayload.DeserializeAdminNotify(rows.Single(r => r.Kind == NotificationOutboxKind.AdminNotify).Payload).Should().Be(admin);
        rows.Should().OnlyContain(r => r.Attempts == 0 && r.LockedUntil == null);
    }

    // ── Dispatcher (Civiti.Api side) ──

    [Fact]
    public async Task Dispatcher_HandsEachRowToItsChannel_AndMarksItDelivered()
    {
        var email = Email();
        var push = Push();
        var admin = AdminNotify();
        Guid emailRow = await SeedRowAsync(NotificationOutboxKind.Email, NotificationOutboxPayload.Serialize(email));
        Guid pushRow = await SeedRowAsync(NotificationOutboxKind.Push, NotificationOutboxPayload.Serialize(push));
        Guid adminRow = await SeedRowAsync(NotificationOutboxKind.AdminNotify, NotificationOutboxPayload.Serialize(admin));
        var channels = new Channels();

        var delivered = await Dispatcher(channels).DispatchPendingAsync(Now, CancellationToken.None);

        delivered.Should().Be(3);
        channels.Email.Reader.TryRead(out var gotEmail).Should().BeTrue();
        gotEmail.Should().Be(email);
        channels.Push.Reader.TryRead(out var gotPush).Should().BeTrue();
        gotPush.Should().Be(push);
        channels.AdminNotify.Reader.TryRead(out var gotAdmin).Should().BeTrue();
        gotAdmin.Should().Be(admin);
        // Kept, marked, for a day: the relay checks for its own row before retrying an insert.
        foreach (Guid id in new[] { emailRow, pushRow, adminRow })
        {
            NotificationOutboxMessage? row = await FindAsync(id);
            row!.DeliveredAt.Should().NotBeNull();
            row.ClaimToken.Should().BeNull();
        }
    }

    [Fact]
    public async Task Dispatcher_RunTwice_DeliversEachRowOnce()
    {
        await SeedRowAsync(NotificationOutboxKind.Email, NotificationOutboxPayload.Serialize(Email()));
        var channels = new Channels();

        await Dispatcher(channels).DispatchPendingAsync(Now, CancellationToken.None);
        var second = await Dispatcher(channels).DispatchPendingAsync(Now.AddSeconds(5), CancellationToken.None);

        second.Should().Be(0);
        channels.Email.Reader.Count.Should().Be(1);
    }

    [Fact]
    public async Task Dispatcher_AFullChannel_KeepsTheRow_CountsTheAttempt_AndBacksOff()
    {
        Guid id = await SeedRowAsync(NotificationOutboxKind.Email, NotificationOutboxPayload.Serialize(Email()));
        var channels = new Channels(capacity: 1);
        channels.Email.Writer.TryWrite(Email()).Should().BeTrue(); // now full

        var delivered = await Dispatcher(channels).DispatchPendingAsync(Now, CancellationToken.None);

        delivered.Should().Be(0);
        NotificationOutboxMessage? row = await FindAsync(id);
        row.Should().NotBeNull();
        row!.Attempts.Should().Be(1);
        row.LastError.Should().NotBeNullOrEmpty();
        row.LockedUntil.Should().BeCloseTo(Now + NotificationOutboxDispatcher.RetryBackoff, TimeSpan.FromSeconds(5));
        row.ClaimToken.Should().BeNull("a released row carries no claim");

        // Not retried inside the back-off window, retried after it.
        channels.Email.Reader.TryRead(out _);
        (await Dispatcher(channels).DispatchPendingAsync(Now.AddSeconds(1), CancellationToken.None)).Should().Be(0);
        (await Dispatcher(channels).DispatchPendingAsync(Now + NotificationOutboxDispatcher.RetryBackoff + TimeSpan.FromSeconds(10), CancellationToken.None))
            .Should().Be(1);
        (await FindAsync(id))!.DeliveredAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Dispatcher_AFullPushChannel_KeepsTheRow()
    {
        Guid id = await SeedRowAsync(NotificationOutboxKind.Push, NotificationOutboxPayload.Serialize(Push()));
        var channels = new Channels(capacity: 1);
        channels.Push.Writer.TryWrite(Push()).Should().BeTrue(); // now full

        (await Dispatcher(channels).DispatchPendingAsync(Now, CancellationToken.None)).Should().Be(0);

        (await FindAsync(id))!.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task Dispatcher_WithAdminNotificationsOff_DropsThoseRowsUnsent()
    {
        // Civiti.Api registers no admin-notify consumer when the switch is off; handing the row to
        // that channel would fill it. Dropping it matches what Civiti.Api does with its own.
        Guid admin = await SeedRowAsync(NotificationOutboxKind.AdminNotify, NotificationOutboxPayload.Serialize(AdminNotify()));
        Guid email = await SeedRowAsync(NotificationOutboxKind.Email, NotificationOutboxPayload.Serialize(Email()));
        var channels = new Channels();

        var delivered = await Dispatcher(channels, adminNotifyEnabled: false).DispatchPendingAsync(Now, CancellationToken.None);

        delivered.Should().Be(1);
        channels.AdminNotify.Reader.Count.Should().Be(0);
        channels.Email.Reader.Count.Should().Be(1);
        (await FindAsync(admin))!.DeliveredAt.Should().NotBeNull("dropped by design, so never retried");
        (await FindAsync(email))!.DeliveredAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Dispatcher_LosesTheClaimToAnotherDispatcher_BetweenReadingAndClaiming()
    {
        // The other dispatcher claims the row after this one listed it but before its own claim
        // runs: the conditional update must then match nothing, and the message must not be sent.
        Guid id = await SeedRowAsync(NotificationOutboxKind.Email, NotificationOutboxPayload.Serialize(Email()));
        var rival = new RivalClaimInterceptor("UPDATE \"NotificationOutboxMessages\" SET \"LockedUntil\" = \'2099-01-01 00:00:00\'");
        var channels = new Channels();

        var delivered = await Dispatcher(channels, _dbFactory.CreateContext(rival)).DispatchPendingAsync(Now, CancellationToken.None);

        rival.RowsChanged.Should().Be(1, "the test means nothing unless the rival really claimed the row");
        delivered.Should().Be(0);
        channels.Email.Reader.Count.Should().Be(0);
        (await FindAsync(id)).Should().NotBeNull();
    }

    [Fact]
    public async Task Dispatcher_SkipsARowAnotherDispatcherHasClaimed()
    {
        Guid id = await SeedRowAsync(NotificationOutboxKind.Email, NotificationOutboxPayload.Serialize(Email()),
            row => row.LockedUntil = Now.AddMinutes(1));
        var channels = new Channels();

        var delivered = await Dispatcher(channels).DispatchPendingAsync(Now, CancellationToken.None);

        delivered.Should().Be(0);
        channels.Email.Reader.Count.Should().Be(0);
        (await FindAsync(id)).Should().NotBeNull();
    }

    [Fact]
    public async Task Dispatcher_AnUnreadablePayload_IsGivenUpOnAtOnce()
    {
        Guid id = await SeedRowAsync(NotificationOutboxKind.Push, "{ not json");
        var channels = new Channels();

        await Dispatcher(channels).DispatchPendingAsync(Now, CancellationToken.None);

        NotificationOutboxMessage? row = await FindAsync(id);
        row!.Attempts.Should().Be(NotificationOutboxDispatcher.MaxAttempts);
        row.LastError.Should().NotBeNullOrEmpty();
        channels.Push.Reader.Count.Should().Be(0);
    }

    [Fact]
    public async Task Dispatcher_WhoseRowWasTakenOverAfterItsClaim_NeitherSendsNorTouchesIt()
    {
        // This dispatcher's lease ran out and another one claimed the row with its own token.
        // Everything after the claim requires the token, so this one must back off entirely.
        Guid id = await SeedRowAsync(NotificationOutboxKind.Email, NotificationOutboxPayload.Serialize(Email()));
        var takeover = new TakeoverAfterClaimInterceptor(
            "UPDATE \"NotificationOutboxMessages\" SET \"ClaimToken\" = '00000000-0000-0000-0000-0000000000aa'");
        var channels = new Channels();

        var delivered = await Dispatcher(channels, _dbFactory.CreateContext(takeover)).DispatchPendingAsync(Now, CancellationToken.None);

        takeover.RowsChanged.Should().Be(1, "the test means nothing unless the other dispatcher really took the row");
        delivered.Should().Be(0);
        channels.Email.Reader.Count.Should().Be(0);
        NotificationOutboxMessage? row = await FindAsync(id);
        row!.DeliveredAt.Should().BeNull();
        row.Attempts.Should().Be(0, "the new owner's state is not this dispatcher's to change");
    }

    [Fact]
    public async Task Dispatcher_LeasesEachRowFromTheMomentOfItsOwnClaim()
    {
        // A claim's lease starts when that row is claimed, not when the pass started, so a slow
        // pass can't hand out leases that are already over. The pass is slowed down between
        // listing the rows and claiming them; a lease taken from the start of the pass would end
        // that much earlier than one taken at the claim.
        var slowDown = TimeSpan.FromMilliseconds(1500);
        Guid id = await SeedRowAsync(NotificationOutboxKind.Email, NotificationOutboxPayload.Serialize(Email()));
        var channels = new Channels(capacity: 1);
        channels.Email.Writer.TryWrite(Email()); // full, so the row is released with a back-off

        await Dispatcher(channels, _dbFactory.CreateContext(new SlowListingInterceptor(slowDown)))
            .DispatchPendingAsync(Now, CancellationToken.None);

        (await FindAsync(id))!.LockedUntil.Should().BeOnOrAfter(Now + slowDown + NotificationOutboxDispatcher.RetryBackoff);
    }

    [Fact]
    public async Task Dispatcher_DeletesDeliveredRowsAfterADay_AndKeepsRecentOnes()
    {
        Guid recent = await SeedRowAsync(NotificationOutboxKind.Email, NotificationOutboxPayload.Serialize(Email()),
            row => row.DeliveredAt = Now.AddHours(-1));
        Guid old = await SeedRowAsync(NotificationOutboxKind.Email, NotificationOutboxPayload.Serialize(Email()),
            row => row.DeliveredAt = Now - NotificationOutboxDispatcher.DeliveredRowRetention - TimeSpan.FromHours(1));
        var channels = new Channels();

        var delivered = await Dispatcher(channels).DispatchPendingAsync(Now, CancellationToken.None);

        delivered.Should().Be(0, "a delivered row is never sent again");
        channels.Email.Reader.Count.Should().Be(0);
        (await FindAsync(recent)).Should().NotBeNull();
        (await FindAsync(old)).Should().BeNull();
    }

    [Fact]
    public async Task Relay_ARetryOfAnInsertThatActuallyLanded_DoesNotStoreItTwice()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => _dbFactory.CreateContext());
        await using ServiceProvider provider = services.BuildServiceProvider();
        var relay = new NotificationOutboxRelay(
            Channel.CreateUnbounded<EmailNotification>().Reader, Channel.CreateUnbounded<PushNotificationMessage>().Reader,
            Channel.CreateUnbounded<AdminNotifyRequest>().Reader,
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<NotificationOutboxRelay>.Instance);
        NotificationOutboxMessage row = NotificationOutboxPayload.CreateRow(NotificationOutboxKind.Email, NotificationOutboxPayload.Serialize(Email()), Now);

        (await relay.AppendOnceAsync(row, CancellationToken.None)).Should().BeTrue();
        (await relay.AppendOnceAsync(row, CancellationToken.None)).Should().BeFalse();

        using var ctx = _dbFactory.CreateContext();
        (await ctx.NotificationOutboxMessages.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Dispatcher_LeavesExhaustedRowsAlone_AndDeletesThemAfterTheRetention()
    {
        Guid recent = await SeedRowAsync(NotificationOutboxKind.Email, NotificationOutboxPayload.Serialize(Email()),
            row => row.Attempts = NotificationOutboxDispatcher.MaxAttempts);
        Guid old = await SeedRowAsync(NotificationOutboxKind.Email, NotificationOutboxPayload.Serialize(Email()), row =>
        {
            row.Attempts = NotificationOutboxDispatcher.MaxAttempts;
            row.CreatedAt = Now - NotificationOutboxDispatcher.DeadRowRetention - TimeSpan.FromDays(1);
        });
        var channels = new Channels();

        var delivered = await Dispatcher(channels).DispatchPendingAsync(Now, CancellationToken.None);

        delivered.Should().Be(0);
        channels.Email.Reader.Count.Should().Be(0);
        (await FindAsync(recent)).Should().NotBeNull();
        (await FindAsync(old)).Should().BeNull();
    }

    /// <summary>Runs a rival claim immediately before the dispatcher's own claim on the outbox.</summary>
    private sealed class RivalClaimInterceptor(string rivalSql) : DbCommandInterceptor
    {
        public int? RowsChanged { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (RowsChanged is null && command.CommandText.Contains("UPDATE \"NotificationOutboxMessages\"")
                && command.CommandText.Contains("\"LockedUntil\""))
            {
                using DbCommand rival = command.Connection!.CreateCommand();
                rival.Transaction = command.Transaction;
                rival.CommandText = rivalSql;
                RowsChanged = rival.ExecuteNonQuery();
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>Right after the dispatcher's claim, another dispatcher takes the row over.</summary>
    private sealed class TakeoverAfterClaimInterceptor(string takeoverSql) : DbCommandInterceptor
    {
        public int? RowsChanged { get; private set; }

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (RowsChanged is null && result == 1 && command.CommandText.Contains("UPDATE \"NotificationOutboxMessages\"")
                && command.CommandText.Contains("\"ClaimToken\""))
            {
                using DbCommand takeover = command.Connection!.CreateCommand();
                takeover.Transaction = command.Transaction;
                takeover.CommandText = takeoverSql;
                RowsChanged = takeover.ExecuteNonQuery();
            }

            return await base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>Delays the pass after it has listed the candidate rows.</summary>
    private sealed class SlowListingInterceptor(TimeSpan delay) : DbCommandInterceptor
    {
        private bool _delayed;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (!_delayed && command.CommandText.Contains("FROM \"NotificationOutboxMessages\""))
            {
                _delayed = true;
                await Task.Delay(delay, cancellationToken);
            }

            return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }
    }
}
