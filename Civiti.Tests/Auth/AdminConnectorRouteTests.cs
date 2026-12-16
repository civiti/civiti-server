using System.Collections.Immutable;
using System.Security.Claims;
using System.Text.Json;
using Civiti.Auth.Authentication;
using Civiti.Auth.Endpoints;
using Civiti.Auth.Pages;
using Civiti.Auth.Startup;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Civiti.Tests.Auth;

/// <summary>
/// The route admins use to obtain <c>civiti.admin.*</c> (auth-design.md §6, §9): the seeded
/// <c>claude-ai-admin</c> client for claude.ai connectors, <c>claude-code</c> calling back on
/// <c>localhost</c>, and everything that must stay closed (DCR, non-admins, Claude Desktop's
/// unused loopback entry).
/// </summary>
public class AdminConnectorRouteTests
{
    private const string ClaudeAiCallback = "https://claude.ai/api/mcp/auth_callback";
    private static readonly string[] AllFourScopes =
        ["civiti.read", "civiti.write", "civiti.admin.read", "civiti.admin.write"];

    // ── Allow-list seed ────────────────────────────────────────────────────────────────

    private static async Task<IReadOnlyDictionary<string, OpenIddictApplicationDescriptor>> SeedAsync()
    {
        var created = new Dictionary<string, OpenIddictApplicationDescriptor>();
        var manager = new Mock<IOpenIddictApplicationManager>();
        manager.Setup(m => m.FindByClientIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<object?>((object?)null));
        manager.Setup(m => m.CreateAsync(It.IsAny<OpenIddictApplicationDescriptor>(), It.IsAny<CancellationToken>()))
            .Callback<OpenIddictApplicationDescriptor, CancellationToken>((d, _) => created[d.ClientId!] = d)
            .Returns(new ValueTask<object>(new object()));

        var services = new ServiceCollection().AddSingleton(manager.Object).BuildServiceProvider();
        var seeder = new ClientAllowListSeeder(services, NullLogger<ClientAllowListSeeder>.Instance);
        await seeder.StartAsync(CancellationToken.None);
        await seeder.ExecuteTask!;
        return created;
    }

    private static bool AllowsAdmin(OpenIddictApplicationDescriptor d) =>
        d.Properties.TryGetValue("civiti.allows_admin_scopes", out var v) && v.ValueKind == JsonValueKind.True;

    [Fact]
    public async Task Seed_OnlyClaudeAiAdminAndClaudeCode_AllowAdminScopes()
    {
        var seeded = await SeedAsync();

        seeded.Values.Where(AllowsAdmin).Select(d => d.ClientId)
            .Should().BeEquivalentTo("claude-ai-admin", "claude-code");
    }

    [Fact]
    public async Task Seed_ClaudeAiAdmin_IsAPublicVerifiedClientOnTheClaudeAiCallbackOnly()
    {
        var admin = (await SeedAsync())["claude-ai-admin"];

        admin.RedirectUris.Select(u => u.ToString()).Should().Equal(ClaudeAiCallback);
        admin.ClientType.Should().Be(OpenIddictConstants.ClientTypes.Public);
        admin.ConsentType.Should().Be(OpenIddictConstants.ConsentTypes.Explicit);
        admin.Properties["civiti.is_allow_listed"].ValueKind.Should().Be(JsonValueKind.True);
        // PKCE isn't a per-client requirement here: Civiti.Auth's Program.cs calls
        // RequireProofKeyForCodeExchange() for every client.
    }

    [Fact]
    public async Task Seed_ClaudeDesktop_NoLongerCarriesAdminAccess()
    {
        // Desktop's remote connectors call back on claude.ai, so its loopback entry is unused;
        // leaving the flag on would let any local app presenting this id ask for admin scopes.
        // The flag is written as an explicit false so UpdateAsync clears it on existing rows.
        var desktop = (await SeedAsync())["claude-desktop"];

        desktop.Properties["civiti.allows_admin_scopes"].ValueKind.Should().Be(JsonValueKind.False);
        desktop.Permissions.Should().NotContain(p => p.StartsWith(OpenIddictConstants.Permissions.Prefixes.Scope + "civiti.admin."));
    }

