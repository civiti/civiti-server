using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using System.Threading.RateLimiting;
using Civiti.Application.Email.Models;
using Civiti.Application.Mcp;
using Civiti.Application.Notifications;
using Civiti.Application.Push.Models;
using Civiti.Application.Services;
using Civiti.Infrastructure.Configuration;
using Civiti.Infrastructure.Data;
using Civiti.Infrastructure.Services;
using Civiti.Infrastructure.Services.AdminNotify;
using Civiti.Infrastructure.Services.Claude;
using Civiti.Infrastructure.Services.Email;
using Civiti.Infrastructure.Services.McpAdmin;
using Civiti.Infrastructure.Services.Moderation;
using Civiti.Infrastructure.Services.NotificationOutbox;
using Civiti.Infrastructure.Services.Supabase;
using Civiti.Mcp.Authorization;
using Civiti.Mcp.Serialization;
using Civiti.Mcp.Tools;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Validation.AspNetCore;
using Serilog;
using static OpenIddict.Validation.OpenIddictValidationEvents;

var builder = WebApplication.CreateBuilder(args);

Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    .WriteTo.Console()
    .CreateLogger();
builder.Host.UseSerilog();

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: true));
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
});

// Database — mirrors Civiti.Api's DATABASE_URL parsing so Railway's URL-format var just works.
// Civiti.Mcp never runs migrations: that is Civiti.Api's job (see Civiti.Mcp/docs/architecture.md §3).
var connectionString = ResolveConnectionString(builder);
builder.Services.AddDbContext<CivitiDbContext>(options =>
    options.UseNpgsql(connectionString, npgsql =>
    {
        npgsql.MigrationsAssembly(typeof(CivitiDbContext).Assembly.GetName().Name);
        npgsql.CommandTimeout(30);
        npgsql.EnableRetryOnFailure(maxRetryCount: 3, maxRetryDelay: TimeSpan.FromSeconds(10), errorCodesToAdd: null);
    })
    .EnableSensitiveDataLogging(builder.Environment.IsDevelopment())
    .EnableDetailedErrors(builder.Environment.IsDevelopment()));

builder.Services.AddMemoryCache();
builder.Services.AddHttpContextAccessor();

// v1c authenticated /mcp endpoint — see Civiti.Mcp/docs/auth-design.md.
//
// CIVITI_AUTH_ISSUER is the canonical issuer URL of the Civiti.Auth deploy this resource
// server trusts (e.g. https://civiti-auth-development.up.railway.app/). OpenIddict.Validation
// fetches /.well-known/openid-configuration from there, then the JWKS, and validates JWT
// access-token signatures statelessly — no DB round-trip, no introspection. The 15-minute
// access-token TTL bounds the revocation lag for citizen reads (acceptable per auth-design
// open-question #2; admin scopes have stronger guarantees via the refresh-time + 5-min
// sweep paths in Civiti.Auth).
//
// CIVITI_MCP_PUBLIC_ORIGIN is the scheme+host this Mcp deploy is publicly reachable on
// (e.g. https://civiti-mcp-development.up.railway.app). Used to build the absolute resource
// URL in the RFC 9728 discovery doc and the resource_metadata WWW-Authenticate parameter —
// never trust Request.Host, mirroring the same defense Civiti.Auth uses with
// CIVITI_AUTH_PUBLIC_ORIGIN.
var authIssuer = ResolveAuthIssuer(builder);
var mcpPublicOrigin = ResolveMcpPublicOrigin(builder);

builder.Services.AddOpenIddict()
    .AddValidation(options =>
    {
        options.SetIssuer(authIssuer);
        options.AddAudiences(McpResourceIdentifiers.Audience);
        options.UseSystemNetHttp();
        options.UseAspNetCore();

        // RFC 9728 §5.3: a Bearer challenge against a Protected Resource SHOULD include a
        // resource_metadata parameter pointing at the discovery doc, so MCP clients can
        // auto-discover the authorization server (issuer, scopes, …) without out-of-band
        // configuration. OpenIddict.Validation.AspNetCore's AttachWwwAuthenticateHeader
        // (order 50_000) serializes whatever sits on transaction.Response into the header,
        // so we run *before* it (order 40_000) and seed the parameters.
        //
        // Each connector points at its own metadata document, and the admin connector also
        // names the scopes to request (MCP 2025-11-25 scope selection: the challenge's scope
        // wins over scopes_supported). See McpProtectedResources.
        options.AddEventHandler<ProcessChallengeContext>(handler =>
            handler.UseInlineHandler(context =>
            {
                var path = context.Transaction.GetHttpRequest()?.Path ?? PathString.Empty;
                context.Response["resource_metadata"] = McpProtectedResources.MetadataUrl(mcpPublicOrigin, path);
                var scope = McpProtectedResources.ChallengeScope(path);
                if (scope is not null)
                {
                    context.Response["scope"] = scope;
                }
                return default;
            })
            .SetOrder(40_000));
    });

