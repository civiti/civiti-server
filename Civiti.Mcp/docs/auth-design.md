# Civiti.Mcp — Authentication & Authorization Design

> **Status:** Living document. Updated as decisions are made.
> See the "Resolved decisions" log at the end for revision history.
> Anything marked **Not built** records intent, not running behaviour. For URLs,
> rate limits and troubleshooting, see the [technical reference](../README.md).

## 1. The constraint

Civiti users authenticate against Supabase. Supabase is our identity
provider — not an OAuth 2.1 authorization server for third-party apps.

MCP clients (Claude Desktop, Claude Code, Cursor, ChatGPT connectors) expect
an OAuth 2.1 authorization flow with PKCE and discovery, per the MCP auth
spec. They don't know how to obtain a Supabase session directly.

**Design task:** expose OAuth 2.1 for MCP clients while keeping Supabase as
the single source of truth for "who is a Civiti user?".

## 2. Architecture: three services

```
  MCP client                         Civiti.Auth                Supabase
(Claude Desktop)  ────OAuth 2.1────►   (OpenIddict)  ──login flow──►
                                            │
                                     mints Civiti tokens
                                            │
                                            ▼
                              Civiti tokens held by client
                                            │
  MCP client       ──Bearer access token──►  Civiti.Mcp   ──service calls──► DB
                                          (Resource Server)
```

Three .NET services in one solution, referencing the shared class libraries
(see [`architecture.md`](architecture.md)):

