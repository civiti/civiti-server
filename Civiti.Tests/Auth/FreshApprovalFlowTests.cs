using System.Collections.Immutable;
using System.Security.Claims;
using System.Text.Json;
using Civiti.Auth.Authentication;
using Civiti.Auth.Endpoints;
using Civiti.Auth.Pages;
using Civiti.Domain.Entities;
using Civiti.Infrastructure.Data;
using Civiti.Infrastructure.Services.McpAdmin;
using Civiti.Tests.Helpers;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Net.Http.Headers;
using Moq;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;

namespace Civiti.Tests.Auth;

/// <summary>
/// Every authorization code that carries an admin scope must follow a fresh approval of that
/// exact request on /Consent (auth-design.md §9). A remembered McpUserClientPreference row is
/// enough for citizen scopes but never for admin ones; otherwise a forwarded /authorize link,
/// started in someone else's Claude account, would be approved silently for an admin who had
/// approved the admin connector before.
/// </summary>
public sealed class FreshApprovalFlowTests : IDisposable
{
    private const string AdminSub = "admin-sub";
    private const string ClientId = "claude-ai-admin";
    private const string Callback = "https://claude.ai/api/mcp/auth_callback";
    private static readonly string[] AllFour =
        ["civiti.read", "civiti.write", "civiti.admin.read", "civiti.admin.write"];

    private readonly TestDbContextFactory _db = new();
    private readonly IDataProtectionProvider _dataProtection = new EphemeralDataProtectionProvider();
    private readonly ConsentContextProtector _consentProtector;
    private readonly FreshApprovalProtector _approvalProtector;
    private readonly AdminScopeFilter _filter;
    private readonly Mock<IOpenIddictApplicationManager> _manager = new();

    public FreshApprovalFlowTests()
    {
        _consentProtector = new ConsentContextProtector(_dataProtection);
        _approvalProtector = new FreshApprovalProtector(_dataProtection);

        // claude-ai-admin is flagged for admin scopes; claude-ai and the DCR client aren't.
        var manager = _manager;
        manager.Setup(m => m.FindByClientIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string id, CancellationToken _) => new ValueTask<object?>(id));
        manager.Setup(m => m.GetPropertiesAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Returns((object app, CancellationToken _) => new ValueTask<ImmutableDictionary<string, JsonElement>>(
                ImmutableDictionary<string, JsonElement>.Empty.Add(
                    "civiti.allows_admin_scopes",
                    JsonDocument.Parse((string)app == ClientId ? "true" : "false").RootElement)));
        _filter = new AdminScopeFilter(manager.Object, NullLogger<AdminScopeFilter>.Instance);
    }

    public void Dispose() => _db.Dispose();

    // ── Harness ───────────────────────────────────────────────────────────────────────

