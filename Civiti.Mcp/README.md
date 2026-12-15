# Civiti.Mcp

The Civiti [MCP](https://modelcontextprotocol.io) server. It lets AI clients such as Claude read civic data from Civiti and, with the user's permission, act on their account.

This page is the technical reference. The setup guide for citizens lives on [civiti.ro/ghid/asistent-ai](https://civiti.ro/ghid/asistent-ai).

## Production URL

This is the one place the production URL is recorded, so link here rather than copying it.

| Endpoint | URL |
| --- | --- |
| Authenticated | `https://civiti-mcp-production.up.railway.app/mcp` |
| Admin connector | `https://civiti-mcp-production.up.railway.app/mcp/admin` (see [Connecting as an admin](#connecting-as-an-admin)) |
| Anonymous | `https://civiti-mcp-production.up.railway.app/mcp/public` |

The service has no custom domain. Last verified on 2026-11-06 with an authenticated tool call through the claude.ai connector.

## Architecture

```mermaid
flowchart LR
    client["MCP client<br/>(Claude, ...)"]
    apps["Web and mobile apps"]
    supabase["Supabase Auth"]

    subgraph railway["Railway"]
        mcp["Civiti.Mcp<br/>/mcp, /mcp/admin, /mcp/public"]
        auth["Civiti.Auth<br/>OAuth 2.1 server"]
        api["Civiti.Api<br/>REST API, runs migrations"]
        db[("Postgres")]
    end

    client -- "register, sign in, get tokens" --> auth
    client -- "MCP, with a bearer token on /mcp" --> mcp
    mcp -- "fetch signing keys" --> auth
    auth -- "login, user checks" --> supabase
    apps --> api
    mcp --> db
    auth --> db
    api --> db
```

`Civiti.Mcp` doesn't call `Civiti.Api`. Both use the same `Civiti.Application` services against the same database, so moderation and business rules match the REST API. `Civiti.Api` is the only service that runs migrations. [`docs/architecture.md`](docs/architecture.md) has the reasoning.

## Endpoints

| Path | Access | Purpose |
| --- | --- | --- |
| `/mcp` | Bearer token | MCP over stateless Streamable HTTP. |
| `/mcp/admin` | Bearer token | The same MCP server, for admins: its discovery asks clients to request the admin scopes too. |
| `/mcp/public` | Anonymous | The same MCP server, without a token. |
| `/.well-known/oauth-protected-resource` | Anonymous | RFC 9728 discovery document for `/mcp`, pointing at `Civiti.Auth`. Advertises `civiti.read` and `civiti.write`. |
| `/.well-known/oauth-protected-resource/mcp/admin` | Anonymous | The discovery document for `/mcp/admin`. Also advertises `civiti.admin.read`, `civiti.admin.write` and `offline_access`. |
| `/api/health` | Anonymous | Database health check, used by Railway. |

All three MCP endpoints list the 23 public and citizen tools; a token with an admin scope also sees the 9 admin tools, on `/mcp` or `/mcp/admin`. On `/mcp/public`, the 7 public tools work and the other 16 return `{ok: false, reason: "unauthenticated"}`. It is read-only apart from `mark_email_sent`, which bumps a public counter.

On `/mcp`, a request without a token gets `401` with a `WWW-Authenticate` header pointing at the discovery document, and that is how clients find `Civiti.Auth`. On `/mcp/admin`, the header points at that endpoint's own document and also carries `scope="civiti.read civiti.write civiti.admin.read civiti.admin.write offline_access"`, which Claude requests as given. `offline_access` is there so a client that requests exactly that list still gets a refresh token. Tokens work on both endpoints.

Browser-based clients are limited by CORS to `https://claude.ai` and `https://claude.com`, on both `Civiti.Mcp` and `Civiti.Auth`.

## Rate limits

| Limit | Applies to | Enforced in |
| --- | --- | --- |
| 30 requests per minute, per source IP | `/mcp`, `/mcp/admin`, `/mcp/public`, both discovery documents and `/api/health` | `Civiti.Mcp/Program.cs` |
| 20 requests per 24 hours, per source IP | `POST /register` | `Civiti.Auth/Program.cs` |
| 1 call per hour, per IP, per issue | `mark_email_sent` | `IssueService` |
| 10 fresh compositions per minute, per user | `generate_petition_body` | `ClaudeEnhancementService` |
| 1 comment per 10 seconds, per user, per issue | `add_comment` | `CommentService` |
| 10 per minute and 60 per hour, per admin, for each of propose and confirm | `propose_*`, `confirm_admin_action` | `AdminWriteRateLimits`, in process |

- **The 30-per-minute limit is a single shared budget.** All of these routes draw on the same counter, so `401` responses and discovery requests use it up too, and an admin connector shares it with citizen traffic from the same IP. CORS preflights don't count. It is a fixed window, not a sliding one.
- **It is per IP, not per user.** Everyone behind one IP shares the budget. Per-user limits are tracked in #118.
- **Hitting a limit returns `429` with an empty body and no `Retry-After` header**, so wait for the window to end. On `/register`, rejected requests count too.

No other `Civiti.Auth` endpoint is rate-limited. The client IP comes from `X-Forwarded-For`, read by the proxy-trust middleware in `Program.cs`.

## Authentication

`/mcp` uses OAuth 2.1 through `Civiti.Auth`, built on OpenIddict. There are no API keys. [`docs/auth-design.md`](docs/auth-design.md) has the full design.

1. **Discovery.** The client follows the `401` to the discovery document, then to `Civiti.Auth`'s OAuth metadata.
2. **Registration.** The client registers at `POST /register` (Dynamic Client Registration, in `RegisterEndpoint.cs`).
3. **Sign-in.** `/authorize` sends the user to `/Login`, for Google or email and password through Supabase. `Civiti.Auth` keeps the user's identity and discards the Supabase token.
4. **Consent.** `/Consent` shows the client, the scopes and a privacy notice. It is all-or-nothing, and the decision is stored per user and client, except that a grant including an admin scope, or any grant to a shared allow-listed client such as `claude-ai-admin`, needs approval every time. A grant including an admin scope can't be approved at all while the user's MCP admin access is off.
5. **Tokens.** The client redeems the code at `/token` with PKCE.
6. **Calls.** `Civiti.Mcp` checks the JWT against `Civiti.Auth`'s signing keys, with no database call.
7. **Refresh.** Each refresh re-checks the user against Supabase and rotates the refresh token.

| Credential | Lifetime |
| --- | --- |
| Access token (JWT, audience `civiti-mcp`) | 15 minutes |
| Refresh token | 30 days, restarted by every refresh, so an active client stays connected |
| Sign-in session cookie | 30 minutes, not extended by activity |
| Consent cookie | 10 minutes, single use; a blocked admin request keeps it until Deny or expiry |

**Scopes.** Clients get `civiti.read`, `civiti.write` and `offline_access`. See the [tool inventory](docs/tool-inventory.md) for what each tool needs.

**Registration guardrails.**
- Redirect URIs must be loopback (`127.0.0.1`, `::1` or `localhost`, any port) or exactly `https://claude.ai/api/mcp/auth_callback`.
- At most 10 redirect URIs, and a client name of at most 200 characters.
- Clients are public, so PKCE is required. They show as "Unverified" on the consent screen.

**Admin scopes.** `AdminScopeFilter` strips `civiti.admin.*` unless the client is allow-listed with admin access (`claude-ai-admin` or `claude-code`) and the user's Supabase role is `admin`. Registered clients never qualify. It also drops any scope name it doesn't know exactly, and `Civiti.Mcp` compares scope names exactly too. `/authorize` then refuses a code with an admin scope while the admin's own MCP admin access is off. The admin tools also need the admin role claim and that access switched on, which is read on every call. See [Connecting as an admin](#connecting-as-an-admin).

**Revocation.** Clients can call `POST /revoke`, which stops further refreshes. An access token that was already issued keeps working for up to 15 minutes, because `Civiti.Mcp` doesn't ask `Civiti.Auth` about each call. A background job also revokes sessions with admin scopes when the user stops being an admin. Users have no page to see or revoke connections yet.

## Supported clients

| Client | How it connects | Status |
| --- | --- | --- |
| claude.ai | Registers itself, using the claude.ai callback | **Verified** end to end |
| Claude Desktop | Registers itself, using the claude.ai callback | **Verified** end to end |
| Claude Code | Registers itself, calling back on `http://localhost:<port>/callback` | Accepted since `localhost` callbacks were allowed (2026-12); not yet verified end to end |
| Cursor | Allow-listed, but registration rejects its redirect URI | Not expected to work |
| ChatGPT | Allow-listed, but registration rejects its redirect URI | Not expected to work |

Allow-listed entries come from `Civiti.Auth/Startup/ClientAllowListSeeder.cs`. A client only uses one if it is configured with that exact `client_id`, and the `cursor` and `chatgpt-connector` redirect URIs there are unconfirmed. Any other client that uses a loopback callback can register itself the same way as Claude Code. A claude.ai connector added in claude.ai also appears in Claude Desktop, the mobile apps and Claude Code signed in with a claude.ai account, because claude.ai holds its tokens.

## Connecting as an admin

Only accounts whose Supabase role is `admin` get admin scopes, whatever the client. Everyone else connecting this way gets the citizen tools.

1. **Switch on your MCP admin access first.** On civiti.ro, go to Admin → Asistent AI ([civiti.ro/admin/asistent-ai](https://civiti.ro/admin/asistent-ai)) and switch it on. The page uses Civiti.Api's `PUT /api/admin/users/{your Supabase id}/mcp-admin-access`, which also still works directly with `{"enabled": true}` and your own Supabase access token. Only you can switch yours on; any admin can switch anyone's off, which also revokes that user's admin-scoped sessions at once.
   - **Switching on closes earlier admin connections.** Switching on from off revokes every admin-scoped grant and refresh token you already hold, so a connection approved while access was off can't refresh. An admin access token issued before you switched on still works until it expires, up to 15 minutes. Switching on when it's already on revokes nothing.
   - **After switching off over a connection you don't trust, wait 15 minutes before switching on again.** Switching off refuses admin calls at once, but the connection's last access token stays valid for up to 15 minutes, and switching on within that time lets it call the admin tools again. Count from a switch-off that succeeded: if it reported an error, switch off again first.
   - **Connecting before switching on is refused.** The consent page says "Civiti admin access is switched off" and offers only "Return to Claude", and `/authorize` issues no admin code. That consent page stays blocked even after you switch on, so start again from your own Claude.
2. **Add the admin connector.**
   - **claude.ai** (and through it Claude Desktop, mobile and Claude Code with a claude.ai login): Customize → Connectors → Add custom connector. Enter the `/mcp/admin` URL from [Production URL](#production-url). Under **OAuth client**, choose **Your own OAuth client**, enter `claude-ai-admin` as the client ID and leave the secret blank. claude.ai can't change these settings after the connector is added; remove it and add it again to fix them.
   - **Claude Code without a claude.ai login:** `claude mcp add --transport http --client-id claude-code civiti-admin <production origin>/mcp/admin`.
3. **Sign in and approve.** The consent page lists the admin permissions and warns you to approve only a connection you started yourself. It appears every time the connector signs in from scratch, even after you've approved it before, because a remembered approval never covers admin scopes. Token refreshes don't need it.

The admin connector serves the citizen tools too, so one connector is enough. On a plan that allows a single custom connector, replace the citizen one with it. Each admin connects separately with their own account.

If the connector shows no admin tools, it was added without the `claude-ai-admin` client ID (claude.ai registered itself instead), or the account isn't an admin. The consent page, when it appears, then lists no "(admin)" permissions and says the admin scopes "cannot be granted". A connector that registered itself and was approved before may reconnect without showing the page at all.

To check a connection, call the `whoami` tool. It says whether the connection is signed in and which Civiti scopes it has. On a connection with an admin scope it also says whether the admin tools are available and, if not, the reason and message an admin tool would return. It returns no account identifiers, and a connection without an admin scope gets no admin information at all.

## Tools

There are 32 tools: 7 public, 16 for signed-in citizens and 9 for admins. [`docs/tool-inventory.md`](docs/tool-inventory.md) lists each one with its endpoint, scope and purpose. CI fails if that table stops matching `Civiti.Mcp/Tools/`.

Petitions are not written by a tool. They are written by the `civiti-petitions` skill, using these tools for data.

## Run it locally

You need the .NET 10 SDK and Docker. Run these from the repo root.

```bash
docker compose up -d postgres

# The key/value form matters: the postgres:// form forces SSL, which this database doesn't offer.
export DATABASE_URL='Host=localhost;Port=5433;Database=civica_dev;Username=civica;Password=civica123'
export SUPABASE_URL=https://<your-project>.supabase.co
export SUPABASE_PUBLISHABLE_KEY=<your-publishable-key>
export ASPNETCORE_ENVIRONMENT=Development
```

Then start the services in this order, each in its own terminal with those variables set. `Civiti.Api` has to go first because it creates the schema, so wait for `Database migration completed successfully` before starting the others.

```bash
PORT=8080 dotnet run --project Civiti.Api --no-launch-profile

PORT=8082 dotnet run --project Civiti.Auth --no-launch-profile

CIVITI_AUTH_ISSUER=http://localhost:8082/ \
CIVITI_MCP_PUBLIC_ORIGIN=http://localhost:8081 \
PORT=8081 dotnet run --project Civiti.Mcp --no-launch-profile
```

Check that it works:

```bash
curl -s http://localhost:8081/mcp/public \
  -H 'content-type: application/json' \
  -H 'accept: application/json, text/event-stream' \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/list"}'
```

Local runs differ from production in a few ways:

- `/mcp/public` works with placeholder Supabase values. Signing in for real needs a real Supabase project, with `http://localhost:8082/supabase-callback` allowed as a redirect URL.
- Without `OPENAI_API_KEY`, moderation is skipped.
- Without `CLAUDE_API_KEY`, `generate_petition_body` returns the fixed template.
- Without `SUPABASE_SERVICE_KEY`, refresh fails.
- Without the `OIDC_*` keys, `Civiti.Auth` uses throwaway keys, so tokens stop working when it restarts.

## Configuration

Set in the environment. [`docs/technical/configuration-guide.md`](../docs/technical/configuration-guide.md) covers generating the keys, and [`civiti-mcp-railway-setup.md`](../docs/deployment/civiti-mcp-railway-setup.md) covers the Railway service.

| Variable | Service | Required | Purpose |
| --- | --- | --- | --- |
| `DATABASE_URL` | Both | Yes | The shared Postgres database. |
| `SUPABASE_URL`, `SUPABASE_PUBLISHABLE_KEY` | Both | Yes | Supabase project. |
| `CIVITI_AUTH_ISSUER` | Civiti.Mcp | Yes | The issuer whose tokens `/mcp` accepts. |
| `CIVITI_MCP_PUBLIC_ORIGIN` | Civiti.Mcp | Yes | This service's public scheme and host. No path. |
| `OPENAI_API_KEY` | Civiti.Mcp | Outside Development | Content moderation. |
| `CLAUDE_API_KEY` | Civiti.Mcp | No | Lets `generate_petition_body` use Claude. |
| `OIDC_SIGNING_KEY`, `OIDC_ENCRYPTION_KEY` | Civiti.Auth | Outside Development | Keep tokens valid across restarts. |
| `SUPABASE_SERVICE_KEY` | Civiti.Auth | Yes, for refresh | The Supabase secret key, used to re-check users. |
| `CIVITI_AUTH_PUBLIC_ORIGIN` | Civiti.Auth | Recommended | Builds the Google callback URL. Without it, the URL comes from the request's host. |
| `SUPABASE_LOGIN_PROVIDER` | Civiti.Auth | No | OAuth provider on `/Login`. Defaults to `google`. |

`Civiti.Mcp` won't start without its required variables. `Civiti.Auth` won't start without the database, Supabase URL and publishable key, or outside Development without valid `OIDC_*` keys. It does start without `SUPABASE_SERVICE_KEY`, logging only a warning.

## Operations

**Deploys don't disconnect clients.** `Civiti.Auth` loads its signing and encryption keys from `OIDC_SIGNING_KEY` and `OIDC_ENCRYPTION_KEY`, so tokens survive a restart. Before #166 it generated new keys on every start, which forced every client to reconnect after every deploy.

To check a deploy, look for `OpenIddict signing and encryption keys loaded from configuration.` in the `Civiti-Auth` logs, and confirm the `kid` at `/.well-known/jwks` hasn't changed.

**Notifications go through the database.** `Civiti.Mcp` has no email or push sender. Notifications its tools raise, such as the admin announcement after an owner edit, are stored in `NotificationOutboxMessages`, and `Civiti.Api` picks them up every 5 seconds and sends them like its own. Admin announcements follow `Civiti.Api`'s `ADMIN_NOTIFY_ENABLED`: when it is off, they are dropped there, as `Civiti.Api`'s own are. Email links use the same `RESEND_FRONTEND_BASE_URL` / `POSTER_FRONTEND_BASE_URL` chain as `Civiti.Api`, defaulting to `https://civiti.ro`. A delivered row is marked `DeliveredAt` and kept for a day; a row that keeps failing stays with `Attempts` and `LastError` for 7 days. If tool-triggered emails stop while web-triggered ones still arrive, look there first.

**Changing either key signs everyone out once.** Only one key of each kind is loaded, so there is no overlap period. If a key is missing or invalid, `Civiti.Auth` refuses to start and the failed healthcheck leaves the previous deployment serving.

**The consent cookie must stay `SameSite=Lax`.** Consent flows start on another site, such as claude.ai, and browsers judge `SameSite` by where the navigation started, so a `Strict` cookie never reaches `/Consent`. #161 fixed that regression, and [`docs/auth-design.md` §7](docs/auth-design.md#consent-cookie) explains why `Lax` is still safe.

## Troubleshooting

What a client or user sees, and what it means:

| Symptom | Cause | What to do |
| --- | --- | --- |
| `429` with an empty body from `Civiti.Mcp` | Over the 30-per-minute limit for that IP | Wait for the next minute. |
| `429` from `/register` | Over 20 requests in 24 hours for that IP | Wait, or stop re-adding the connector. |
| `Consent context missing or expired. Restart the OAuth flow.` (`400`) | The consent page took over 10 minutes, or the form was already submitted | Connect again. If it happens straight away, check the cookie is still `SameSite=Lax`. |
| `This consent form is stale. Restart the OAuth flow.` (`400`) | A second sign-in started in another tab | Connect again, in one tab. |
| `no_civiti_account` (`403`) after sign-in | The account has no Civiti profile | Sign up on civiti.ro first. |
| `invalid_redirect_uri` from `/register` | The client's callback isn't loopback or the claude.ai callback | See [Supported clients](#supported-clients). |
| The admin connector connects but shows no admin tools | It was added without the `claude-ai-admin` client ID, so claude.ai registered itself and the admin scopes were stripped; or the account isn't an admin | Remove the connector and add it again as in [Connecting as an admin](#connecting-as-an-admin). |
| The consent page says "Civiti admin access is switched off" | The connection asks for admin scopes and the account's MCP admin access is off | If you started it yourself, switch access on at civiti.ro → Admin → Asistent AI, then connect again from your own Claude. That page stays blocked. If someone sent you the link, close the page. |
| `access_denied`, "MCP admin access is switched off for this account." | `/authorize` refused an admin code because access was off when the code would have been issued | Switch it on, then connect again. |
| The admin connector stops working within 15 minutes of MCP admin access being switched on | Switching on from off revokes admin grants made before it; the access token in hand works until it expires | Connect the admin connector again. |
| `invalid_grant`, "The upstream user no longer exists." on every refresh, so the client signs in again every 15 minutes | `SUPABASE_SERVICE_KEY` is missing on `Civiti-Auth`, or the user really was deleted | Check the startup log for `SUPABASE_SERVICE_KEY is not set`, then set the key. Without it, the admin session sweep is skipped too. |
| `invalid_grant`, "Could not revalidate the upstream user." | Supabase was unreachable, and refresh fails closed | Sign in again once Supabase recovers. |
| `invalid_grant` with `ID2004` right after a deploy | An `OIDC_*` key changed | Everyone signs in once. If it wasn't deliberate, restore the old key. |
| Tool returns `reason: "unauthenticated"` | The client is on `/mcp/public` | Use `/mcp` and sign in. |
| Tool returns `reason: "missing_scope"` | The token lacks `civiti.read` or `civiti.write`, or an admin scope for an admin tool | Reconnect and approve the scope. For an admin tool, use the admin connector (see [Connecting as an admin](#connecting-as-an-admin)). |
| Admin tool returns `reason: "not_admin"` | The token's role claim isn't `admin` | Only Supabase admins can use admin tools. |
| Admin tool returns `reason: "mcp_admin_disabled"` | The admin's MCP admin access is off | The admin switches it on at civiti.ro → Admin → Asistent AI, then connects the admin connector again. No tool can switch it on. |
| A `propose_*` tool or `confirm_admin_action` returns `reason: "issue_changed"` | The issue was edited, decided by another admin or reported after it was read | Read it again with `get_pending_issue` and propose again. |
| Tool returns `reason: "user_profile_missing"` | The account hasn't finished signup | Finish signup in the app. |
| Tool returns a generic error | The service refused the call, for example a comment rate limit | Check the `Civiti-MCP` logs. |

[`docs/tool-inventory.md` §2.3](docs/tool-inventory.md#23-errors-moderation-and-untrusted-content) lists every structured tool error, and [§3](docs/tool-inventory.md#3-admin-tools) the admin gate's messages. `whoami` shows the admin gate's reason and message for an admin connection without calling an admin tool.

## Documents

| Doc | Purpose |
| --- | --- |
| [`docs/tool-inventory.md`](docs/tool-inventory.md) | Every tool, plus designs that aren't built yet. |
| [`docs/auth-design.md`](docs/auth-design.md) | The full auth design and its decision log. |
| [`docs/connecting-civiti-to-claude.md`](docs/connecting-civiti-to-claude.md) | Short developer summary of connecting a client. |
| [`docs/architecture.md`](docs/architecture.md) | The original design record: service boundaries, transport, deployment. |
| [`../docs/security/mcp-prompt-injection-review-2026-05-05.md`](../docs/security/mcp-prompt-injection-review-2026-05-05.md) | Prompt-injection review of the tool surface. |