builder.Services.AddAuthentication(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
builder.Services.AddAuthorization();

// CORS for Anthropic-hosted Claude clients (Desktop, Code, claude.ai). The "Connect" UX in
// Claude Desktop runs in a claude.ai webview, so every fetch toward the MCP endpoint is
// cross-origin and the browser blocks the preflight before reaching auth. Without this,
// adding the connector fails with "Couldn't reach the MCP server" before the OAuth dance
// even starts.
//
// Origins: claude.ai + claude.com only — both Anthropic-owned. Wildcard subdomains aren't
// in CORS spec so we list bare origins; if a future Claude origin shows up (chat.claude.com,
// app.claude.com, …) add it here.
//
// Exposed headers: WWW-Authenticate so the browser can read it from a 401 to extract the
// resource_metadata parameter per RFC 9728 §5.3 / MCP Auth spec; MCP-Session-Id so future
// stateful transports can round-trip the session id.
const string ClaudeCorsPolicy = "Claude";
builder.Services.AddCors(options =>
{
    options.AddPolicy(ClaudeCorsPolicy, policy => policy
        .WithOrigins("https://claude.ai", "https://claude.com")
        .WithMethods("GET", "POST", "OPTIONS", "DELETE")
        .WithHeaders("Content-Type", "Authorization", "Accept",
                     "MCP-Protocol-Version", "MCP-Session-Id")
        .WithExposedHeaders("WWW-Authenticate", "MCP-Session-Id"));
});

// Channels required by the service graph (NotificationService, AdminNotifier). Delivery runs
// only in Civiti.Api (architecture.md §3), so this host does not send anything itself:
// NotificationOutboxRelay drains all three channels into the NotificationOutboxMessages table,
// and Civiti.Api's NotificationOutboxDispatcherService hands each row to its own senders.
// Without the relay, notifications raised by tool calls (owner edits, status changes) were
// written to channels nobody read and silently lost.
//
// Wait mode, as in Civiti.Api: nothing calls WriteAsync, so it never blocks; it only makes
// TryWrite return false on overflow, which the producers log. DropWrite would report success and
// drop the message. Capacities match Civiti.Api's, so a long relay stall (database down) buffers
// as much here as a stalled sender does there.
var emailChannel = Channel.CreateBounded<EmailNotification>(
    new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.Wait });
builder.Services.AddSingleton(emailChannel.Reader);
builder.Services.AddSingleton(emailChannel.Writer);

var pushChannel = Channel.CreateBounded<PushNotificationMessage>(
    new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.Wait });
builder.Services.AddSingleton(pushChannel.Reader);
builder.Services.AddSingleton(pushChannel.Writer);

var adminNotifyChannel = Channel.CreateBounded<AdminNotifyRequest>(
    new BoundedChannelOptions(1_000) { FullMode = BoundedChannelFullMode.Wait });
builder.Services.AddSingleton(adminNotifyChannel.Reader);
builder.Services.AddSingleton(adminNotifyChannel.Writer);
builder.Services.AddHostedService<NotificationOutboxRelay>();

