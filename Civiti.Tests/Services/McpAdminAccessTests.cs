using Civiti.Application.Services;
using Civiti.Domain.Entities;
using Civiti.Infrastructure.Services.McpAdmin;
using Civiti.Tests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OpenIddict.Abstractions;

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

    private McpAdminAccessService Service() => new(_dbFactory.CreateContext(), Revoker());

    private async Task<UserProfile> SeedUserAsync(bool? access = null, bool deleted = false)
    {
        var user = TestDataBuilder.CreateUser();
        user.IsDeleted = deleted;
        using var ctx = _dbFactory.CreateContext();
        ctx.UserProfiles.Add(user);
        if (access is not null)
        {
            ctx.McpAdminAccess.Add(new McpAdminAccess { UserProfileId = user.Id, Enabled = access.Value, UpdatedAt = DateTime.UtcNow });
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
        (await new McpAdminAccessReader(_dbFactory.CreateContext()).IsEnabledAsync(admin.Id)).Should().BeTrue();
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

        (await new McpAdminAccessReader(_dbFactory.CreateContext()).IsEnabledAsync(admin.Id)).Should().BeFalse();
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

    [Fact]
    public async Task SwitchingOn_RevokesNothing()
    {
        var admin = await SeedUserAsync();
        var session = await SeedSessionAsync(admin.SupabaseUserId, "civiti.admin.read");

        await Service().SetAsync(admin.SupabaseUserId, admin.SupabaseUserId, enabled: true);

        (await ReloadAsync(session)).RevokedAt.Should().BeNull();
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
}