    [Fact]
    public async Task Seed_EveryClientOnAWebRelay_IsASharedRelayClientNeedingFreshApproval()
    {
        // A seeded id on a shared web callback can be used by anyone, so remembered consent must
        // never cover it (FreshApproval). Adding such a client without listing it would reopen
        // the forwarded-link hole.
        var relay = (await SeedAsync()).Values
            .Where(d => d.RedirectUris.Any(u => u.Scheme == Uri.UriSchemeHttps))
            .Select(d => d.ClientId);

        FreshApproval.SharedRelayClientIds.Should().BeEquivalentTo(relay);
    }

    // ── AdminScopeFilter over the seeded clients ──────────────────────────────────────

    private static async Task<AdminScopeFilter> FilterOverSeedAsync(params OpenIddictApplicationDescriptor[] extra)
    {
        var all = (await SeedAsync()).Values.Concat(extra).ToDictionary(d => d.ClientId!);
        var manager = new Mock<IOpenIddictApplicationManager>();
        manager.Setup(m => m.FindByClientIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string id, CancellationToken _) => new ValueTask<object?>(all.GetValueOrDefault(id)));
        manager.Setup(m => m.GetPropertiesAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Returns((object app, CancellationToken _) => new ValueTask<ImmutableDictionary<string, JsonElement>>(
                ((OpenIddictApplicationDescriptor)app).Properties.ToImmutableDictionary()));
        return new AdminScopeFilter(manager.Object, NullLogger<AdminScopeFilter>.Instance);
    }

    [Theory]
    [InlineData("claude-ai-admin")]
    [InlineData("claude-code")]
    public async Task Filter_FlaggedClientAndAdmin_KeepsAdminScopes(string clientId)
    {
        var filter = await FilterOverSeedAsync();

        var result = await filter.FilterAsync(clientId, "admin", AllFourScopes, CancellationToken.None);

        result.Allowed.Should().BeEquivalentTo(AllFourScopes);
        result.Stripped.Should().BeEmpty();
    }

    [Theory]
    [InlineData("claude-ai-admin", "user")]      // flagged client, citizen account
    [InlineData("claude-ai-admin", null)]        // flagged client, no role claim
    [InlineData("claude-desktop", "admin")]      // admin account, unflagged seeded client
    [InlineData("claude-ai", "admin")]           // the citizen claude.ai entry
    [InlineData("dcr-registered", "admin")]      // a DCR client (never flagged)
    [InlineData("unknown-client", "admin")]
    public async Task Filter_StripsAdminScopes_UnlessFlaggedClientAndAdminRole(string clientId, string? role)
    {
        var dcr = new OpenIddictApplicationDescriptor { ClientId = "dcr-registered" };
        dcr.RedirectUris.Add(new Uri(ClaudeAiCallback));
        var filter = await FilterOverSeedAsync(dcr);

        var result = await filter.FilterAsync(clientId, role, AllFourScopes, CancellationToken.None);

        result.Allowed.Should().BeEquivalentTo("civiti.read", "civiti.write");
        result.Stripped.Should().BeEquivalentTo("civiti.admin.read", "civiti.admin.write");
    }

    [Theory]
    [InlineData("\tciviti.admin.read")]
    [InlineData("civiti.admin.read\u00a0")]
    [InlineData(" civiti.admin.write\r")]
    [InlineData("CIVITI.ADMIN.READ")]
    [InlineData("civiti.admin.*")]
    [InlineData("profile")]
    public async Task Filter_DropsEveryScopeNameItDoesNotKnowExactly(string unknown)
    {
        var filter = await FilterOverSeedAsync();

        var result = await filter.FilterAsync("claude-ai-admin", "admin", ["civiti.read", unknown, "offline_access"], CancellationToken.None);

        result.Allowed.Should().BeEquivalentTo("civiti.read", "offline_access");
        result.Stripped.Should().Equal(unknown);
    }