| Service | Role | Why separate |
| --- | --- | --- |
| **Civiti.Auth** | OAuth 2.1 Authorization Server. Owns `/authorize`, `/token`, consent UI, client registry, session lifecycle. Delegates user login to Supabase. | Standard OAuth separation of AS from RS ([RFC 9728](https://datatracker.ietf.org/doc/html/rfc9728)). Reusable for future third-party clients (mobile SDK, partner integrations). |
| **Civiti.Mcp** | Resource Server. Validates bearer tokens, hosts MCP tools. | Keeps the tool-handling surface focused. Token validation is one `AddOpenIddict().AddValidation(...)` call. |
| **Civiti.Api** | Unchanged. Continues to validate Supabase JWTs directly for its own (Angular, mobile) clients. | Out of scope for MCP. The existing auth path stays undisturbed. |

`Civiti.Mcp` publishes `/.well-known/oauth-protected-resource` (RFC 9728)
pointing at `Civiti.Auth`. MCP clients discover the AS from there and
proceed normally.

### MCP endpoints

`Civiti.Mcp` exposes three transport endpoints:

- **`/mcp`** — OAuth 2.1 bearer required on every request.
- **`/mcp/admin`** — the same server, bearer required, for admins. It differs from `/mcp` only in discovery: its own protected resource metadata (`/.well-known/oauth-protected-resource/mcp/admin`) and a `401` that names the admin scopes (§9).
- **`/mcp/public`** — no auth. Lists the same tools, but those that need a token fail closed, so only the public ones work (see [`tool-inventory.md` §1](tool-inventory.md#1-public-anonymous-tools)). IP-based rate limiting. No session, no consent flow, no OAuth discovery.

The public endpoint exists to mirror the already-public surface of `Civiti.Api` (`GET /api/issues`, `GET /api/authorities`, `POST /api/issues/{id}/email-sent`, …) so AI agents can help unauthenticated users browse civic data and draft petitions without requiring signup. Everything in this document from §3 onward applies to the bearer endpoints, `/mcp` and `/mcp/admin`.

## 3. Why OpenIddict

OpenIddict is the battle-tested OAuth 2.1 / OIDC stack for ASP.NET Core.
We lean on it for most of the protocol surface:

- RFC 6749 / OAuth 2.1 (authorization code flow, refresh tokens)
- RFC 7636 (PKCE) — required for every client
- RFC 8414 (AS metadata)
- RFC 9068 (JWT access token profile)
- RFC 7009 (revocation)
- Application and scope management via `IOpenIddictApplicationManager`

Introspection (RFC 7662) is not enabled: `Civiti.Mcp` validates JWTs itself.

**Our code = thin layer on top:**

- Login and consent UI (two Razor Pages).
- Login delegation: `/authorize` → `/Login` → Supabase → map the Supabase user to a Civiti principal → issue tokens.
- RFC 7591 Dynamic Client Registration. OpenIddict 7.5 has no built-in DCR, so `/register` is hand-written (§6).
- RFC 9728 Protected Resource Metadata, served by `Civiti.Mcp`.
- Client allow-list seeded at startup.

No hand-rolled crypto and no custom token formats.

### Token format

Civiti.Auth issues **JWT access tokens** (RFC 9068, 15-minute TTL) signed by
its own JWKS; `Civiti.Mcp` validates them statelessly. **Refresh tokens are
self-contained and encrypted**, rotating on every use, with a row in
`OpenIddictTokens` tracking each one's status. JWT for access gives us zero DB
round-trips on tool calls; the status row gives us immediate server-side
revocation of the refresh token.

The refresh-token lifetime is 30 days and it slides: each rotation issues a new
token that lasts another 30 days, because OpenIddict's sliding expiration is left
on. A client that refreshes at least once every 30 days stays connected. One that
stays idle for longer has to sign in again.

Because a refresh token carries its own encrypted payload, the keys must
survive restarts: they load from `OIDC_SIGNING_KEY` and `OIDC_ENCRYPTION_KEY`
(see `docs/technical/configuration-guide.md`).

## 4. Trust boundary: Civiti.Auth is the identity edge

**We do not persist Supabase refresh tokens.** Once `Civiti.Auth` mints its
own tokens, the upstream Supabase session is forgotten.

### Login

1. MCP client hits `/authorize` on `Civiti.Auth`.
2. Without a session cookie, the user lands on `/Login` and signs in with email and password (Supabase password grant) or Google (Supabase PKCE, returning through `/supabase-callback`).
3. `Civiti.Auth` validates the resulting Supabase JWT, extracts `sub` and the role, confirms a matching `UserProfile` row exists, sets a 30-minute session cookie and discards the Supabase JWT. There is no auto-provisioning: without a profile, login stops with a `403`.
4. If no stored consent covers the requested scopes, the consent screen runs (see §7).
5. Civiti access token (JWT, 15 min) + refresh token (encrypted, rotating, 30 d) are minted and returned.

### Refresh

- Client presents the Civiti refresh token.
- OpenIddict decrypts it and checks its status row: not revoked, not already redeemed, not expired.
- `Civiti.Auth` **re-validates the user** by querying the Supabase Admin API. A missing or banned user gets `invalid_grant`, and so does any transient Supabase failure, because the refresh fails closed. The call needs `SUPABASE_SERVICE_KEY`, which holds the Supabase secret key; without it, the lookup returns nothing and every refresh is denied.
- The role claim is updated from Supabase, and `AdminScopeFilter` strips admin scopes the user no longer qualifies for.
- New access + refresh tokens issued; old refresh token marked redeemed.
- `McpSessionWriteHandler` repoints `McpSessions.OpenIddictTokenId` at the new refresh token and bumps `LastSeenAt`, from inside OpenIddict's sign-in pipeline.

No Supabase refresh token is ever held at rest. The authoritative user record lives in Supabase; we only ever cache what we need for the current token's lifetime.

### Role changes and upstream revocation

A user who loses `admin` in Supabase must not keep admin-scoped MCP sessions. The layered defenses:

- **Short access tokens (15 min).** Role claim is stamped at issue time; the worst-case stale-admin window is capped by the access-token TTL.
- **Every refresh re-validates role** against the Supabase Admin API. Cheap — refreshes are rare.
- **Background sweep every 5 min** re-validates every active session carrying admin scopes against Supabase, and revokes it if the user is gone, banned, or no longer `admin`. A transient Supabase failure skips that session, and a missing `SUPABASE_SERVICE_KEY` skips the Supabase part of the pass, so an outage can't mass-revoke sessions. Each pass first revokes admin-scoped sessions whose user hasn't switched on MCP admin access (§9), which needs only the database and so always runs.
- **Deferred:** Supabase auth webhooks → push-based revocation on role change / user disable. Adds operational moving parts; defer until we see a case where 5-min latency is unacceptable.

## 5. Session storage

OpenIddict provides the token schema out of the box. We add two tables:
`McpSessions`, a view of connected clients, and `McpUserClientPreferences`, which
stores consent per user and client (§7).

```
McpSessions
────────────────────────────────────────────────────────────────
Id                  uuid   PK
OpenIddictTokenId   text   (nullable) id of the current refresh token
ClientId            text   OpenIddict client id
SupabaseUserId      text
ScopesGranted       text[]
CreatedAt           timestamptz
LastSeenAt          timestamptz
RevokedAt           timestamptz (nullable)
RevokedReason       text (nullable)
```

All token hashing, issuance, rotation, and revocation are handled by OpenIddict's built-in stores — we do not re-implement.

### `McpSessions` lifecycle sync

OpenIddict's own tables remain the source of truth for token state. `McpSessions` is kept in step at two event points:

- **On token rotation:** `McpSessionWriteHandler` updates `OpenIddictTokenId` and bumps `LastSeenAt`. See §4's Refresh subsection.
- **On revocation:** `McpSessionRevokeHandler` sets `RevokedAt` with reason `user_revoked` after OpenIddict has revoked the token, and the sweep in §4 sets it with `role_lost`, `user_banned` or `user_disabled`.

**Not built:** nothing marks a session when its refresh token simply expires, so `WHERE RevokedAt IS NULL` is not yet a reliable "active sessions" query.

## 6. Client identification and allow-list

### How MCP clients are identified

Public clients cannot be cryptographically authenticated — there is no
client secret, no code signature we can verify. The security boundary is:

- **`client_id`** — `/register` generates it, or the allow-list fixes it. Users never handle it.
- **`redirect_uri`** — must match a URI registered against the `client_id`. This is the enforcing gate: even if a malicious app claims a legitimate `client_id`, the authorization code flows back to the registered redirect URI. Loopback URIs match on any port (RFC 8252); everything else matches exactly.
- **PKCE** — binds the authorization code to the specific client instance that initiated the flow. Mandatory.
- **Consent screen** — shows `client_name` prominently so the user catches impersonation.

This is the same security model every major third-party OAuth provider uses for native clients.

### Allow-list

`ClientAllowListSeeder` writes these OpenIddict application entries at startup:

| `client_id` | Display name | Redirect URI | Scopes | `allowsAdminScopes` |
| --- | --- | --- | --- | --- |
| `claude-desktop` | Claude Desktop | `http://127.0.0.1:0/callback` (any port) | `civiti.read`, `civiti.write` | No |
| `claude-code` | Claude Code | `http://127.0.0.1:0/callback` (any port, and `localhost` or `::1` too) | `civiti.read`, `civiti.write`, `civiti.admin.read`, `civiti.admin.write` | Yes |
| `claude-ai` | Claude (claude.ai) | `https://claude.ai/api/mcp/auth_callback` | `civiti.read`, `civiti.write` | No |
| `claude-ai-admin` | Claude (Civiti admin connector) | `https://claude.ai/api/mcp/auth_callback` | `civiti.read`, `civiti.write`, `civiti.admin.read`, `civiti.admin.write` | Yes |
| `cursor` | Cursor | `cursor://anysphere.cursor-retrieval/callback` | `civiti.read`, `civiti.write` | No |
| `chatgpt-connector` | ChatGPT | `https://chatgpt.com/connector_platform_oauth_redirect` | `civiti.read` | No |

A client only reaches one of these entries if it is configured with that exact `client_id`. Connector flows register through DCR instead and get a generated `client_id`, as claude.ai does in production, unless the user picks "Your own OAuth client" and enters an id, which is how admins use `claude-ai-admin` (§9). `claude-desktop` is effectively unused: Claude Desktop's remote connectors are claude.ai connectors and call back on the claude.ai URL, so its admin flag was removed in 2026-12 rather than left for any local app presenting that id. The `cursor` and `chatgpt-connector` redirect URIs have not been confirmed against those vendors, and neither URI is accepted by DCR. See [Supported clients](../README.md#supported-clients).

### Admin-scope gating

Each allow-list entry carries a `civiti.allows_admin_scopes` property. **Only `claude-ai-admin` and `claude-code` have it set.** `AdminScopeFilter` strips `civiti.admin.*` unless the client has that property **and** the user's Supabase role is `admin`. It also drops every scope name outside a known set (`civiti.read`, `civiti.write`, the two admin scopes, `offline_access`, `openid`), matched exactly. It runs at `/authorize`, on the consent page (render and POST) and on every refresh.

**Scope names are exact on both sides.** OpenIddict splits `scope` on spaces only, so `"\tciviti.admin.read"` is one opaque name to Civiti.Auth. Until 2026-12 such a name passed every gate here as an unknown scope, while `Civiti.Mcp` trimmed whitespace when reading the token and took it for `civiti.admin.read`. Any client could thereby obtain an admin-equivalent token for an admin who approved the request; the MCP admin opt-in still refused every admin tool call. Now `AdminScopeFilter` drops unknown names (also on refresh, which cleans existing tokens), and `Civiti.Mcp` compares names exactly without trimming.

Separately, `/authorize` refuses a code that would carry an admin scope while the user's MCP admin access is off (§9). It refuses rather than strips, and it isn't part of the filter, so refreshes don't read the opt-in.

`Program.cs` calls `IgnoreScopePermissions()`, because real clients request scopes they weren't registered for and OpenIddict would otherwise reject them. That makes `AdminScopeFilter` the only per-client scope gate. Any change to it, its call sites or that option has to be reviewed together, and a new privileged scope must be added to `AdminScopeFilter.AdminScopes`.

The admin tools ([`tool-inventory.md` §3](tool-inventory.md#3-admin-tools)) consume these scopes through the `IMcpAdminContext` gate. §9 describes how an admin's client obtains them.

### Dynamic Client Registration (RFC 7591)

**DCR is ON.** `RegisterEndpoint.cs` is anonymous and bounded by these guardrails:

- **Redirect URIs.** Each must be a loopback URI, on `127.0.0.1`, `::1` or `localhost` with any port and path ([RFC 8252](https://datatracker.ietf.org/doc/html/rfc8252) native-app pattern), or an exact match in `LoopbackRedirectUriMatcher.AllowlistedDcrRedirectUris`. That list holds one entry, `https://claude.ai/api/mcp/auth_callback`, because claude.ai relays the code through its own servers. Anything else is rejected with `invalid_redirect_uri`. Every entry on that list must be a host the vendor controls: a host an attacker controls could complete the code flow and take the tokens.
  - **`localhost`** was rejected until 2026-12. RFC 8252 §8.3 calls it NOT RECOMMENDED for clients, because it depends on name resolution, but Claude Code calls back on `http://localhost:PORT/callback`, its published client metadata lists both `localhost` and `127.0.0.1`, and Anthropic's connector docs ask servers to match both with the port ignored. Only the exact name is loopback: `localhost.`, `*.localhost` and `localhost.example.com` are not. Any loopback host matches any other, so a client registered on `127.0.0.1` may come back on `localhost`, but `/token` still requires the exact `redirect_uri` the code was issued for.
- **Loopback port wildcard.** OpenIddict matches `redirect_uri` exactly, but native apps bind ephemeral ports. `LoopbackAwareAuthorizationRedirectUriValidator` and `LoopbackAwareTokenRedirectUriValidator` replace the built-in validators and relax the port only; scheme, path, query and fragment must still match.
- **Size limits.** At most 10 redirect URIs, and a `client_name` of at most 200 characters.
- **Per-IP rate limit.** 20 requests per source IP per 24 hours, in a fixed window. Rejected registrations count too.
- **Scope ceiling.** Registered clients get `civiti.read` and `civiti.write` at most. `civiti.admin.*` is dropped silently, an empty request gets both, and a request with neither is rejected with `invalid_client_metadata`. `offline_access` is always added, so refresh works.
- **Public clients.** No client secret, PKCE required, explicit consent.
- **Trust badge.** Allow-listed clients show "Verified" on the consent screen and registered clients show "Unverified", with `client_name` shown in both cases.

Why DCR is on: every practical remote-MCP deployment (Linear, Atlassian, GitHub, Sentry, …) enables DCR because clients expect it. A Civiti user pasting the MCP URL into a client should not also have to paste a `client_id` — the client registers itself automatically, and we enforce the safety boundary at the redirect-URI and scope layer instead.

### User-facing setup

End-user instructions live on [civiti.ro/ghid](https://civiti.ro/ghid). [`connecting-civiti-to-claude.md`](connecting-civiti-to-claude.md) has a developer summary.

## 7. Consent screen

Razor Page inside `Civiti.Auth`, reached from `/authorize` when no stored consent covers the requested scopes. Shows:

- `client_name` (from the registered application).
- **Trust badge**: "Verified" for allow-listed clients; "Unverified" for DCR-registered clients.
- The requested scopes in plain language.
- Any scopes that were requested but can't be granted.
- The privacy notice.
- Approve and Deny buttons.

**Consent is all-or-nothing.** There are no per-scope toggles and no remember checkbox. Approve always stores a `McpUserClientPreferences` row for that user and client, unioned with any earlier grant, so a later `/authorize` for the same scopes skips this page. **The exception: a remembered row never covers a grant that includes an admin scope, or any grant to a shared-relay client** (`claude-ai`, `claude-ai-admin`, `chatgpt-connector`: allow-listed ids on a vendor's web callback, which anyone can use). For those, Approve sets a one-time `FreshApproval` cookie (encrypted, `Path=/authorize`, two minutes) bound to the user, client, `redirect_uri`, `state`, PKCE challenge and scopes of that request, and `/authorize` issues the code only against it, consuming it on every read. So every such code follows this page and its warning (§9). DCR clients keep remembered consent: each registration has its own id, so a link someone else started shows this page the first time anyway. `/authorize` sends the user back on the lowercase `/authorize` path whatever casing the request used, because browsers match the cookie's path case-sensitively. Deny signs the user out of the Civiti.Auth session and returns `access_denied` to the client. DCR issues a new `client_id` on each registration, so re-adding a connector asks for consent again.

**Blocked while MCP admin access is off.** When the grant would include an admin scope and the user's MCP admin access (§9) is off, the page shows a final blocked state instead. It has the client header, the heading "Civiti admin access is switched off", what to do if the user started the connection (switch access on at civiti.ro → Admin → Asistent AI, then connect again from their own Claude) and what to do if someone sent the link (close the page and don't switch access on for it). It has no scope list, no Approve button, no admin warning and no link. Its one button, "Return to Claude", runs Deny, so the client gets the usual `access_denied`.
- **Sticky for that request.** The page writes the consent context cookie again with `AdminAccessBlocked` set, keeping its nonce and mint time. A reload, or an Approve POST, of the same context stays blocked even if access is switched on meanwhile. Approve then stores no preference and sets no `FreshApproval`.
- **No retry in the same flow.** After switching access on, the admin starts again from their own Claude. Otherwise someone who received a forwarded link, told by the page that access is off, could switch it on, reload and approve the sender's request.
- **Per consent context only.** Opening the same `/authorize` link again starts a new context, which a user whose access is now on can approve. The `FreshApproval` warning still applies to it, and switching on (§9) has already revoked any grant approved before.
- **Not the gate.** The page only explains. `/authorize` refuses such a code on its own (§9).

The page is in English only.

### Consent cookie

`/authorize` passes the OAuth context to `/Consent` in `civiti_auth_consent_ctx`, a cookie encrypted with Data Protection. It is `HttpOnly`, limited to `Path=/Consent`, valid for 10 minutes and used once. The exception is a blocked admin request (§7): the page rewrites the cookie with the block set and keeps it until Deny or expiry. A nonce in the form ties each submit to its cookie, so two tabs can't approve each other's client.

**It must stay `SameSite=Lax`.** Browsers decide whether to send a `SameSite` cookie from the site that started the navigation, and a same-site redirect partway through doesn't reset that. Every real consent flow starts elsewhere: claude.ai's Connect button, or Google → Supabase → `/supabase-callback`. Under `Strict`, the cookie never reaches `/Consent`, and every first-time consent fails with "Consent context missing or expired". That was the regression fixed in #161. `Lax` still withholds the cookie from cross-site POSTs, so the Approve and Deny submits stay protected, on top of the antiforgery token and the nonce. The session and PKCE cookies are `Lax` for the same reason.

### Copy ownership

Engineering owns the scaffold, the string keys, and the layout. **Final copy, in particular the privacy notice, is owned by product/legal.** The notice in production is still labelled as a placeholder, and it tells users they can revoke access in their account settings, which they can't yet (see §10 and §11).

## 8. Scopes

| Scope | Grants |
| --- | --- |
| `civiti.read` | Read-only citizen tools. |
| `civiti.write` | Citizen write tools. |
| `offline_access` | Issue a refresh token. |
| `civiti.admin.read` | The admin read tools. Issuable to the allow-listed `claude-ai-admin` and `claude-code` clients for Supabase `admin` users whose MCP admin access is switched on; using it needs that access on too, checked on every call (§9). |
| `civiti.admin.write` | The admin propose/confirm tools, on the same terms as `civiti.admin.read`. The two are independent. |

Civiti.Auth's metadata and `/mcp`'s protected resource metadata advertise `civiti.read`, `civiti.write` and `offline_access` (the AS) or the first two (`/mcp`). The admin scopes are deliberately not there, because every citizen connector would then request them and have them stripped. They are advertised only by the admin connector, `/mcp/admin` (§9).

`Civiti.Mcp` enforces scopes in the tool handlers, not in endpoint policies. `/mcp` only requires an authenticated principal; each tool then calls `IMcpCitizenContext`, which reads the validated token's scope claims with no additional lookups and returns a structured error if the scope is missing.

> *Notation:* later sections use `civiti.admin.*` in prose as shorthand for "both `civiti.admin.read` and `civiti.admin.write`". **The string `civiti.admin.*` is never a literal scope value.** OpenIddict matches scopes by exact equality — allow-list rows, DCR requests, token claims, and enforcement checks always use the fully-qualified scope names.

## 9. Admin-specific hardening

The admin tools are built (see [`tool-inventory.md` §3](tool-inventory.md#3-admin-tools)). A token carries an admin scope only when all of these hold:

1. **The client is an allow-listed entry flagged for admin access**, `claude-ai-admin` or `claude-code`. DCR clients never are, and `AdminScopeFilter` strips the scopes from anything else. It also requires the `admin` role, at `/authorize`, on the consent page and on every refresh.
2. **Its callback passes `/authorize` and `/token`.** `claude-ai-admin` is registered on exactly `https://claude.ai/api/mcp/auth_callback`; `claude-code` on any loopback host and port.
3. **The client asks for the admin scopes.** Claude requests the `scope` named in a `401` challenge, otherwise the protected resource metadata's `scopes_supported`. `/mcp` names neither, so citizen connectors are unchanged. `/mcp/admin` is the same MCP server with its own metadata (`/.well-known/oauth-protected-resource/mcp/admin`, `resource` = the `/mcp/admin` URL), and its `401` names the four Civiti scopes plus `offline_access`, so a client that requests exactly that list still gets a refresh token.

So an admin adds a second connector at `/mcp/admin` with `claude-ai-admin` as its client id (claude.ai's "Your own OAuth client"), or `claude mcp add --client-id claude-code` in Claude Code. The README's [Connecting as an admin](../README.md#connecting-as-an-admin) has the steps. A claude.ai connector also reaches Claude Desktop, mobile and Claude Code signed in with a claude.ai account, because claude.ai holds its tokens. Tokens keep the fixed `civiti-mcp` audience whichever `resource` the client sent, so they work on both endpoints, and a token without an admin scope simply sees no admin tools on `/mcp/admin`.

**What the client id does and doesn't protect.** `claude-ai-admin` is public, like every client id. The code can only be delivered to claude.ai, which pairs it with the PKCE verifier of the flow it started, so the tokens land in the Claude account that started the flow. The remaining risk is a forwarded link: someone starts the flow in their own Claude account and gets an admin to sign in and approve it. So no code for an admin scope, and no code at all for `claude-ai-admin`, is issued on remembered consent: every one needs the user to approve that exact request on the consent page (§7), which warns to approve only a connection they started themselves. Without this, an admin who had approved the admin connector once would have no page to see, and a forwarded link would be approved silently, with or without the admin scopes in it. No admin code is issued while the admin's opt-in below is off, and the two-step confirm, the audit trail and the kill-switch bound what such a token could do.

What a call has to pass is unchanged from the design, item by item:

1. **Opt-in per admin.** An admin's access must be switched on in the `McpAdminAccess` table. No row means off. It is set through Civiti.Api, never through MCP.
   - **Endpoint:** `PUT /api/admin/users/{supabaseUserId}/mcp-admin-access` with `{"enabled": true|false}`; `GET` reads it.
   - **Who may change it:** an admin can switch it on only for themselves, so nobody is opted in to agent-driven moderation by someone else. Any admin can switch anyone's off.
   - **Where:** on civiti.ro, Admin → Asistent AI (`/admin/asistent-ai`) switches it through this endpoint. The endpoint still works directly, with the admin's own Supabase access token.

   *Deviation:* the design put this on `UserProfile.McpAdminAccessEnabled`. On Railway, Civiti.Mcp and Civiti.Auth can go live before Civiti.Api has migrated; on 2026-11-21 both were live about 40 seconds earlier. A new `UserProfiles` column would break every profile query in those hosts for that window, sign-in included. A new table only affects the admin gate, which then fails closed.

   **Switching access off is the kill-switch.** It takes effect at once in two ways:
   - **The gate.** `IMcpAdminContext` in Civiti.Mcp reads the switch from the database on every admin tool call, so the very next call is refused even though issued access tokens stay valid for up to 15 minutes.
   - **Revocation.** The same request revokes all of that user's admin-capable MCP access. `McpAdminSessionRevoker` finds every still-valid OpenIddict authorization of the user that carries an admin scope, then revokes it together with all of its tokens (`RevokeByAuthorizationIdAsync`). It also stamps the matching `McpSessions` rows revoked with reason `mcp_admin_disabled`.
     - **Why authorizations:** revoking the one refresh token an `McpSessions` row points at isn't enough. That row is kept per user and client, so a second sign-in from the same client starts a second token chain the row no longer links to. Each code grant has its own authorization, and rotated refresh tokens keep its id, so revoking the authorization ends every chain.
     - **Hosting:** Civiti.Api registers OpenIddict Core (`AddOpenIddict().AddCore().UseEntityFrameworkCore()` over the shared `CivitiDbContext`) for the managers this needs. No OpenIddict server or validation runs there.

   **Switching access on from off is a full reset of the user's admin connections.** Without it, a grant approved while access was off, for example from a forwarded link, or one approved before an earlier switch-off, would start working the moment access was switched on, because the sweep spares everyone who is opted in. Two parts:
   - **Refresh tokens.** Before it stores "on", the request revokes every admin-scoped authorization and session the user holds, through the same revoker, with reason `mcp_admin_enabled_reset`. If the revoke fails, nothing is stored and access stays off.
   - **Access tokens.** Revoking doesn't end them (§10). Storing "on" stamps `McpAdminAccess.UpdatedAt`, and the gate refuses an admin-scoped token whose `iat` is earlier, with `connected_before_switch_on`. `iat` has whole-second precision, so a token from the same second as the switch-on is refused too; nobody switches on and finishes connecting that fast. `iat` comes from Civiti.Auth's clock and `UpdatedAt` from Civiti.Api's; both are NTP-synced, and the skew is far below the time an admin needs to connect. A token without `iat` is refused (`missing_issued_at`). The column already existed, so this needs no migration.
   - **Switching on when it's already on writes nothing.** It revokes nothing and keeps `UpdatedAt`, so a repeated call doesn't end the admin's live connections. A switch-off racing it wins.

   The admin connects after switching on.

   **`/authorize` refuses admin codes while access is off.** Right before it issues a code, `/authorize` refuses with `access_denied` ("MCP admin access is switched off for this account.") when the grant includes an admin scope and the user's access is off, and logs the `sub` and client id. It refuses; it never strips the admin scopes. This is the authoritative check, and it also covers access switched off between Approve and the code. The consent page's blocked state (§7) only explains it. Neither `AdminScopeFilter` nor the refresh path reads the opt-in.

   **One opt-in test.** The sweep, switching on, the consent page and `/authorize` all use `McpAdminAccessQueries.OptedInSupabaseUserIds`: a live, non-deleted profile with an enabled `McpAdminAccess` row. Civiti.Auth reads it through `IMcpAdminAccessReader.IsEnabledForSupabaseUserAsync`. So none of them can let through a grant another would revoke.

   **The five-minute sweep** in Civiti.Auth also revokes the admin-capable access of anyone not opted in, through the same revoker. It finds admin-scoped authorizations directly in OpenIddict's table as well as through `McpSessions`, because a session row's scopes are replaced on each sign-in, so a later citizen-only sign-in would hide an earlier admin grant. That covers anything that bypassed the endpoint, such as a direct database change or a deleted profile. The check reads only the database, so it runs on every pass, including those the `SUPABASE_SERVICE_KEY` guard skips.
2. **Stricter rate limits.** Proposals and confirms are each limited to 10 a minute and 60 an hour per admin, in process. Civiti-MCP runs one replica.
3. **Two-step confirm.** No tool changes an issue in one call (tool-inventory §3.2).
   - A proposal records the issue's `updatedAt`. The confirm passes it to `AdminService`, which applies the decision only if the issue is still that version, inside the conditional update that claims it.
   - The confirm re-runs the full gate, works once, only for the admin who proposed, within 5 minutes.
   - The tool descriptions tell the agent to confirm only after the human says yes in a later message. The server can't tell turns apart, so that part is guidance, not enforcement.
4. **Content quarantine.** Every free-text field the admin tools return comes back in the untrusted-content envelope, including lists of strings, and the author's and admins' emails and phone are left out.
5. **Audit.** Every MCP decision goes through the normal `AdminActions` path. It also gets an `AdminActionOrigins` row with source `mcp`, the OAuth client id when the token carries one, and the proposal's id; that is a separate table for the same deploy-order reason as item 1. **Not built:** the email to the admin after each admin-scoped call.

## 10. Revocation

- **By the client:** `POST /revoke` (RFC 7009). OpenIddict revokes the token, and `McpSessionRevokeHandler` sets `McpSessions.RevokedAt`. Discovery lists only confidential-client methods for this endpoint, so a client that reads that list strictly may not call it.
- **Automatic:**
  - On refresh, if the Supabase user is gone or banned, the refresh is denied. A changed role updates the claim and strips admin scopes.
  - The 5-minute sweep revokes sessions carrying admin scopes when the user is gone, banned, or no longer `admin` (§4), or hasn't switched on MCP admin access (§9).
- **By an admin:** switching a user's MCP admin access off revokes their admin-scoped sessions at once (§9). It ends whole sessions, citizen scopes included. An admin switching their own access on from off revokes the same, so grants made while it was off can't refresh either.

**Revoking stops refreshes, not access tokens.** `Civiti.Mcp` validates JWTs without calling `Civiti.Auth`, so an issued access token keeps working for up to 15 minutes.

**Not built:** a "Connected AI Assistants" page for users, and automatic revocation of citizen sessions on `UserProfile` soft-delete; the sweep revokes a deleted user's admin-scoped sessions only. Removing a connector in a client doesn't necessarily call `/revoke`, so today a user has no Civiti-side way to end a session.

## 11. Open questions

1. **Revocation for users.** The consent notice promises revocation in account settings, but no such page exists in `civiti-web`, and `Civiti.Api` exposes no MCP session data for one to read.
2. **Privacy notice.** The production text is still a placeholder awaiting product/legal review (§7).
3. **CIMD (Client ID Metadata Documents).** It would spare admins typing the `claude-ai-admin` client id. It first needs admin scopes bound to the `/mcp/admin` resource. Civiti ignores the RFC 8707 `resource` parameter and pins every token's audience to `civiti-mcp`, and the same tools are served on `/mcp` and `/mcp/admin`. With one shared claude.ai client id, nothing would then keep admin scopes off a citizen connector. A separate decision.

## 12. Resolved decisions (log)

- **2026-12-15** — **Switching MCP admin access on could activate a grant approved while it was off.**
  - **The hole.** `AdminScopeFilter` doesn't read the opt-in, so an admin whose access was off could approve a forwarded `claude-ai-admin` link and the code carried admin scopes. If they then switched access on within five minutes, the sweep, which spares everyone opted in, never revoked the grant, and the per-call gate passed. The opt-in no longer came before the approval; it only decided whether an earlier approval started working. Switching on needed curl until now; the civiti.ro page makes it two clicks.
  - **Fixes.**
    - Switching on from off revokes the user's admin grants before storing "on" (§9).
    - `/authorize` refuses an admin code with `access_denied` while access is off, right before issuing it (§9).
    - The consent page shows a final blocked state for such a request, sticky for that consent context, with no retry in the same flow (§7).
    - The sweep, switching on, the consent page and `/authorize` share one opt-in query.
    - Admin gate refusals say what to do next and name civiti.ro → Admin → Asistent AI. `whoami` returns no account identifiers, and shows the gate's verdict only to a token that carries an admin scope.
  - **Rejected: stripping the admin scopes at `/authorize` or on the consent page.** A forwarded admin-connector link would still give whoever started it a citizen grant, which the sweep never revokes because it only matches admin-scoped grants. On `claude-code`, which isn't a shared-relay client, a remembered citizen consent would then issue that code with no page at all. Doing it in `AdminScopeFilter` would also run on every refresh, where a brief switch-off or database error would drop admin scopes from a live session for good.
  - **Rejected: an information-only consent notice** that kept Approve and said the connection would close within minutes. It describes the attack's own order, approve and then switch on, and the grant survived that.
  - **Access tokens already issued.** Revoking on switch-on stops refreshes, not access tokens, which stay valid for up to 15 minutes. The gate therefore also refuses an admin-scoped token issued before the latest switch-on, comparing its `iat` with `McpAdminAccess.UpdatedAt` (§9). That column already existed, so there is no migration and no deploy-order risk. Switching on when already on no longer rewrites the row, so the time marks the latest switch-on from off. `whoami` logs each admin-scoped check it refuses, so polling it for the switch leaves a trace.
  - **Unchanged:** `AdminScopeFilter`, its call sites, `IgnoreScopePermissions()`, the token and refresh path, and the sweep's rules.

- **2026-12-14** — **A route to the admin scopes: the admin connector.**
  - **Discovery.** `/mcp/admin` serves the same MCP server with its own protected resource metadata, and its `401` names the four Civiti scopes plus `offline_access`, so Claude requests them and still gets a refresh token. `/mcp` and the AS metadata are unchanged, so citizen connectors never ask for admin scopes.
  - **Client.** A new allow-list entry, `claude-ai-admin`, on the claude.ai callback and flagged for admin access, entered in claude.ai's "Your own OAuth client". claude.ai connectors also reach Desktop, mobile and Claude Code with a claude.ai login.
  - **`localhost`.** The loopback matcher accepts `localhost` as well as `127.0.0.1` and `::1`, for DCR and allow-listed clients alike. That lets Claude Code sign in, to `/mcp` with DCR and to `/mcp/admin` with `--client-id claude-code`, and closes the Claude Code item of #169.
  - **Removed:** the admin flag on `claude-desktop`, whose loopback entry no real Desktop flow uses.
  - **Consent page:** remembered consent no longer covers admin scopes or the shared-relay clients; Approve sets a one-time `FreshApproval` bound to that request, and the page warns about forwarded links whenever that applies (§7).
  - **Scope names:** `AdminScopeFilter` now drops every scope name outside its known set, and `Civiti.Mcp` no longer trims scope names. This closed a pre-existing hole: a whitespace-prefixed admin scope passed the filter as an unknown name and was read as admin by `Civiti.Mcp` (§6).
  - **Unchanged:** the admin rule in `AdminScopeFilter`, its call sites, `IgnoreScopePermissions()` and the DCR scope ceiling.

- **2026-12-14** — **Admin tools built, behind a gate no client can reach yet.**
  - **The gate.** `IMcpAdminContext` requires the admin scope, the `admin` role claim and MCP admin access switched on, read from the database on every call.
  - **The opt-in.** It lives in a new `McpAdminAccess` table instead of a `UserProfiles` column, and the audit origin in `AdminActionOrigins` instead of `AdminActions` columns. The reason is that Railway deploys Civiti.Mcp and Civiti.Auth alongside, and sometimes before, the migrating Civiti.Api.
  - **The kill-switch.** It is Civiti.Api's `PUT /api/admin/users/{supabaseUserId}/mcp-admin-access`, sharing `McpAdminSessionRevoker` with the sweep.
  - **Confirm safety.** `AdminService`'s approve, reject and request-changes gained an optional `ExpectedUpdatedAt`, checked inside their conditional claim, and reject gained a claim it never had. Without them a confirm could land on an owner edit made after the proposal.
  - **Not changed:** the allow-list, `AdminScopeFilter` and discovery, as decided. So no client could obtain the admin scopes yet; the admin connector entry above opened the route.

- **2026-04-21** — Split `Civiti.Auth` from `Civiti.Mcp` (AS vs RS per RFC 9728).
- **2026-04-21** — Do not persist Supabase refresh tokens. `Civiti.Auth` is the identity edge; we re-validate the Supabase user on Civiti-side refresh via the Admin API and forget.
- **2026-04-21** — Allow-list only for v1; Dynamic Client Registration endpoint is not exposed. *(Superseded later the same day — see DCR entry below.)*
- **2026-04-21** — OpenIddict is the AS and token-validation stack.
- **2026-04-21** — **Anonymous MCP surface in scope for v1 via a dedicated `/mcp/public` endpoint.** (Supersedes an earlier "out of scope" decision made the same day.) Rationale: the Civiti REST API already exposes an anonymous public surface (issue list/detail, authority directory, `email-sent` counter); the MCP path must mirror it for parity. Concrete use case: an AI agent helping a non-signed-up user browse issues, draft a petition email, and bump the email-sent counter — the petition itself is still citizen-originated from their own inbox. Sibling endpoint, IP-based rate limiting, no session or OAuth flow. Tool list defined in [`tool-inventory.md` §1](tool-inventory.md#1-public-anonymous-tools). Everything else in this document applies to the authenticated `/mcp` endpoint only.
- **2026-04-21** — **Token format: JWT access (15 min) + opaque rotating refresh (30 d).** JWT access → zero DB round-trip in `Civiti.Mcp` (validates via JWKS). Opaque refresh → server-side revocation is immediate. Industry default; one config switch in OpenIddict. *(Corrected by the 2026-11-05 entry: the switch was never enabled.)*
- **2026-04-21** — **Device Authorization Grant (RFC 8628) deferred.** All v1 allow-listed clients support browser redirect (loopback or claimed URL scheme). Add if and when a client that cannot open a browser is onboarded.
- **2026-04-21** — **Admin scopes (`civiti.admin.*`) restricted to `claude-desktop` and `claude-code` in v1.** Enforced via `allowsAdminScopes` flag on allow-list entries (§6). Other clients get the flag on a case-by-case review. Easy to expand; expensive to walk back once an admin has granted a wider client admin access.
- **2026-04-21** — **Consent-screen copy ownership: product/legal.** Engineering ships the scaffold; the GDPR notice wording is a compliance artefact, not an engineering decision. Blocking item for v1 launch.
- **2026-04-21** — **Supabase auth webhooks for push-based revocation deferred.** Refresh-time re-validation (~every access-token TTL for active users) plus the 5-minute background sweep for admin-scoped sessions (§4) bound the stale-state window acceptably for v1. Revisit if (a) stale-admin windows become a compliance concern, (b) Supabase offers webhooks with auth acceptable to our threat model, or (c) we observe refresh-time latency becoming user-visible.
- **2026-04-28** — **v1c PR 1: JWT-only validation on Civiti.Mcp** (no introspection, no shared OpenIddict.Core dependency on the Mcp host). Refresh-token revocation propagates to access tokens within the 15-min access-token TTL — acceptable for citizen reads. Admin scopes get stronger guarantees via the refresh-time re-validation and the 5-min sweep on Civiti.Auth (see §4); they don't need RS-side introspection on top. If a future tool surfaces a stricter latency requirement, switch on OpenIddict introspection without touching tokens.
- **2026-04-28** — **Two env vars carry the trust boundary on Civiti.Mcp.** `CIVITI_AUTH_ISSUER` is the authoritative AS URL (drives JWKS fetch + `iss` check); `CIVITI_MCP_PUBLIC_ORIGIN` is the canonical scheme+host this Mcp deploy is reachable on (drives the `resource` value in the RFC 9728 discovery doc and the `resource_metadata` parameter in WWW-Authenticate). Mirrors the same `CIVITI_AUTH_PUBLIC_ORIGIN` defense Civiti.Auth uses against spoofed Host headers — never trust `Request.Host`.
- **2026-04-21** — **Dynamic Client Registration enabled with guardrails.** (Supersedes the earlier "DCR off" decision made the same day.) Rationale: every practical remote-MCP deployment uses DCR because clients expect it, and with the UX worked out end-to-end a Civiti user pasting the MCP URL into Claude Desktop must not also have to paste a `client_id`. Safety shifts from "who can register" to "what redirect URIs are accepted and what scopes can be granted". Policy (§6): loopback-only redirect URIs (RFC 8252), per-IP rate limit on `/register`, DCR-registered clients capped at `civiti.read` + `civiti.write` (never admin), admin scopes stay gated on the pre-registered allow-list via `allowsAdminScopes`, consent screen displays a Verified/Unverified badge.
- **2026-11-05** — **Persist the OpenIddict keys; refresh tokens are self-contained, not reference tokens.** The 2026-04-21 token-format entry assumed `UseReferenceRefreshTokens()`, which was never enabled, so refresh tokens were encrypted with an ephemeral key and every Civiti.Auth restart signed out every MCP client (seen in production as `invalid_grant` / ID2004 a minute after a deploy). The keys now load from `OIDC_SIGNING_KEY` and `OIDC_ENCRYPTION_KEY`, required outside Development. Reference tokens stay off: they would not have fixed this, because the stored payload is still encrypted with the same key (a refresh after restart with reference tokens on and ephemeral keys was still rejected), and revocation already works through the `OpenIddictTokens` status row.
- **2026-11-06** — **Reconciled this document with the running code.** Changes that had shipped without being recorded here: DCR also accepts the claude.ai relay callback, not only loopback URIs; consent is all-or-nothing, with no toggles or remember checkbox; the refresh-token lifetime slides rather than being absolute. Planned work that has not shipped is now marked as such: the admin hardening in §9, the "Connected AI Assistants" page, expiry tracking on `McpSessions`, and introspection.
