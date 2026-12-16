using System.Data.Common;
using Civiti.Application.Services;
using Civiti.Domain.Entities;
using Civiti.Infrastructure.Services.McpAdmin;
using Civiti.Tests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;

namespace Civiti.Tests.Services;

/// <summary>
/// The MCP admin opt-in, its kill-switch and the sweep's database-only check
/// (auth-design.md §9.1).
/// </summary>
public class McpAdminAccessTests : IDisposable
{
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IOpenIddictTokenManager> _tokens = new();
    private readonly Mock<IOpenIddictAuthorizationManager> _authorizations = new();
    private readonly List<string> _revokedTokenIds = [];
    private readonly List<string> _revokedAuthorizationIds = [];
    private readonly List<string> _tokensRevokedByAuthorization = [];

    /// <summary>OpenIddict authorizations by subject: (id, scopes, status).</summary>
    private readonly Dictionary<string, List<(string Id, string[] Scopes, string Status)>> _grants = new();

    public McpAdminAccessTests()
    {
        _tokens.Setup(t => t.FindByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string id, CancellationToken _) => new ValueTask<object?>(id));
        _tokens.Setup(t => t.TryRevokeAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Returns((object token, CancellationToken _) =>
            {
                _revokedTokenIds.Add((string)token);
                return new ValueTask<bool>(true);
            });
        _tokens.Setup(t => t.RevokeByAuthorizationIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string id, CancellationToken _) =>
            {
                _tokensRevokedByAuthorization.Add(id);
                return new ValueTask<long>(1);
            });