    // ── /authorize and /token redirect validation for claude-code on localhost ─────────

    private static Mock<IOpenIddictApplicationManager> ManagerFor(string clientId, params string[] registeredRedirects)
    {
        var app = new object();
        var manager = new Mock<IOpenIddictApplicationManager>();
        manager.Setup(m => m.FindByClientIdAsync(clientId, It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<object?>(app));
        manager.Setup(m => m.ValidateRedirectUriAsync(app, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((object _, string uri, CancellationToken _) => new ValueTask<bool>(registeredRedirects.Contains(uri)));
        manager.Setup(m => m.GetRedirectUrisAsync(app, It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<ImmutableArray<string>>(registeredRedirects.ToImmutableArray()));
        return manager;
    }

    private static OpenIddictServerTransaction Transaction(OpenIddictRequest request) => new()
    {
        Request = request,
        Options = new OpenIddictServerOptions(),
        Logger = NullLogger.Instance
    };

    private static async Task<ValidateAuthorizationRequestContext> AuthorizeAsync(
        Mock<IOpenIddictApplicationManager> manager, string clientId, string redirectUri)
    {
        var context = new ValidateAuthorizationRequestContext(Transaction(new OpenIddictRequest
        {
            ClientId = clientId,
            RedirectUri = redirectUri
        }));
        if (string.IsNullOrEmpty(context.RedirectUri))
        {
            context.SetRedirectUri(redirectUri);
        }
        await new LoopbackAwareAuthorizationRedirectUriValidator(
            manager.Object, NullLogger<LoopbackAwareAuthorizationRedirectUriValidator>.Instance).HandleAsync(context);
        return context;
    }

    [Theory]
    [InlineData("http://localhost:53682/callback")]
    [InlineData("http://LOCALHOST:8080/callback")]
    [InlineData("http://127.0.0.1:53682/callback")]
    public async Task Authorize_ClaudeCode_AcceptsLoopbackCallbackOnAnyPort(string redirectUri)
    {
        var manager = ManagerFor("claude-code", "http://127.0.0.1:0/callback");

        var context = await AuthorizeAsync(manager, "claude-code", redirectUri);

        context.IsRejected.Should().BeFalse();
        manager.Verify(m => m.GetRedirectUrisAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("http://localhost:53682/other")]          // path must still match
    [InlineData("https://localhost:53682/callback")]      // scheme must still match
    [InlineData("http://localhost.evil.com:53682/callback")]
    [InlineData("http://evil.com/callback")]
    public async Task Authorize_ClaudeCode_RejectsAnythingButTheRegisteredLoopbackShape(string redirectUri)
    {
        var manager = ManagerFor("claude-code", "http://127.0.0.1:0/callback");

        var context = await AuthorizeAsync(manager, "claude-code", redirectUri);

        context.IsRejected.Should().BeTrue();
    }

    [Fact]
    public async Task Authorize_ClaudeAiAdmin_AcceptsOnlyTheExactClaudeAiCallback()
    {
        var manager = ManagerFor("claude-ai-admin", ClaudeAiCallback);

        (await AuthorizeAsync(manager, "claude-ai-admin", ClaudeAiCallback)).IsRejected.Should().BeFalse();
        (await AuthorizeAsync(manager, "claude-ai-admin", "http://localhost:53682/api/mcp/auth_callback")).IsRejected.Should().BeTrue();
        (await AuthorizeAsync(manager, "claude-ai-admin", ClaudeAiCallback + "?x=1")).IsRejected.Should().BeTrue();
    }

    private static async Task<ValidateTokenRequestContext> ExchangeAsync(
        Mock<IOpenIddictApplicationManager> manager, string clientId, string codeRedirectUri, string requestRedirectUri)
    {
        var codePrincipal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(OpenIddictConstants.Claims.Private.RedirectUri, codeRedirectUri)], "test"));
        var context = new ValidateTokenRequestContext(Transaction(new OpenIddictRequest
        {
            GrantType = OpenIddictConstants.GrantTypes.AuthorizationCode,
            ClientId = clientId,
            RedirectUri = requestRedirectUri
        }))
        {
            AuthorizationCodePrincipal = codePrincipal
        };
        await new LoopbackAwareTokenRedirectUriValidator(
            manager.Object, NullLogger<LoopbackAwareTokenRedirectUriValidator>.Instance).HandleAsync(context);
        return context;
    }

    [Fact]
    public async Task Token_ClaudeCode_ExchangesACodeIssuedToALocalhostCallback()
    {
        var manager = ManagerFor("claude-code", "http://127.0.0.1:0/callback");

        var context = await ExchangeAsync(manager, "claude-code",
            "http://localhost:53682/callback", "http://localhost:53682/callback");

        context.IsRejected.Should().BeFalse();
        manager.Verify(m => m.GetRedirectUrisAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Token_ClaudeCode_RejectsARedirectThatDiffersFromTheAuthorizeRequest()
    {
        var manager = ManagerFor("claude-code", "http://127.0.0.1:0/callback");

        // Same loopback shape, different host spelling: the code was bound to localhost.
        var context = await ExchangeAsync(manager, "claude-code",
            "http://localhost:53682/callback", "http://127.0.0.1:53682/callback");

        context.IsRejected.Should().BeTrue();
    }

    // ── DCR stays capped, now with localhost callbacks too ─────────────────────────────

    [Fact]
    public async Task Register_LocalhostCallback_IsAcceptedButCappedAtCitizenScopes()
    {
        OpenIddictApplicationDescriptor? created = null;
        var manager = new Mock<IOpenIddictApplicationManager>();
        manager.Setup(m => m.CreateAsync(It.IsAny<OpenIddictApplicationDescriptor>(), It.IsAny<CancellationToken>()))
            .Callback<OpenIddictApplicationDescriptor, CancellationToken>((d, _) => created = d)
            .Returns(new ValueTask<object>(new object()));

        var result = await RegisterEndpoint.HandleAsync(
            new RegisterClientRequest
            {
                RedirectUris = ["http://localhost:53682/callback"],
                ClientName = "Claude Code",
                Scope = string.Join(' ', AllFourScopes)
            },
            manager.Object,
            NullLogger<DynamicClientRegistration>.Instance,
            new DefaultHttpContext(),
            CancellationToken.None);

        var json = result.Should().BeAssignableTo<IValueHttpResult>().Subject.Value
            .Should().BeOfType<RegisterClientResponse>().Subject;
        json.Scope.Split(' ').Should().BeEquivalentTo("civiti.read", "civiti.write", "offline_access");
        json.ApplicationType.Should().Be(OpenIddictConstants.ApplicationTypes.Native);

        created.Should().NotBeNull();
        AllowsAdmin(created!).Should().BeFalse();
        created!.Properties.Should().NotContainKey("civiti.is_allow_listed");
        created.Permissions.Should().NotContain(p => p.StartsWith(OpenIddictConstants.Permissions.Prefixes.Scope + "civiti.admin."));
    }

    // ── Consent page warning ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData("dcr-client", new[] { "civiti.read", "civiti.write", "civiti.admin.read" }, true, true)]
    [InlineData("claude-code", new[] { "civiti.admin.write" }, true, true)]
    [InlineData("claude-ai-admin", new[] { "civiti.read", "civiti.write" }, false, true)]
    [InlineData("claude-ai", new[] { "civiti.read", "civiti.write" }, false, true)]
    [InlineData("dcr-client", new[] { "civiti.read", "civiti.write", "offline_access" }, false, false)]
    public void Consent_WarnsWhenTheApprovalCoversOnlyThisRequest(
        string clientId, string[] scopes, bool grantsAdmin, bool warns)
    {
        var model = new ConsentModel(null!, null!, null!, null!, null!, null!, null!)
        {
            ClientId = clientId,
            Scopes = scopes.Select(ConsentModel.ScopeDescriptor.For).ToList()
        };

        model.GrantsAdminScopes.Should().Be(grantsAdmin);
        model.RequiresFreshApproval.Should().Be(warns);
    }
}