// Config singletons the service graph needs. This host sends no mail itself (no API key here),
// but the emails it renders are delivered by Civiti.Api through the outbox, so the links in them
// must point where Civiti.Api's own emails point: same variables, same order, same default.
builder.Services.AddSingleton(new ResendConfiguration
{
    ApiKey = string.Empty,
    FromEmail = "Civiti <noreply@civiti.ro>",
    FrontendBaseUrl = Environment.GetEnvironmentVariable("RESEND_FRONTEND_BASE_URL")
        ?? builder.Configuration["Resend:FrontendBaseUrl"]
        ?? Environment.GetEnvironmentVariable("POSTER_FRONTEND_BASE_URL")
        ?? builder.Configuration["Poster:FrontendBaseUrl"]
        ?? "https://civiti.ro",
    DebounceMinutes = 5
});
// Enabled: this host always produces admin announcements (an issue created or edited through a
// tool). Whether they are sent is Civiti.Api's decision, made by its own ADMIN_NOTIFY_ENABLED,
// exactly as for announcements it raises itself: its outbox dispatcher drops them when it is off.
builder.Services.AddSingleton(new AdminNotifyConfiguration
{
    Enabled = true,
    ChannelCapacity = 1_000,
    AdminListCacheSeconds = 60,
    MaxSupabaseRetries = 3,
    SupabaseTimeoutSeconds = 10,
    SupabasePageSize = 200,
    MaxSupabasePages = 50
});

// Supabase config + transport. Mcp's PR 2 citizen read tools call IUserService methods that
// don't actually hit Supabase (GetUserProfileAsync / GetUserGamificationAsync / GetUserIdAsync
// are pure Postgres lookups), but UserService's ctor requires ISupabaseService unconditionally
// so the DI graph has to satisfy it. Reuse the same env-var contract Civiti.Auth uses so a
// shared deploy can carry one set of values; ServiceRoleKey is optional here because none of
// the tool methods need admin-API access — leave it empty if unset.
var supabaseUrl = Environment.GetEnvironmentVariable("SUPABASE_URL")
    ?? builder.Configuration["Supabase:Url"]
    ?? throw new InvalidOperationException(
        "SUPABASE_URL env var (or Supabase:Url config) is required for v1c citizen read tools.");
var supabasePublishableKey = Environment.GetEnvironmentVariable("SUPABASE_PUBLISHABLE_KEY")
    ?? Environment.GetEnvironmentVariable("SUPABASE_ANON_KEY")
    ?? builder.Configuration["Supabase:PublishableKey"]
    ?? throw new InvalidOperationException(
        "SUPABASE_PUBLISHABLE_KEY env var (or Supabase:PublishableKey config) is required for v1c citizen read tools.");
builder.Services.AddSingleton(new SupabaseConfiguration
{
    Url = supabaseUrl,
    PublishableKey = supabasePublishableKey,
    ServiceRoleKey = Environment.GetEnvironmentVariable("SUPABASE_SERVICE_KEY")
        ?? builder.Configuration["Supabase:ServiceRoleKey"]
        ?? string.Empty
});
builder.Services.AddHttpClient();

// OpenAI moderation config — used by CommentService for the v1c PR 3 add_comment tool, and
// by IssueService / UserService for the citizen-write surface added in PR #141.
// Fail-closed at startup outside Development when the key is missing; runtime fail-open on
// transient timeouts/exceptions is intentional in OpenAIModerationService (outages shouldn't
// block legitimate users), but missing-config-in-prod is a deployment mistake we want
// surfaced before the service starts handling traffic. Resolves the LOW finding from
// docs/security/mcp-prompt-injection-review-2026-05-05.md.
var openAIConfig = new OpenAIConfiguration
{
    ApiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY")
        ?? builder.Configuration["OpenAI:ApiKey"]
        ?? string.Empty,
    ModerationModel = Environment.GetEnvironmentVariable("OPENAI_MODERATION_MODEL")
        ?? builder.Configuration["OpenAI:ModerationModel"]
        ?? OpenAIConfiguration.DefaultModerationModel,
    TimeoutSeconds = int.TryParse(
        Environment.GetEnvironmentVariable("OPENAI_TIMEOUT_SECONDS")
            ?? builder.Configuration["OpenAI:TimeoutSeconds"], out var t)
        ? t : OpenAIConfiguration.DefaultTimeoutSeconds
};
builder.Services.AddSingleton(openAIConfig);
if (!openAIConfig.IsConfigured)
{
    if (builder.Environment.IsDevelopment())
    {
        Log.Warning(
            "OPENAI_API_KEY not configured on Civiti.Mcp — moderation will be skipped (Development). " +
            "Set the env var to enable moderation locally.");
    }
    else
    {
        throw new InvalidOperationException(
            $"OPENAI_API_KEY (or OpenAI:ApiKey config) is required when ASPNETCORE_ENVIRONMENT is "
            + $"'{builder.Environment.EnvironmentName}'. Set the env var or run with "
            + "ASPNETCORE_ENVIRONMENT=Development to skip moderation locally.");
    }
}