        // An authorization is represented by its id string.
        _authorizations.Setup(a => a.FindBySubjectAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string subject, CancellationToken _) => ToAsync(
                (_grants.GetValueOrDefault(subject) ?? []).Select(g => (object)g.Id)));
        _authorizations.Setup(a => a.HasStatusAsync(It.IsAny<object>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((object id, string status, CancellationToken _) => new ValueTask<bool>(Grant(id).Status == status));
        _authorizations.Setup(a => a.GetScopesAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Returns((object id, CancellationToken _) => new ValueTask<System.Collections.Immutable.ImmutableArray<string>>([.. Grant(id).Scopes]));
        _authorizations.Setup(a => a.GetIdAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Returns((object id, CancellationToken _) => new ValueTask<string?>((string)id));
        _authorizations.Setup(a => a.TryRevokeAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Returns((object id, CancellationToken _) =>
            {
                _revokedAuthorizationIds.Add((string)id);
                return new ValueTask<bool>(true);
            });
    }

    private (string Id, string[] Scopes, string Status) Grant(object id) =>
        _grants.Values.SelectMany(g => g).Single(g => g.Id == (string)id);

    private void SeedGrant(string subject, string id, string status, params string[] scopes)
    {
        if (!_grants.TryGetValue(subject, out var list))
        {
            _grants[subject] = list = [];
        }
        list.Add((id, scopes, status));
    }

    private static async IAsyncEnumerable<object> ToAsync(IEnumerable<object> items)
    {
        foreach (var item in items)
        {
            yield return item;
            await Task.Yield();
        }
    }

    public void Dispose() => _dbFactory.Dispose();

    private McpAdminSessionRevoker Revoker() =>
        new(_dbFactory.CreateContext(), _authorizations.Object, _tokens.Object, NullLogger<McpAdminSessionRevoker>.Instance);

    private McpAdminAccessService Service(params IInterceptor[] interceptors) =>
        new(_dbFactory.CreateContext(interceptors), Revoker());

    private async Task<bool?> StoredAccessAsync(Guid userProfileId)
    {
        using var ctx = _dbFactory.CreateContext();
        return (await ctx.McpAdminAccess.AsNoTracking().FirstOrDefaultAsync(a => a.UserProfileId == userProfileId))?.Enabled;
    }

    /// <summary>A stored OpenIddict authorization, as the sweep discovers them.</summary>
    private async Task SeedStoredAuthorizationAsync(string subject, string id, params string[] scopes)
    {
        using var ctx = _dbFactory.CreateContext();
        ctx.Set<OpenIddictEntityFrameworkCoreAuthorization>().Add(new OpenIddictEntityFrameworkCoreAuthorization
        {
            Id = id,
            Subject = subject,
            Status = OpenIddictConstants.Statuses.Valid,
            Type = OpenIddictConstants.AuthorizationTypes.AdHoc,
            Scopes = System.Text.Json.JsonSerializer.Serialize(scopes),
            CreationDate = DateTime.UtcNow
        });
        await ctx.SaveChangesAsync();
    }

    private static readonly DateTime LongAgo = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private async Task<DateTime?> StoredUpdatedAtAsync(Guid userProfileId)
    {
        using var ctx = _dbFactory.CreateContext();
        return (await ctx.McpAdminAccess.AsNoTracking().FirstOrDefaultAsync(a => a.UserProfileId == userProfileId))?.UpdatedAt;
    }

    private async Task<UserProfile> SeedUserAsync(bool? access = null, bool deleted = false, DateTime? updatedAt = null)
    {
        var user = TestDataBuilder.CreateUser();
        user.IsDeleted = deleted;
        using var ctx = _dbFactory.CreateContext();
        ctx.UserProfiles.Add(user);
        if (access is not null)
        {
            ctx.McpAdminAccess.Add(new McpAdminAccess { UserProfileId = user.Id, Enabled = access.Value, UpdatedAt = updatedAt ?? DateTime.UtcNow });
        }
        await ctx.SaveChangesAsync();
        return user;
    }

    private async Task<McpSession> SeedSessionAsync(string supabaseUserId, params string[] scopes)
    {
        var session = new McpSession
        {
            Id = Guid.NewGuid(),
            ClientId = "claude-code",
            SupabaseUserId = supabaseUserId,
            OpenIddictTokenId = $"token-{Guid.NewGuid():N}",
            ScopesGranted = [.. scopes]
        };
        using var ctx = _dbFactory.CreateContext();
        ctx.McpSessions.Add(session);
        await ctx.SaveChangesAsync();
        return session;
    }

    private async Task<McpSession> ReloadAsync(McpSession session)
    {
        using var ctx = _dbFactory.CreateContext();
        return await ctx.McpSessions.AsNoTracking().FirstAsync(s => s.Id == session.Id);
    }

    // ── Opt-in ──

    [Fact]
    public async Task AnAdminCanSwitchTheirOwnAccessOn()
    {
        var admin = await SeedUserAsync();

        var change = await Service().SetAsync(admin.SupabaseUserId, admin.SupabaseUserId, enabled: true);

        change.Should().Be(new McpAdminAccessChange(McpAdminAccessChangeOutcome.Success, true, 0, 0));
        (await Service().GetAsync(admin.SupabaseUserId)).Should().BeTrue();
        (await new McpAdminAccessReader(_dbFactory.CreateContext()).EnabledSinceAsync(admin.Id)).Should().NotBeNull();
    }

    [Fact]
    public async Task NobodyCanSwitchAccessOnForSomeoneElse()
    {
        var actor = await SeedUserAsync();
        var target = await SeedUserAsync();

        var change = await Service().SetAsync(actor.SupabaseUserId, target.SupabaseUserId, enabled: true);

        change.Outcome.Should().Be(McpAdminAccessChangeOutcome.CannotEnableForAnotherUser);
        (await Service().GetAsync(target.SupabaseUserId)).Should().BeFalse();
    }

    [Fact]
    public async Task AnUnknownTarget_IsNotFound()
    {
        var actor = await SeedUserAsync();

        var change = await Service().SetAsync(actor.SupabaseUserId, "no-such-user", enabled: false);

        change.Outcome.Should().Be(McpAdminAccessChangeOutcome.TargetNotFound);
        (await Service().GetAsync("no-such-user")).Should().BeNull();
    }

    [Fact]
    public async Task WithoutARow_AccessIsOff()
    {
        var admin = await SeedUserAsync();

        (await new McpAdminAccessReader(_dbFactory.CreateContext()).EnabledSinceAsync(admin.Id)).Should().BeNull();
    }

    // ── Kill-switch ──

    [Fact]
    public async Task SwitchingSomeoneOff_RevokesOnlyTheirAdminScopedSessions()
    {
        var actor = await SeedUserAsync(access: true);
        var target = await SeedUserAsync(access: true);
        var adminSession = await SeedSessionAsync(target.SupabaseUserId, "civiti.read", "civiti.admin.read", "civiti.admin.write");
        var writeOnly = await SeedSessionAsync(target.SupabaseUserId, "civiti.admin.write");
        var citizenSession = await SeedSessionAsync(target.SupabaseUserId, "civiti.read", "civiti.write");
        var someoneElses = await SeedSessionAsync(actor.SupabaseUserId, "civiti.admin.read");

        var change = await Service().SetAsync(actor.SupabaseUserId, target.SupabaseUserId, enabled: false);

        change.Should().Be(new McpAdminAccessChange(McpAdminAccessChangeOutcome.Success, false, 2, 0));
        (await ReloadAsync(adminSession)).RevokedReason.Should().Be(McpAdminSessionRevoker.AdminAccessDisabledReason);
        (await ReloadAsync(writeOnly)).RevokedAt.Should().NotBeNull();
        (await ReloadAsync(citizenSession)).RevokedAt.Should().BeNull();
        (await ReloadAsync(someoneElses)).RevokedAt.Should().BeNull();
        _revokedTokenIds.Should().BeEquivalentTo([adminSession.OpenIddictTokenId, writeOnly.OpenIddictTokenId]);
        (await Service().GetAsync(target.SupabaseUserId)).Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task SwitchingOn_FromOff_ClosesTheAdminGrantsMadeWhileItWasOff_BeforeStoringOn(bool? access)
    {
        // An admin approved a forwarded admin-connector link while access was off. The sweep spares
        // everyone who is opted in, so switching on must close that grant itself, or it would work.
        var admin = await SeedUserAsync(access);
        var session = await SeedSessionAsync(admin.SupabaseUserId, "civiti.read", "civiti.admin.read");
        var citizenSession = await SeedSessionAsync(admin.SupabaseUserId, "civiti.read", "civiti.write");
        SeedGrant(admin.SupabaseUserId, "forwarded-grant", OpenIddictConstants.Statuses.Valid, "civiti.read", "civiti.admin.read", "civiti.admin.write");
        SeedGrant(admin.SupabaseUserId, "citizen-grant", OpenIddictConstants.Statuses.Valid, "civiti.read", "civiti.write");

        var storedWhileRevoking = new List<bool?>();
        _authorizations.Setup(a => a.TryRevokeAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Returns((object id, CancellationToken _) =>
            {
                _revokedAuthorizationIds.Add((string)id);
                using var ctx = _dbFactory.CreateContext();
                storedWhileRevoking.Add(ctx.McpAdminAccess.AsNoTracking().FirstOrDefault(a => a.UserProfileId == admin.Id)?.Enabled);
                return new ValueTask<bool>(true);
            });

        var change = await Service().SetAsync(admin.SupabaseUserId, admin.SupabaseUserId, enabled: true);

        change.Should().Be(new McpAdminAccessChange(McpAdminAccessChangeOutcome.Success, true, 1, 1));
        _revokedAuthorizationIds.Should().Equal("forwarded-grant");
        storedWhileRevoking.Should().Equal([access], "the revoke runs before access is stored as on");
        (await ReloadAsync(session)).RevokedReason.Should().Be(McpAdminSessionRevoker.AdminAccessEnabledResetReason);
        (await ReloadAsync(citizenSession)).RevokedAt.Should().BeNull();
        (await StoredAccessAsync(admin.Id)).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task SwitchingOn_FromOff_StampsTheSwitchOnTime_WhichTheReaderReturns(bool? access)
    {
        // The MCP gate refuses admin tokens issued before this time, so it must move on every
        // switch-on from off.
        var admin = await SeedUserAsync(access, updatedAt: LongAgo);
        var before = DateTime.UtcNow.AddSeconds(-1);

        await Service().SetAsync(admin.SupabaseUserId, admin.SupabaseUserId, enabled: true);

        var stamped = await StoredUpdatedAtAsync(admin.Id);
        stamped.Should().BeAfter(before);
        (await new McpAdminAccessReader(_dbFactory.CreateContext()).EnabledSinceAsync(admin.Id)).Should().Be(stamped);
    }

    [Fact]
    public async Task SwitchingOn_WhenAlreadyOn_KeepsTheSwitchOnTime()
    {
        // Rewriting it would make the gate refuse the admin's live connections.
        var admin = await SeedUserAsync(access: true, updatedAt: LongAgo);

        await Service().SetAsync(admin.SupabaseUserId, admin.SupabaseUserId, enabled: true);

        (await StoredUpdatedAtAsync(admin.Id)).Should().Be(LongAgo);
        (await new McpAdminAccessReader(_dbFactory.CreateContext()).EnabledSinceAsync(admin.Id)).Should().Be(LongAgo);
    }

    [Fact]
    public async Task WhileAccessIsOff_TheReaderReturnsNoSwitchOnTime()
    {
        var admin = await SeedUserAsync(access: false, updatedAt: LongAgo);

        (await new McpAdminAccessReader(_dbFactory.CreateContext()).EnabledSinceAsync(admin.Id)).Should().BeNull();
    }

    [Fact]
    public async Task SwitchingOn_WhenTheRevokeFails_LeavesAccessOff()
    {
        var admin = await SeedUserAsync(access: false);
        await SeedSessionAsync(admin.SupabaseUserId, "civiti.admin.read");
        _authorizations.Setup(a => a.FindBySubjectAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("database unavailable"));

        var switchOn = () => Service().SetAsync(admin.SupabaseUserId, admin.SupabaseUserId, enabled: true);

        await switchOn.Should().ThrowAsync<InvalidOperationException>();
        (await StoredAccessAsync(admin.Id)).Should().BeFalse();
        (await new McpAdminAccessReader(_dbFactory.CreateContext()).IsEnabledForSupabaseUserAsync(admin.SupabaseUserId)).Should().BeFalse();
    }

    [Fact]
    public async Task SwitchingOn_WhenAlreadyOn_RevokesNothing()
    {
        // A repeated switch-on must not end the admin's live sessions.
        var admin = await SeedUserAsync(access: true);
        var session = await SeedSessionAsync(admin.SupabaseUserId, "civiti.admin.read");
        SeedGrant(admin.SupabaseUserId, "live-grant", OpenIddictConstants.Statuses.Valid, "civiti.admin.read");

        var change = await Service().SetAsync(admin.SupabaseUserId, admin.SupabaseUserId, enabled: true);

        change.Should().Be(new McpAdminAccessChange(McpAdminAccessChangeOutcome.Success, true, 0, 0));
        (await ReloadAsync(session)).RevokedAt.Should().BeNull();
        _revokedAuthorizationIds.Should().BeEmpty();
        _revokedTokenIds.Should().BeEmpty();
    }

    [Fact]
    public async Task SwitchingSomeoneOff_RevokesEveryAdminScopedGrant_EvenChainsNoSessionRowPointsAt()
    {
        // McpSessions keeps one row per user and client, so a second sign-in from the same client
        // starts a token chain the row no longer links to. Only revoking the authorization ends it.
        var actor = await SeedUserAsync(access: true);
        var target = await SeedUserAsync(access: true);
        await SeedSessionAsync(target.SupabaseUserId, "civiti.admin.read");
        SeedGrant(target.SupabaseUserId, "auth-linked", OpenIddictConstants.Statuses.Valid, "civiti.read", "civiti.admin.read");
        SeedGrant(target.SupabaseUserId, "auth-second-chain", OpenIddictConstants.Statuses.Valid, "civiti.admin.write");
        SeedGrant(target.SupabaseUserId, "auth-citizen", OpenIddictConstants.Statuses.Valid, "civiti.read", "civiti.write");
        SeedGrant(target.SupabaseUserId, "auth-already-revoked", OpenIddictConstants.Statuses.Revoked, "civiti.admin.read");
        SeedGrant(actor.SupabaseUserId, "auth-of-the-actor", OpenIddictConstants.Statuses.Valid, "civiti.admin.read");

        var change = await Service().SetAsync(actor.SupabaseUserId, target.SupabaseUserId, enabled: false);

        change.RevokedAuthorizations.Should().Be(2);
        _revokedAuthorizationIds.Should().BeEquivalentTo(["auth-linked", "auth-second-chain"]);
        _tokensRevokedByAuthorization.Should().BeEquivalentTo(["auth-linked", "auth-second-chain"]);
    }

    [Fact]
    public async Task SwitchingOff_WhileAnotherRequestSwitchesOn_StoresOff()
    {
        // The other request enables the row after this one started but before it writes. A
        // tracked load-then-assign would see "false → false", skip the column and leave it on.
        var actor = await SeedUserAsync(access: true);
        var target = await SeedUserAsync(access: false);
        var rival = new RivalWriteInterceptor("UPDATE \"McpAdminAccess\" SET \"Enabled\" = 1", "UPDATE \"McpAdminAccess\"");

        var change = await Service(rival).SetAsync(actor.SupabaseUserId, target.SupabaseUserId, enabled: false);

        rival.RowsChanged.Should().BeGreaterThan(0, "the test means nothing unless the rival really switched it on");
        change.Enabled.Should().BeFalse();
        (await StoredAccessAsync(target.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task SwitchingOff_WhenAnotherRequestCreatesTheRowFirst_StoresOff()
    {
        var actor = await SeedUserAsync(access: true);
        var target = await SeedUserAsync();
        var rival = new RivalWriteInterceptor(
            $"INSERT INTO \"McpAdminAccess\" (\"UserProfileId\", \"Enabled\", \"UpdatedAt\") VALUES ('{target.Id.ToString().ToUpperInvariant()}', 1, '2026-01-01 00:00:00')",
            "INSERT INTO \"McpAdminAccess\"");

        var change = await Service(rival).SetAsync(actor.SupabaseUserId, target.SupabaseUserId, enabled: false);

        rival.RowsChanged.Should().Be(1, "the test means nothing unless the rival really created the row");
        change.Outcome.Should().Be(McpAdminAccessChangeOutcome.Success);
        (await StoredAccessAsync(target.Id)).Should().BeFalse();
    }

    // ── Sweep check ──

    [Fact]
    public async Task Sweep_RevokesAdminSessionsOfEveryoneWhoIsNotOptedIn()
    {
        var optedIn = await SeedUserAsync(access: true);
        var switchedOff = await SeedUserAsync(access: false);
        var neverOptedIn = await SeedUserAsync();
        var deleted = await SeedUserAsync(access: true, deleted: true);

        var kept = await SeedSessionAsync(optedIn.SupabaseUserId, "civiti.admin.read");
        var off = await SeedSessionAsync(switchedOff.SupabaseUserId, "civiti.admin.write");
        var never = await SeedSessionAsync(neverOptedIn.SupabaseUserId, "civiti.admin.read");
        var gone = await SeedSessionAsync(deleted.SupabaseUserId, "civiti.admin.read");
        var noProfile = await SeedSessionAsync("orphan-sub", "civiti.admin.read");
        var citizen = await SeedSessionAsync(neverOptedIn.SupabaseUserId, "civiti.read");

        var revoked = await Revoker().RevokeWithoutAdminAccessAsync(CancellationToken.None);

        revoked.Sessions.Should().Be(4);
        (await ReloadAsync(kept)).RevokedAt.Should().BeNull();
        (await ReloadAsync(citizen)).RevokedAt.Should().BeNull();
        foreach (var session in new[] { off, never, gone, noProfile })
        {
            (await ReloadAsync(session)).RevokedReason.Should().Be(McpAdminSessionRevoker.AdminAccessDisabledReason);
        }
    }

    [Fact]
    public async Task Sweep_AlsoRevokesTheGrantsOfThoseUsers()
    {
        var optedIn = await SeedUserAsync(access: true);
        var switchedOff = await SeedUserAsync(access: false);
        await SeedSessionAsync(optedIn.SupabaseUserId, "civiti.admin.read");
        await SeedSessionAsync(switchedOff.SupabaseUserId, "civiti.admin.read");
        SeedGrant(optedIn.SupabaseUserId, "kept", OpenIddictConstants.Statuses.Valid, "civiti.admin.read");
        SeedGrant(switchedOff.SupabaseUserId, "revoked", OpenIddictConstants.Statuses.Valid, "civiti.admin.read");

        var revoked = await Revoker().RevokeWithoutAdminAccessAsync(CancellationToken.None);

        revoked.Authorizations.Should().Be(1);
        _revokedAuthorizationIds.Should().Equal("revoked");
    }

    [Fact]
    public async Task Sweep_FindsAnAdminGrantHiddenBehindALaterCitizenOnlySessionRow()
    {
        // The session row is kept per user and client and its scopes are replaced on each sign-in,
        // so after a citizen-only sign-in nothing in McpSessions points at the earlier admin grant.
        var switchedOff = await SeedUserAsync(access: false);
        var optedIn = await SeedUserAsync(access: true);
        await SeedSessionAsync(switchedOff.SupabaseUserId, "civiti.read", "civiti.write");
        await SeedStoredAuthorizationAsync(switchedOff.SupabaseUserId, "older-admin-grant", "civiti.read", "civiti.admin.write");
        await SeedStoredAuthorizationAsync(optedIn.SupabaseUserId, "opted-in-grant", "civiti.admin.read");
        SeedGrant(switchedOff.SupabaseUserId, "older-admin-grant", OpenIddictConstants.Statuses.Valid, "civiti.read", "civiti.admin.write");
        SeedGrant(optedIn.SupabaseUserId, "opted-in-grant", OpenIddictConstants.Statuses.Valid, "civiti.admin.read");

        var revoked = await Revoker().RevokeWithoutAdminAccessAsync(CancellationToken.None);

        revoked.Authorizations.Should().Be(1);
        _revokedAuthorizationIds.Should().Equal("older-admin-grant");
    }

    [Fact]
    public async Task Sweep_LeavesAlreadyRevokedSessionsAlone()
    {
        var neverOptedIn = await SeedUserAsync();
        var session = await SeedSessionAsync(neverOptedIn.SupabaseUserId, "civiti.admin.read");
        using (var ctx = _dbFactory.CreateContext())
        {
            var row = await ctx.McpSessions.FirstAsync(s => s.Id == session.Id);
            row.RevokedAt = DateTime.UtcNow.AddDays(-1);
            row.RevokedReason = "user_revoked";
            await ctx.SaveChangesAsync();
        }

        var revoked = await Revoker().RevokeWithoutAdminAccessAsync(CancellationToken.None);

        revoked.Sessions.Should().Be(0);
        (await ReloadAsync(session)).RevokedReason.Should().Be("user_revoked");
    }

    // ── One opt-in test for the sweep, the consent page and /authorize ──

    [Theory]
    [InlineData("no row", false)]
    [InlineData("disabled row", false)]
    [InlineData("enabled row", true)]
    [InlineData("enabled row on a deleted profile", false)]
    [InlineData("unknown sub", false)]
    public async Task TheReader_AgreesWithTheSweep(string caseName, bool expectedOptedIn)
    {
        var sub = caseName switch
        {
            "no row" => (await SeedUserAsync()).SupabaseUserId,
            "disabled row" => (await SeedUserAsync(access: false)).SupabaseUserId,
            "enabled row" => (await SeedUserAsync(access: true)).SupabaseUserId,
            "enabled row on a deleted profile" => (await SeedUserAsync(access: true, deleted: true)).SupabaseUserId,
            _ => "unknown-sub"
        };
        var session = await SeedSessionAsync(sub, "civiti.admin.read");
        await SeedStoredAuthorizationAsync(sub, "grant", "civiti.admin.write");
        SeedGrant(sub, "grant", OpenIddictConstants.Statuses.Valid, "civiti.admin.write");

        var optedIn = await new McpAdminAccessReader(_dbFactory.CreateContext()).IsEnabledForSupabaseUserAsync(sub);
        await Revoker().RevokeWithoutAdminAccessAsync(CancellationToken.None);

        optedIn.Should().Be(expectedOptedIn, caseName);
        ((await ReloadAsync(session)).RevokedAt is null).Should().Be(optedIn, "the sweep keeps exactly the sessions the reader lets through");
        _revokedAuthorizationIds.Contains("grant").Should().Be(!optedIn, "and the grants");
    }

    /// <summary>Runs a competing write immediately before the first command containing <paramref name="trigger"/>.</summary>
    private sealed class RivalWriteInterceptor(string rivalSql, string trigger) : DbCommandInterceptor
    {
        public int? RowsChanged { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            RunRival(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            RunRival(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void RunRival(DbCommand command)
        {
            if (RowsChanged is not null || !command.CommandText.Contains(trigger))
            {
                return;
            }

            using DbCommand rival = command.Connection!.CreateCommand();
            rival.Transaction = command.Transaction;
            rival.CommandText = rivalSql;
            RowsChanged = rival.ExecuteNonQuery();
        }
    }
}