    private static ClaimsPrincipal SessionUser(string role = "admin") => new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.NameIdentifier, AdminSub),
        new Claim(ClaimTypes.Role, role),
    ], AuthEndpointConstants.CookieScheme));

    private const string DcrClientId = "dcr-registered-client";

    private static OpenIddictRequest Request(string state, string challenge, string scope, string clientId = ClientId) => new()
    {
        ClientId = clientId,
        RedirectUri = Callback,
        ResponseType = "code",
        State = state,
        CodeChallenge = challenge,
        CodeChallengeMethod = "S256",
        Scope = scope
    };

    private static HttpContext AuthorizeContext(OpenIddictRequest request, string? cookieHeader, string role = "admin", string path = "/authorize")
    {
        var ticket = new AuthenticationTicket(SessionUser(role), AuthEndpointConstants.CookieScheme);
        var auth = new Mock<IAuthenticationService>();
        auth.Setup(a => a.AuthenticateAsync(It.IsAny<HttpContext>(), AuthEndpointConstants.CookieScheme))
            .ReturnsAsync(AuthenticateResult.Success(ticket));

        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton(auth.Object).BuildServiceProvider()
        };
        context.Request.Path = path;
        context.Request.QueryString = new QueryString($"?client_id={request.ClientId}&state={request.State}");
        if (cookieHeader is not null)
        {
            context.Request.Headers.Cookie = cookieHeader;
        }
        context.Features.Set(new OpenIddictServerAspNetCoreFeature
        {
            Transaction = new OpenIddictServerTransaction { Request = request }
        });
        return context;
    }

    private async Task<(IResult Result, HttpContext Context)> AuthorizeAsync(
        OpenIddictRequest request, string? cookieHeader = null, string role = "admin", string path = "/authorize")
    {
        var context = AuthorizeContext(request, cookieHeader, role, path);
        await using var db = _db.CreateContext();
        var result = await AuthorizeEndpoint.HandleAsync(
            context, _filter, _consentProtector, _approvalProtector, db, new McpAdminAccessReader(db),
            NullLoggerFactory.Instance, CancellationToken.None);
        return (result, context);
    }

    /// <summary>The consent page model, wired like Civiti.Auth wires it, over <paramref name="db"/>.</summary>
    private ConsentModel Consent(HttpContext context, CivitiDbContext db, string? nonce = null) =>
        new(_manager.Object, _filter, _consentProtector, _approvalProtector, db, new McpAdminAccessReader(db),
            NullLogger<ConsentModel>.Instance)
        {
            PageContext = new PageContext { HttpContext = context },
            Nonce = nonce
        };

    /// <summary>A request to /Consent from the signed-in admin, carrying <paramref name="consentCookie"/>.</summary>
    private static HttpContext ConsentRequest(string consentCookie)
    {
        var context = new DefaultHttpContext
        {
            User = SessionUser(),
            // Deny signs the user out of the cookie session.
            RequestServices = new ServiceCollection()
                .AddSingleton(new Mock<IAuthenticationService>().Object)
                .BuildServiceProvider()
        };
        context.Request.Headers.Cookie = consentCookie;
        return context;
    }

    private ConsentContext ReadConsentCookie(string consentCookie) =>
        _consentProtector.Unprotect(Uri.UnescapeDataString(consentCookie.Split('=', 2)[1]))!;

    /// <summary>
    /// Gives the admin a Civiti profile and sets their MCP admin access: on, off, or no row at
    /// all (null). Admin codes are issued only while it is on.
    /// </summary>
    private async Task SetAdminAccessAsync(bool? enabled)
    {
        await using var db = _db.CreateContext();
        var profile = await db.UserProfiles.FirstOrDefaultAsync(u => u.SupabaseUserId == AdminSub);
        if (profile is null)
        {
            profile = TestDataBuilder.CreateUser(supabaseUserId: AdminSub);
            db.UserProfiles.Add(profile);
        }

        var row = await db.McpAdminAccess.FirstOrDefaultAsync(a => a.UserProfileId == profile.Id);
        if (enabled is null)
        {
            if (row is not null) db.McpAdminAccess.Remove(row);
        }
        else if (row is null)
        {
            db.McpAdminAccess.Add(new McpAdminAccess { UserProfileId = profile.Id, Enabled = enabled.Value, UpdatedAt = DateTime.UtcNow });
        }
        else
        {
            row.Enabled = enabled.Value;
        }

        await db.SaveChangesAsync();
    }

    /// <summary>The Set-Cookie value (name=value) for <paramref name="name"/>, or null.</summary>
    private static string? SetCookie(HttpContext context, string name) =>
        SetCookieHeaderValue.ParseList(context.Response.Headers.SetCookie.Select(v => v!).ToList())
            .Where(c => c.Name == name && !string.IsNullOrEmpty(c.Value.Value))
            .Select(c => $"{c.Name}={c.Value}")
            .LastOrDefault();

    private static bool DeletesCookie(HttpContext context, string name) =>
        SetCookieHeaderValue.ParseList(context.Response.Headers.SetCookie.Select(v => v!).ToList())
            .Any(c => c.Name == name && string.IsNullOrEmpty(c.Value.Value) && c.Expires < DateTimeOffset.UtcNow);

    /// <summary>Approves the consent context in <paramref name="consentCookie"/>, as the Approve button does.</summary>
    private async Task<HttpContext> ApproveAsync(string consentCookie)
    {
        var context = ConsentRequest(consentCookie);
        var ctx = ReadConsentCookie(consentCookie);

        await using var db = _db.CreateContext();
        var model = Consent(context, db, ctx.Nonce);

        var result = await model.OnPostAsync(CancellationToken.None);
        result.Should().BeOfType<LocalRedirectResult>().Which.Url.Should().Be(ctx.AuthorizeUrl);
        return context;
    }

    private Task RememberConsentAsync(params string[] scopes) => RememberConsentForAsync(ClientId, scopes);

    private async Task RememberConsentForAsync(string clientId, params string[] scopes)
    {
        await using var db = _db.CreateContext();
        db.McpUserClientPreferences.Add(new McpUserClientPreference
        {
            Id = Guid.NewGuid(),
            SupabaseUserId = AdminSub,
            ClientId = clientId,
            ScopesGranted = scopes.ToList(),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private static void ShouldGoToConsent(IResult result) =>
        result.Should().BeOfType<RedirectHttpResult>().Which.Url.Should().Be(AuthEndpointConstants.ConsentPath);

    private static void ShouldIssueCode(IResult result, params string[] scopes) =>
        result.Should().BeOfType<SignInHttpResult>().Which.Principal.GetScopes().Should().BeEquivalentTo(scopes);

    // ── Tests ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task RememberedConsent_NeverCoversAnAdminScope()
    {
        // The reported attack: the admin approved the admin connector before, then opens a
        // link someone else started. It must land on /Consent, not issue a code.
        await RememberConsentAsync(AllFour);

        var (result, _) = await AuthorizeAsync(Request("attacker-state", "attacker-challenge", string.Join(' ', AllFour)));

        ShouldGoToConsent(result);
    }

    [Fact]
    public async Task RememberedConsent_StillCoversCitizenScopes_OnADcrClient()
    {
        await RememberConsentForAsync(DcrClientId, "civiti.read", "civiti.write");

        var (result, _) = await AuthorizeAsync(Request("s", "c", "civiti.read civiti.write", DcrClientId));

        ShouldIssueCode(result, "civiti.read", "civiti.write");
    }

    [Theory]
    [InlineData("claude-ai-admin")]
    [InlineData("claude-ai")]
    public async Task RememberedConsent_NeverCoversASharedRelayClient_EvenForCitizenScopes(string clientId)
    {
        // A forwarded claude-ai-admin link with the admin scopes taken out must still show the
        // page: its code goes to whoever started the flow, citizen access included.
        await RememberConsentForAsync(clientId, AllFour);

        var (result, _) = await AuthorizeAsync(Request("attacker-state", "attacker-challenge", "civiti.read civiti.write", clientId));

        ShouldGoToConsent(result);
    }

    [Fact]
    public async Task ApprovingCitizenScopesOnASharedRelayClient_IssuesTheCodeForThatRequestOnly()
    {
        var request = Request("s", "c", "civiti.read civiti.write");
        var (first, firstContext) = await AuthorizeAsync(request);
        ShouldGoToConsent(first);

        var approval = SetCookie(await ApproveAsync(SetCookie(firstContext, AuthEndpointConstants.ConsentContextCookie)!),
            AuthEndpointConstants.FreshApprovalCookie);
        approval.Should().NotBeNull();

        ShouldIssueCode((await AuthorizeAsync(request, approval)).Result, "civiti.read", "civiti.write");
        ShouldGoToConsent((await AuthorizeAsync(Request("other", "other", "civiti.read civiti.write"))).Result);
    }

    [Fact]
    public async Task ApprovingOnConsent_IssuesTheAdminCode_ForThatRequestOnly_AndOnlyOnce()
    {
        await SetAdminAccessAsync(true);
        var request = Request("admin-state", "admin-challenge", string.Join(' ', AllFour));

        // 1. /authorize → /Consent, with the consent context cookie.
        var (first, firstContext) = await AuthorizeAsync(request);
        ShouldGoToConsent(first);
        var consentCookie = SetCookie(firstContext, AuthEndpointConstants.ConsentContextCookie);
        consentCookie.Should().NotBeNull();

        // 2. Approve → the one-time admin approval cookie, scoped to /authorize.
        var approveContext = await ApproveAsync(consentCookie!);
        var approval = SetCookie(approveContext, AuthEndpointConstants.FreshApprovalCookie);
        approval.Should().NotBeNull();
        approveContext.Response.Headers.SetCookie.ToString().Should().Contain("path=/authorize")
            .And.Contain("httponly").And.Contain("samesite=lax");

        // 3. Back at /authorize with it → the code, admin scopes included; the cookie is consumed.
        var (second, secondContext) = await AuthorizeAsync(request, approval);
        ShouldIssueCode(second, AllFour);
        DeletesCookie(secondContext, AuthEndpointConstants.FreshApprovalCookie).Should().BeTrue();

        // 4. Replaying the same cookie (a browser that ignored the delete) gets nothing more:
        //    the preference row stored on Approve doesn't count for admin scopes.
        //    (The single-use guarantee itself rests on the delete; this checks nothing else
        //    re-approves the request.)
        var (third, _) = await AuthorizeAsync(request);
        ShouldGoToConsent(third);
    }

    [Theory]
    [InlineData("other-state", "admin-challenge")]   // another flow's state
    [InlineData("admin-state", "other-challenge")]   // another flow's PKCE challenge
    public async Task AnApproval_DoesNotCoverADifferentRequest(string state, string challenge)
    {
        await SetAdminAccessAsync(true);
        var approved = Request("admin-state", "admin-challenge", string.Join(' ', AllFour));
        var (first, firstContext) = await AuthorizeAsync(approved);
        ShouldGoToConsent(first);
        var approval = SetCookie(await ApproveAsync(SetCookie(firstContext, AuthEndpointConstants.ConsentContextCookie)!),
            AuthEndpointConstants.FreshApprovalCookie);

        var (result, context) = await AuthorizeAsync(Request(state, challenge, string.Join(' ', AllFour)), approval);

        ShouldGoToConsent(result);
        DeletesCookie(context, AuthEndpointConstants.FreshApprovalCookie).Should().BeTrue();
    }

    [Fact]
    public async Task AnApproval_DoesNotCoverAnotherUser()
    {
        var request = Request("admin-state", "admin-challenge", string.Join(' ', AllFour));
        var cookie = $"{AuthEndpointConstants.FreshApprovalCookie}=" + Uri.EscapeDataString(_approvalProtector.Protect(
            new FreshApproval("someone-else", ClientId, Callback, "admin-state", "admin-challenge", AllFour,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds())));

        var (result, _) = await AuthorizeAsync(request, cookie);

        ShouldGoToConsent(result);
    }

    [Fact]
    public async Task AnExpiredApproval_IsRejected()
    {
        var request = Request("admin-state", "admin-challenge", string.Join(' ', AllFour));
        var stale = DateTimeOffset.UtcNow.Add(-FreshApprovalProtector.MaxAge).AddSeconds(-30).ToUnixTimeSeconds();
        var cookie = $"{AuthEndpointConstants.FreshApprovalCookie}=" + Uri.EscapeDataString(_approvalProtector.Protect(
            new FreshApproval(AdminSub, ClientId, Callback, "admin-state", "admin-challenge", AllFour, stale)));

        var (result, _) = await AuthorizeAsync(request, cookie);

        ShouldGoToConsent(result);
    }

    [Fact]
    public async Task ATamperedApproval_IsRejected()
    {
        var request = Request("admin-state", "admin-challenge", string.Join(' ', AllFour));

        var (result, _) = await AuthorizeAsync(request, $"{AuthEndpointConstants.FreshApprovalCookie}=not-a-protected-payload");

        ShouldGoToConsent(result);
    }

    [Fact]
    public async Task ApprovingCitizenScopesOnADcrClient_SetsNoFreshApproval()
    {
        var (first, firstContext) = await AuthorizeAsync(Request("s", "c", "civiti.read civiti.write", DcrClientId));
        ShouldGoToConsent(first);

        var approveContext = await ApproveAsync(SetCookie(firstContext, AuthEndpointConstants.ConsentContextCookie)!);

        SetCookie(approveContext, AuthEndpointConstants.FreshApprovalCookie).Should().BeNull();
    }

    [Fact]
    public async Task ANonAdmin_IsNeverAskedForAdminScopes()
    {
        // AdminScopeFilter strips them first, so the remembered citizen consent applies.
        await RememberConsentForAsync(DcrClientId, "civiti.read", "civiti.write");

        var (result, _) = await AuthorizeAsync(Request("s", "c", string.Join(' ', AllFour), DcrClientId), role: "user");

        ShouldIssueCode(result, "civiti.read", "civiti.write");
    }

    [Theory]
    [InlineData("\tciviti.admin.read")]
    [InlineData("civiti.admin.read\u00a0")]
    [InlineData("\u3000civiti.admin.write")]
    [InlineData("CIVITI.ADMIN.READ")]
    [InlineData("civiti.admin.*")]
    public async Task ASmuggledAdminScope_IsDroppedBeforeAnyGate(string smuggled)
    {
        // OpenIddict splits scopes on spaces only, so "\tciviti.admin.read" arrives as one name.
        // It must not reach the token, where a trimming reader would take it for an admin scope.
        await RememberConsentForAsync(DcrClientId, "civiti.read", "civiti.write", smuggled);

        var (result, _) = await AuthorizeAsync(Request("s", "c", $"civiti.read civiti.write {smuggled}", DcrClientId));

        ShouldIssueCode(result, "civiti.read", "civiti.write");
    }

    [Fact]
    public async Task ASmuggledAdminScope_OnTheAdminClient_StillGetsTheAdminConsentPage()
    {
        var request = Request("s", "c", "civiti.read civiti.write \tciviti.admin.read civiti.admin.write");

        var (first, firstContext) = await AuthorizeAsync(request);
        ShouldGoToConsent(first);

        var ctx = _consentProtector.Unprotect(Uri.UnescapeDataString(
            SetCookie(firstContext, AuthEndpointConstants.ConsentContextCookie)!.Split('=', 2)[1]))!;
        ctx.AllowedScopes.Should().BeEquivalentTo("civiti.read", "civiti.write", "civiti.admin.write");
    }

    [Fact]
    public async Task TheConsentPage_SaysWhichAdminScopesCannotBeGranted()
    {
        // An admin who added /mcp/admin without the claude-ai-admin client id: claude.ai
        // registered itself, asked for all four scopes, and /authorize stripped the admin ones.
        var (first, firstContext) = await AuthorizeAsync(Request("s", "c", string.Join(' ', AllFour), DcrClientId));
        ShouldGoToConsent(first);

        var context = ConsentRequest(SetCookie(firstContext, AuthEndpointConstants.ConsentContextCookie)!);
        await using var db = _db.CreateContext();
        var model = Consent(context, db);

        (await model.OnGetAsync(CancellationToken.None)).Should().BeOfType<PageResult>();

        model.Scopes.Select(s => s.Name).Should().BeEquivalentTo("civiti.read", "civiti.write");
        model.StrippedScopes.Should().BeEquivalentTo("civiti.admin.read", "civiti.admin.write");
        model.GrantsAdminScopes.Should().BeFalse();
    }

    [Fact]
    public async Task AMixedCaseAuthorizePath_ReturnsToTheLowercasePathTheApprovalCookieIsScopedTo()
    {
        var request = Request("s", "c", string.Join(' ', AllFour));

        var (first, firstContext) = await AuthorizeAsync(request, path: "/Authorize");
        ShouldGoToConsent(first);

        var ctx = _consentProtector.Unprotect(Uri.UnescapeDataString(
            SetCookie(firstContext, AuthEndpointConstants.ConsentContextCookie)!.Split('=', 2)[1]))!;
        ctx.AuthorizeUrl.Should().StartWith(AuthEndpointConstants.AuthorizePath + "?");
    }

    // ── MCP admin access switched off ─────────────────────────────────────────────────
    //
    // A forwarded admin-connector link approved while access is off, followed by switching it on,
    // must not leave a working admin grant (auth-design.md §9). /authorize refuses the code; the
    // consent page explains why and stays blocked for that request.

    /// <summary>A FreshApproval for this admin and this request, as Approve would have set it.</summary>
    private string ForgedApproval(string state, string challenge, params string[] scopes) =>
        $"{AuthEndpointConstants.FreshApprovalCookie}=" + Uri.EscapeDataString(_approvalProtector.Protect(
            new FreshApproval(AdminSub, ClientId, Callback, state, challenge, scopes, DateTimeOffset.UtcNow.ToUnixTimeSeconds())));

    private async Task<string> ConsentCookieForAsync(OpenIddictRequest request)
    {
        var (result, context) = await AuthorizeAsync(request);
        ShouldGoToConsent(result);
        return SetCookie(context, AuthEndpointConstants.ConsentContextCookie)!;
    }

    private async Task<(ConsentModel Model, IActionResult Result, HttpContext Context)> GetConsentAsync(string consentCookie)
    {
        var context = ConsentRequest(consentCookie);
        await using var db = _db.CreateContext();
        var model = Consent(context, db);
        var result = await model.OnGetAsync(CancellationToken.None);
        return (model, result, context);
    }

    private async Task<(IActionResult Result, HttpContext Context)> PostConsentAsync(string consentCookie, bool deny = false)
    {
        var context = ConsentRequest(consentCookie);
        await using var db = _db.CreateContext();
        var model = Consent(context, db, ReadConsentCookie(consentCookie).Nonce);
        var result = deny
            ? await model.OnPostDenyAsync(CancellationToken.None)
            : await model.OnPostAsync(CancellationToken.None);
        return (result, context);
    }

    private async Task<int> StoredPreferencesAsync()
    {
        await using var db = _db.CreateContext();
        return await db.McpUserClientPreferences.CountAsync();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task Authorize_RefusesAnAdminCode_WhileAccessIsOff_EvenWithAFreshApproval(bool? access)
    {
        // Approved while access was on, then switched off before the redirect back: the last
        // check before SignIn is what stops it.
        await SetAdminAccessAsync(access);
        var request = Request("admin-state", "admin-challenge", string.Join(' ', AllFour));

        var (result, context) = await AuthorizeAsync(request, ForgedApproval("admin-state", "admin-challenge", AllFour));

        var forbid = result.Should().BeOfType<ForbidHttpResult>().Subject;
        forbid.AuthenticationSchemes.Should().Equal(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        forbid.Properties!.Items[OpenIddictServerAspNetCoreConstants.Properties.Error].Should().Be(OpenIddictConstants.Errors.AccessDenied);
        forbid.Properties.Items[OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription]
            .Should().Be("MCP admin access is switched off for this account.");
        DeletesCookie(context, AuthEndpointConstants.FreshApprovalCookie).Should().BeTrue();
    }

    [Fact]
    public async Task Authorize_IssuesTheAdminCode_WhileAccessIsOn()
    {
        await SetAdminAccessAsync(true);
        var request = Request("admin-state", "admin-challenge", string.Join(' ', AllFour));

        var (result, _) = await AuthorizeAsync(request, ForgedApproval("admin-state", "admin-challenge", AllFour));

        ShouldIssueCode(result, AllFour);
    }

    [Fact]
    public async Task Authorize_IssuesCitizenCodes_WhileAccessIsOff()
    {
        await SetAdminAccessAsync(false);
        var request = Request("s", "c", "civiti.read civiti.write");

        var (result, _) = await AuthorizeAsync(request, ForgedApproval("s", "c", "civiti.read", "civiti.write"));

        ShouldIssueCode(result, "civiti.read", "civiti.write");
    }

    [Fact]
    public async Task Consent_ShowsTheNormalPage_WhileAccessIsOn()
    {
        await SetAdminAccessAsync(true);
        var cookie = await ConsentCookieForAsync(Request("s", "c", string.Join(' ', AllFour)));

        var (model, result, _) = await GetConsentAsync(cookie);

        result.Should().BeOfType<PageResult>();
        model.AdminAccessBlocked.Should().BeFalse();
        model.Scopes.Select(s => s.Name).Should().BeEquivalentTo(AllFour);
        model.GrantsAdminScopes.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task Consent_IsBlocked_WhileAccessIsOff_AndMarksTheContext(bool? access)
    {
        await SetAdminAccessAsync(access);
        var cookie = await ConsentCookieForAsync(Request("s", "c", string.Join(' ', AllFour)));
        var before = ReadConsentCookie(cookie);

        var (model, result, context) = await GetConsentAsync(cookie);

        result.Should().BeOfType<PageResult>();
        model.AdminAccessBlocked.Should().BeTrue();
        model.Scopes.Should().BeEmpty("the blocked page lists no permissions");
        model.Nonce.Should().Be(before.Nonce);

        var rewritten = SetCookie(context, AuthEndpointConstants.ConsentContextCookie);
        rewritten.Should().NotBeNull();
        ReadConsentCookie(rewritten!).Should().BeEquivalentTo(before with { AdminAccessBlocked = true },
            "only the flag changes: same request, same nonce, same mint time");
        context.Response.Headers.SetCookie.ToString().Should().Contain("path=/Consent")
            .And.Contain("httponly").And.Contain("samesite=lax");
    }

    [Fact]
    public async Task Consent_ApproveWhileAccessIsOff_StoresNothingAndIssuesNothing()
    {
        await SetAdminAccessAsync(false);
        var request = Request("s", "c", string.Join(' ', AllFour));
        var cookie = await ConsentCookieForAsync(request);

        // Approve posted straight away, without the GET that would have shown the block.
        var (result, context) = await PostConsentAsync(cookie);

        result.Should().BeOfType<RedirectToPageResult>();
        (await StoredPreferencesAsync()).Should().Be(0);
        SetCookie(context, AuthEndpointConstants.FreshApprovalCookie).Should().BeNull();
        DeletesCookie(context, AuthEndpointConstants.ConsentContextCookie).Should().BeFalse("Deny still needs the context");
        ReadConsentCookie(SetCookie(context, AuthEndpointConstants.ConsentContextCookie)!).AdminAccessBlocked.Should().BeTrue();
        ShouldGoToConsent((await AuthorizeAsync(request)).Result);
    }

    [Fact]
    public async Task Consent_StaysBlockedForThatRequest_AfterAccessIsSwitchedOn()
    {
        await SetAdminAccessAsync(false);
        var request = Request("forwarded-state", "forwarded-challenge", string.Join(' ', AllFour));
        var (_, _, firstGet) = await GetConsentAsync(await ConsentCookieForAsync(request));
        var blocked = SetCookie(firstGet, AuthEndpointConstants.ConsentContextCookie)!;

        // The admin switches access on in another tab, then reloads and approves this page.
        await SetAdminAccessAsync(true);

        var (model, _, _) = await GetConsentAsync(blocked);
        model.AdminAccessBlocked.Should().BeTrue();
        model.Scopes.Should().BeEmpty();

        var (approve, approveContext) = await PostConsentAsync(blocked);
        approve.Should().BeOfType<RedirectToPageResult>();
        (await StoredPreferencesAsync()).Should().Be(0);
        SetCookie(approveContext, AuthEndpointConstants.FreshApprovalCookie).Should().BeNull();
        ShouldGoToConsent((await AuthorizeAsync(request)).Result);
    }

    [Fact]
    public async Task Consent_DenyOnTheBlockedPage_ReturnsAccessDeniedToTheClient()
    {
        _manager.Setup(m => m.ValidateRedirectUriAsync(It.IsAny<object>(), Callback, It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<bool>(true));
        await SetAdminAccessAsync(false);
        var (_, _, get) = await GetConsentAsync(await ConsentCookieForAsync(Request("s", "c", string.Join(' ', AllFour))));
        var blocked = SetCookie(get, AuthEndpointConstants.ConsentContextCookie)!;

        var (result, context) = await PostConsentAsync(blocked, deny: true);

        result.Should().BeOfType<RedirectResult>().Which.Url
            .Should().Be($"{Callback}?error=access_denied&error_description=The+user+denied+the+request&state=s");
        DeletesCookie(context, AuthEndpointConstants.ConsentContextCookie).Should().BeTrue();
        (await StoredPreferencesAsync()).Should().Be(0);
    }
}