// Claude AI — powers the generate_petition_body tool. Same registration as Civiti.Api, so both
// services always call the same model (fixed in ClaudeConfiguration.Model). Runtime fail-open:
// ClaudeEnhancementService short-circuits on ClaudeConfiguration.IsConfigured and returns a
// deterministic, still-compliant petition body when the key is absent, so a missing key degrades
// gracefully rather than failing the tool.
var claudeConfig = builder.Services.AddClaudeEnhancement(builder.Configuration);
if (claudeConfig.IsConfigured)
{
    Log.Information("Claude AI configured with model: {Model} (effort {Effort})", ClaudeConfiguration.Model, ClaudeConfiguration.Effort);
}
else
{
    Log.Warning("Claude API key is not configured. generate_petition_body will return the deterministic template.");
}

if (claudeConfig.IgnoredModelOverride is not null)
{
    Log.Warning(
        "CLAUDE_MODEL / Claude:Model is set to {IgnoredModel} but is ignored; the model is fixed in code ({Model}). Delete the setting.",
        claudeConfig.IgnoredModelOverride, ClaudeConfiguration.Model);
}

// Service graph — the subset IIssueService / IAuthorityService / IGamificationService transitively need.
builder.Services.AddSingleton<IEmailTemplateService, EmailTemplateService>();
builder.Services.AddScoped<IActivityService, ActivityService>();
builder.Services.AddScoped<INotificationService, NotificationService>();
builder.Services.AddScoped<IGamificationService, GamificationService>();
builder.Services.AddSingleton<IAdminNotifier, AdminNotifier>();
builder.Services.AddScoped<IIssueService, IssueService>();
builder.Services.AddScoped<IAuthorityService, AuthorityService>();
// v1c PR 2 — citizen read tool dependencies.
builder.Services.AddScoped<ISupabaseService, SupabaseService>();
builder.Services.AddScoped<IUserService, UserService>();
builder.Services.AddScoped<IBlockService, BlockService>();
builder.Services.AddScoped<IMcpCitizenContext, McpCitizenContext>();
// v1c PR 3 — citizen write tool dependencies.
builder.Services.AddScoped<IContentModerationService, OpenAIModerationService>();
builder.Services.AddScoped<ICommentService, CommentService>();
builder.Services.AddScoped<IReportService, ReportService>();
// §3 admin tools. IMcpAdminContext is the only admin gate (auth-design.md §9); it reads the
// per-admin opt-in through IMcpAdminAccessReader on every call. Civiti.Mcp never writes the
// opt-in: Civiti.Api's admin endpoint does.
builder.Services.AddScoped<IMcpAdminAccessReader, McpAdminAccessReader>();
builder.Services.AddScoped<IMcpAdminContext, McpAdminContext>();
builder.Services.AddScoped<IAdminService, AdminService>();
builder.Services.AddScoped<IMcpPendingAdminActionService, McpPendingAdminActionService>();
builder.Services.AddSingleton<AdminWriteRateLimits>();

