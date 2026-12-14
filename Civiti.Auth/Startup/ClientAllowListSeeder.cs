using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Civiti.Auth.Startup;

/// <summary>
/// Ensures every allow-listed MCP client described in <c>auth-design.md §6</c> has an
/// <see cref="OpenIddictApplicationDescriptor"/> registered in OpenIddict's application store.
/// Runs once at startup, idempotent on re-entry (updates existing entries in place).
///
/// Admin scopes (<c>civiti.admin.*</c>) are only granted to the entries below that carry
/// <c>AllowsAdminScopes</c> (<c>claude-ai-admin</c> and <c>claude-code</c>), and only to users
/// whose Supabase role is <c>admin</c> — see the gate in <c>auth-design.md §6</c>.
/// Dynamically registered clients never carry the flag.
/// </summary>
public sealed class ClientAllowListSeeder(
    IServiceProvider services,
    ILogger<ClientAllowListSeeder> logger) : BackgroundService
{
    // Retry cap + backoff. A single pass that fails on Railway cold start (DB not yet reachable)
    // would leave the allow-list empty until the pod restarts — and /authorize would return
    // "unknown client_id" in the meantime. We retry up to MaxAttempts with exponential backoff
    // (capped at MaxBackoff) before re-throwing; BackgroundService then logs the fatal exception
    // clearly rather than silently giving up.
    private const int MaxAttempts = 10;
    private static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);

    // BackgroundService (not IHostedService.StartAsync) so a slow or momentarily unreachable
    // DB doesn't block Kestrel from binding — the health endpoint must come up even during
    // a DB hiccup.
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var backoff = InitialBackoff;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                await using var scope = services.CreateAsyncScope();
                var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();

                foreach (var client in AllowList)
                {
                    var existing = await manager.FindByClientIdAsync(client.ClientId, stoppingToken);
                    if (existing is null)
                    {
                        await manager.CreateAsync(client.ToDescriptor(), stoppingToken);
                        logger.LogInformation("Seeded OpenIddict application {ClientId}", client.ClientId);
                    }
                    else
                    {
                        await manager.UpdateAsync(existing, client.ToDescriptor(), stoppingToken);
                        logger.LogDebug("Updated OpenIddict application {ClientId}", client.ClientId);
                    }
                }

                return;
            }
            catch (OperationCanceledException)
            {
                return; // Host shutting down.
            }
            catch (Exception ex) when (attempt < MaxAttempts)
            {
                logger.LogWarning(ex,
                    "Client allow-list seed attempt {Attempt}/{Max} failed; retrying in {Backoff}.",
                    attempt, MaxAttempts, backoff);

                try
                {
                    await Task.Delay(backoff, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                backoff = backoff * 2 < MaxBackoff ? backoff * 2 : MaxBackoff;
            }
            // No catch for the MaxAttempts iteration: the exception unwinds past the loop,
            // BackgroundService's host logger surfaces it, and the pod stays up (allow-list
            // empty, /authorize will reject until operator intervention).
        }
    }

    // Values track auth-design.md §6. Native Claude clients register a loopback placeholder
    // (port 0); LoopbackRedirectUriMatcher accepts any port and any loopback host on it,
    // 127.0.0.1, ::1 or localhost. The cursor and chatgpt-connector callbacks are unconfirmed
    // against those vendors (README "Supported clients").
    private static readonly Client[] AllowList =
    [
        // Unused in practice: Claude Desktop's remote connectors are claude.ai connectors
        // and call back on https://claude.ai/api/mcp/auth_callback. No admin scopes, so a
        // local app presenting this id can't obtain them either.
        new Client(
            ClientId: "claude-desktop",
            DisplayName: "Claude Desktop",
            RedirectUri: "http://127.0.0.1:0/callback",
            Scopes: ["civiti.read", "civiti.write"],
            AllowsAdminScopes: false),
        // Claude Code with `claude mcp add --client-id claude-code`. It calls back on
        // http://localhost:PORT/callback, which the loopback matcher accepts.
        new Client(
            ClientId: "claude-code",
            DisplayName: "Claude Code",
            RedirectUri: "http://127.0.0.1:0/callback",
            Scopes: ["civiti.read", "civiti.write", "civiti.admin.read", "civiti.admin.write"],
            AllowsAdminScopes: true),
        new Client(
            ClientId: "claude-ai",
            DisplayName: "Claude (claude.ai)",
            RedirectUri: "https://claude.ai/api/mcp/auth_callback",
            Scopes: ["civiti.read", "civiti.write"],
            AllowsAdminScopes: false),
        // The admin connector: an admin adds a claude.ai custom connector at /mcp/admin with
        // "Your own OAuth client" and this client id. claude.ai holds the PKCE verifier and
        // is the only place the code can go, so the tokens land in the account of whoever
        // started the flow. So every code for this id needs a fresh approval on the consent
        // page, which warns about approving a flow you didn't start (FreshApproval). A new
        // entry on a web callback must also be listed in FreshApproval.SharedRelayClientIds
        // (a test enforces it).
        // The connector also reaches Claude Desktop, mobile and Claude Code (claude.ai login).
        new Client(
            ClientId: "claude-ai-admin",
            DisplayName: "Claude (Civiti admin connector)",
            RedirectUri: "https://claude.ai/api/mcp/auth_callback",
            Scopes: ["civiti.read", "civiti.write", "civiti.admin.read", "civiti.admin.write"],
            AllowsAdminScopes: true),
        new Client(
            ClientId: "cursor",
            DisplayName: "Cursor",
            RedirectUri: "cursor://anysphere.cursor-retrieval/callback",
            Scopes: ["civiti.read", "civiti.write"],
            AllowsAdminScopes: false),
        new Client(
            ClientId: "chatgpt-connector",
            DisplayName: "ChatGPT",
            RedirectUri: "https://chatgpt.com/connector_platform_oauth_redirect",
            Scopes: ["civiti.read"],
            AllowsAdminScopes: false)
    ];

    private sealed record Client(
        string ClientId,
        string DisplayName,
        string RedirectUri,
        string[] Scopes,
        bool AllowsAdminScopes)
    {
        public OpenIddictApplicationDescriptor ToDescriptor()
        {
            var descriptor = new OpenIddictApplicationDescriptor
            {
                ClientId = ClientId,
                DisplayName = DisplayName,
                // Native/public clients: no client secret, PKCE enforces binding.
                ClientType = ClientTypes.Public,
                ConsentType = ConsentTypes.Explicit
            };

            descriptor.RedirectUris.Add(new Uri(RedirectUri, UriKind.Absolute));

            descriptor.Permissions.UnionWith(
            [
                Permissions.Endpoints.Authorization,
                Permissions.Endpoints.Token,
                Permissions.Endpoints.Revocation,
                Permissions.GrantTypes.AuthorizationCode,
                Permissions.GrantTypes.RefreshToken,
                Permissions.ResponseTypes.Code
            ]);

            foreach (var scope in Scopes)
            {
                descriptor.Permissions.Add(Permissions.Prefixes.Scope + scope);
            }

            // Read by AdminScopeFilter: civiti.admin.* is stripped unless this is true and the
            // user is an admin. Written as an explicit false too, so UpdateAsync on an existing
            // row turns a flag off when an entry loses it (claude-desktop did in 2026-12).
            descriptor.Properties["civiti.allows_admin_scopes"] =
                System.Text.Json.JsonDocument.Parse(AllowsAdminScopes ? "true" : "false").RootElement;

            // Marker that this application was seeded by the allow-list (vs. dynamically
            // registered via DCR, which doesn't set this property). The Consent page reads it to
            // decide whether to render the "Verified" trust badge — when DCR lands, untrusted
            // clients show "Unverified" automatically because they never get this property set.
            descriptor.Properties["civiti.is_allow_listed"] =
                System.Text.Json.JsonDocument.Parse("true").RootElement;

            return descriptor;
        }
    }
}