// Rate limiting per tool-inventory.md §1 `read.public` class: 30 requests / min per source IP.
// Defense-in-depth on top of the service-layer per-IP cooldowns — an attacker still has to pay
// the request cost of every spoofed header rotation, and legitimate bursts get a clean 429 with
// Retry-After instead of silent degradation.
const string McpPublicRateLimitPolicy = "mcp-public";
builder.Services.AddRateLimiter(rateLimiter =>
{
    rateLimiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    rateLimiter.AddPolicy(McpPublicRateLimitPolicy, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
});

// MCP server with the six §1 public tools (see Civiti.Mcp/docs/tool-inventory.md).
// Stateless transport: the public endpoint has no session, no client state; every request
// carries all the context the handler needs.
//
// The shared serializer options layer an [Untrusted]-attribute-driven property modifier
// over McpJsonUtilities.DefaultOptions. Tool result DTOs whose string properties carry
// [Untrusted] are emitted as a quarantine envelope (value/untrusted/source) instead of a
// bare string — see UntrustedStringConverter and the 2026-05-05 prompt-injection review
// for the threat model. Each WithTools<T>(options) call below uses these options; the
// REST API serialization is configured separately via ConfigureHttpJsonOptions and is
// unaffected.
var mcpSerializerOptions = UntrustedAwareSerializerOptions.Build();
builder.Services.AddMcpServer()
    .WithHttpTransport(o => o.Stateless = true)
    // Hides admin tools from tools/list for tokens without an admin scope. Visibility only:
    // calls are decided by IMcpAdminContext inside each tool.
    .WithRequestFilters(filters => filters.AddListToolsFilter(McpAdminToolVisibility.Filter))
    .WithTools<PublicIssueTools>(mcpSerializerOptions)
    .WithTools<PublicAuthorityTools>(mcpSerializerOptions)
    .WithTools<PublicGamificationTools>(mcpSerializerOptions)
    .WithTools<PublicStaticDataTools>(mcpSerializerOptions)
    // Connection check — on every mount. On the public mount it returns {authenticated: false};
    // signed in, the token's Civiti scopes and, only for an admin-scoped token, whether the admin
    // tools are available and why not. No account identifiers (#116).
    .WithTools<WhoAmITools>(mcpSerializerOptions)
    // §2.1 citizen read tools — see Civiti.Mcp/docs/tool-inventory.md §2.1. Each tool calls
    // IMcpCitizenContext.RequireCitizenReadAsync (or ResolveCitizenAsync for tools needing the
    // internal Guid) before doing any work; that helper enforces the civiti.read scope and
    // structured-error contract per §2.3. The tools are registered on the shared MCP server
    // so they're served on both /mcp and /mcp/public — but on /mcp/public the scope check
    // fails closed and returns {ok: false, reason: "unauthenticated", ...}, so there's no
    // privacy regression.
    .WithTools<MyProfileTools>(mcpSerializerOptions)
    .WithTools<MyGamificationTools>(mcpSerializerOptions)
    .WithTools<MyIssuesTools>(mcpSerializerOptions)
    .WithTools<MyActivityTools>(mcpSerializerOptions)
    .WithTools<MyBlockedUsersTools>(mcpSerializerOptions)
    // §2.2 citizen write tools — see Civiti.Mcp/docs/tool-inventory.md §2.2. Each tool calls
    // IMcpCitizenContext.RequireCitizenWriteAsync first; the helper enforces civiti.write
    // scope and the structured-error contract per §2.3. add_comment specifically catches
    // ContentModerationException (the typed exception CommentService throws on moderation
    // rejection) and surfaces it as {ok: false, reason: "moderation_rejected"}.
    .WithTools<MyIssueWriteTools>(mcpSerializerOptions)
    .WithTools<MyCommentTools>(mcpSerializerOptions)
    .WithTools<MyProfileWriteTools>(mcpSerializerOptions)
    .WithTools<MyReportTools>(mcpSerializerOptions)
    .WithTools<MyBlockTools>(mcpSerializerOptions)
    // §3 admin tools — see Civiti.Mcp/docs/tool-inventory.md §3. Every one calls IMcpAdminContext
    // first, and McpAdminToolVisibility hides them from tokens without an admin scope.
    .WithTools<AdminReadTools>(mcpSerializerOptions)
    .WithTools<AdminWriteTools>(mcpSerializerOptions);

var app = builder.Build();

// Proxy trust — resolve the real client IP from X-Forwarded-For without trusting headers from
// arbitrary upstreams. Verified 2026-04-24 against the live Railway deploy via the PR #91
// diagnostic, including a probe that sent a spoofed `X-Forwarded-For: 1.2.3.4`:
//
//   no spoof: upstream=100.64.0.3  xff="<client>, <railway-lb>"
//   spoofed:  upstream=100.64.0.4  xff="1.2.3.4, <client>, <railway-lb>"
//
// Railway **preserves and appends** — client-supplied XFF entries survive unmodified, then
// Railway's edge adds its own two hops (LB's view of the TCP peer, then the internal hop).
// So the leftmost entry is attacker-controllable; the real client IP is at position
// `len - RailwayAppendedHopCount` from the left, i.e. second from right. Everything left of
// that is attacker-supplied and must be ignored.
//
// We reject headers entirely when the direct socket peer isn't in a trusted range. Any direct
// caller that bypassed Railway's edge lands outside CGNAT, and their spoofed headers have no
// effect. The built-in ForwardedHeadersMiddleware isn't used because its peel algorithm stops
// at the first untrusted IP in the chain, which on Railway is the GCP-backed LB (IP range
// effectively unbounded) — that would give us the LB IP instead of the real client.
const int RailwayAppendedHopCount = 2; // LB hop + internal hop; re-verify if Railway's edge changes.
IPNetwork[] trustedProxyRanges =
[
    IPNetwork.Parse("100.64.0.0/10"), // Railway internal edge (RFC 6598 CGNAT)
    IPNetwork.Parse("127.0.0.0/8"),   // IPv4 loopback (local dev)
    IPNetwork.Parse("::1/128")        // IPv6 loopback
];

app.Use(async (context, next) =>
{
    var upstream = context.Connection.RemoteIpAddress;
    // Kestrel's dual-stack sockets hand loopback addresses to us as ::ffff:127.0.0.1; unwrap
    // before range matching so local dev (where the trusted peer is the kernel itself) still
    // goes through the trust path.
    if (upstream is { IsIPv4MappedToIPv6: true })
    {
        upstream = upstream.MapToIPv4();
    }

    if (upstream is not null && trustedProxyRanges.Any(n => n.Contains(upstream)))
    {
        if (context.Request.Headers.TryGetValue("X-Forwarded-For", out var xffValues) && xffValues.Count > 0)
        {
            // StringValues.ToString() joins multi-header-line values with commas — RFC 7230
            // treats repeated XFF headers as one logical list, so we concatenate before
            // splitting. Parsing only xffValues[0] would miss entries from later header lines
            // and let the hop-count index land on an attacker-controlled entry.
            var entries = xffValues.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (entries.Length >= RailwayAppendedHopCount)
            {
                var clientEntry = entries[entries.Length - RailwayAppendedHopCount];
                if (IPAddress.TryParse(clientEntry, out var clientIp))
                {
                    context.Connection.RemoteIpAddress = clientIp;
                }
            }
        }

        if (context.Request.Headers.TryGetValue("X-Forwarded-Proto", out var xfpValues) && xfpValues.Count > 0)
        {
            // Every Railway hop stamps X-Forwarded-Proto with the scheme it observed, so the
            // rightmost entry (across all header lines) is Railway's authoritative view; anything
            // to its left could be client-supplied and spoofable.
            var protoEntries = xfpValues.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (protoEntries.Length > 0)
            {
                var scheme = protoEntries[^1];
                if (scheme is "http" or "https")
                {
                    context.Request.Scheme = scheme;
                }
            }
        }
    }

    await next(context);
});

// CORS deliberately runs FIRST — before both UseRateLimiter and UseAuthentication. Two
// distinct reasons:
//
// 1. Preflight OPTIONS must short-circuit with 204 before UseAuthentication, otherwise the
//    auth pipeline answers it with 401 + WWW-Authenticate (correct for an OPTIONS that
//    reached the authenticated /mcp endpoint, but the browser then sees no
//    Access-Control-Allow-Origin header and blocks the actual POST).
//
// 2. Placing it before UseRateLimiter keeps preflights out of the rate-limit budget. Claude
//    Desktop's webview issues several OPTIONS in quick succession during the Connect dance
//    (one per OAuth-discovery hop); rate-limiting those would surface a 429 to the user as
//    "Couldn't reach the MCP server" — exactly the failure mode this PR is meant to fix.
//    Preflights are header-only with no business work, so the abuse vector of an unlimited
//    OPTIONS flood is a thin one (no DB hit, no token validation).
app.UseCors(ClaudeCorsPolicy);

app.UseRateLimiter();

app.UseAuthentication();
app.UseAuthorization();

// RFC 9728 Protected-Resource Metadata. Anonymous; rate-limited under the same per-IP policy
// as the public MCP endpoint so a discovery flood can't drown the host. The "resource" value
// is the *protected* endpoint (/mcp), not the metadata URL itself — clients use it to verify
// the discovery doc applies to the resource they were challenged for.
//
// Per RFC 8414 §2 the issuer identifier (and by extension the value advertised in
// authorization_servers per RFC 9728) is a URL with NO trailing slash — that's also what
// Civiti.Auth puts in the JWT `iss` claim. We trim the slash that ResolveAuthIssuer added
// for OpenIddict's discovery-URL concat so a strict client doing string equality between
// `aud` and the discovered AS doesn't reject the match over a stray "/".
//
// Cache-Control: this document changes only on a Civiti.Auth issuer move or a scope
// addition, so a 5-minute cache balances client efficiency against propagation lag if we
// ever do change it.
var authorizationServer = authIssuer.ToString().TrimEnd('/');
app.MapGet(McpProtectedResources.MetadataPath, (HttpContext ctx) =>
{
    ctx.Response.Headers.CacheControl = "public, max-age=300";
    // scopes_supported advertises only the citizen-tier scopes — mirrors the AS-side
    // hiding in Civiti.Auth/Program.cs RegisterScopes() (PR #135). Clients that follow the
    // RFC 9728 flow request what this lists, so advertising the admin scopes here would make
    // every citizen connector ask for them and have them stripped. They are advertised only
    // on the admin connector's own document below.
    return Results.Json(McpProtectedResources.Metadata(mcpPublicOrigin, authorizationServer, adminConnector: false));
})
.AllowAnonymous()
.ExcludeFromDescription()
.RequireRateLimiting(McpPublicRateLimitPolicy);

// The admin connector's metadata (resource = /mcp/admin), at the RFC 9728 path-inserted URL
// its 401 points to. Advertising the admin scopes is safe here: Civiti.Auth grants them only
// to allow-listed clients flagged for admin access, and only to admins (auth-design.md §6).
app.MapGet(McpProtectedResources.AdminMetadataPath, (HttpContext ctx) =>
{
    ctx.Response.Headers.CacheControl = "public, max-age=300";
    return Results.Json(McpProtectedResources.Metadata(mcpPublicOrigin, authorizationServer, adminConnector: true));
})
.AllowAnonymous()
.ExcludeFromDescription()
.RequireRateLimiting(McpPublicRateLimitPolicy);

app.MapGet("/api/health", async (CivitiDbContext ctx, IHostEnvironment env) =>
{
    try
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var connected = await ctx.Database.CanConnectAsync(cts.Token);
        return connected
            ? Results.Ok(new { status = "Healthy", database = "connected" })
            : Results.Json(new { status = "Degraded", database = "disconnected" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (Exception ex)
    {
        // Log the full detail but only surface ex.Message to callers in Development. Npgsql errors
        // routinely include host/port/connection-string fragments that must not leak to the public.
        Log.Warning(ex, "Health check failed");
        object body = env.IsDevelopment()
            ? new { status = "Degraded", database = "disconnected", error = ex.Message }
            : new { status = "Degraded", database = "disconnected" };
        return Results.Json(body, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
})
.ExcludeFromDescription()
.RequireRateLimiting(McpPublicRateLimitPolicy);

app.MapMcp("/mcp/public").RequireRateLimiting(McpPublicRateLimitPolicy);

// Authenticated mount. RequireAuthorization() with no policy name = "any authenticated
// principal"; per-scope policies land in PR 2 alongside the §2.1 user-scoped tools that
// need them. Same per-IP rate-limit policy as the public mount for now; PR 2+ may
// partition by sub for higher per-user ceilings.
app.MapMcp(McpProtectedResources.CitizenPath).RequireAuthorization().RequireRateLimiting(McpPublicRateLimitPolicy);

// The admin connector: the same server and tools, behind the same bearer check. It differs
// only in discovery (its 401 and metadata name the admin scopes), so an admin adds it as a
// second connector with the claude-ai-admin client id. A token without an admin scope works
// here too and simply sees no admin tools.
app.MapMcp(McpProtectedResources.AdminPath).RequireAuthorization().RequireRateLimiting(McpPublicRateLimitPolicy);

var port = Environment.GetEnvironmentVariable("PORT") ?? "8081";
Log.Information(
    "Civiti.Mcp starting on port {Port}; /mcp/public (anonymous), /mcp and /mcp/admin (bearer, issuer={Issuer}, audience={Audience})",
    port, authIssuer, McpResourceIdentifiers.Audience);
await app.RunAsync($"http://0.0.0.0:{port}");
return;

static string ResolveConnectionString(WebApplicationBuilder builder)
{
    var raw = Environment.GetEnvironmentVariable("DATABASE_URL")
        ?? builder.Configuration.GetConnectionString("PostgreSQL")
        ?? throw new InvalidOperationException(
            "DATABASE_URL env var or ConnectionStrings:PostgreSQL must be configured.");

    if (!raw.StartsWith("postgres://") && !raw.StartsWith("postgresql://"))
    {
        return raw;
    }

    var uri = new Uri(raw.Replace("postgres://", "postgresql://"));
    var userInfo = uri.UserInfo.Split(':', 2);
    var username = userInfo[0];
    var password = userInfo.Length > 1 ? userInfo[1] : string.Empty;
    var includeErrorDetail = builder.Environment.IsDevelopment() ? ";Include Error Detail=true" : string.Empty;
    return $"Host={uri.Host};Port={uri.Port};Database={uri.AbsolutePath.TrimStart('/')};Username={username};Password={password};SSL Mode=Require;Timeout=30;Command Timeout=30;Connection Idle Lifetime=300;Maximum Pool Size=50{includeErrorDetail}";
}

static Uri ResolveAuthIssuer(WebApplicationBuilder builder)
{
    var raw = Environment.GetEnvironmentVariable("CIVITI_AUTH_ISSUER")
        ?? builder.Configuration["Auth:Issuer"]
        ?? throw new InvalidOperationException(
            "CIVITI_AUTH_ISSUER env var (or Auth:Issuer config) must be set to the Civiti.Auth deploy URL, e.g. https://civiti-auth-development.up.railway.app/");

    if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
    {
        throw new InvalidOperationException(
            $"CIVITI_AUTH_ISSUER must be an absolute URL with scheme. Got: '{raw}'.");
    }
    if (uri.Scheme is not ("http" or "https"))
    {
        throw new InvalidOperationException(
            $"CIVITI_AUTH_ISSUER must use http or https. Got: '{uri.Scheme}'.");
    }

    // OpenIddict's discovery client appends ".well-known/openid-configuration" to the issuer
    // by string concat; a missing trailing slash truncates the path segment. Normalise here so
    // a misconfigured env var ("…/up.railway.app" vs "…/up.railway.app/") doesn't silently
    // fail discovery.
    if (!uri.AbsolutePath.EndsWith('/'))
    {
        uri = new Uri(uri.AbsoluteUri + "/");
    }
    return uri;
}

static string ResolveMcpPublicOrigin(WebApplicationBuilder builder)
{
    var raw = Environment.GetEnvironmentVariable("CIVITI_MCP_PUBLIC_ORIGIN")
        ?? builder.Configuration["Mcp:PublicOrigin"]
        ?? throw new InvalidOperationException(
            "CIVITI_MCP_PUBLIC_ORIGIN env var (or Mcp:PublicOrigin config) must be set to this Mcp deploy's public scheme+host, e.g. https://civiti-mcp-development.up.railway.app");

    if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
    {
        throw new InvalidOperationException(
            $"CIVITI_MCP_PUBLIC_ORIGIN must be an absolute URL with scheme. Got: '{raw}'.");
    }
    if (uri.Scheme is not ("http" or "https"))
    {
        throw new InvalidOperationException(
            $"CIVITI_MCP_PUBLIC_ORIGIN must use http or https. Got: '{uri.Scheme}'.");
    }
    // Reject a non-root path: the env var documents a scheme+host origin, so a trailing path
    // component (e.g. "/v1") is almost certainly a misconfiguration. Without this the
    // GetLeftPart(Authority) call below would silently strip it, producing the wrong
    // `resource` value in the discovery doc and a mismatched `resource_metadata` parameter
    // in WWW-Authenticate — both quietly wrong rather than loudly invalid.
    if (uri.AbsolutePath is not ("" or "/"))
    {
        throw new InvalidOperationException(
            $"CIVITI_MCP_PUBLIC_ORIGIN must be a scheme+host origin with no path. Got: '{raw}'.");
    }

    // Trim trailing slash so callers can format "$origin/mcp" without doubling.
    return uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
}
