# Civiti.Mcp — Tool, Resource, and Prompt Inventory

> **Status:** Living document. Section numbers are stable; new sections
> append to §8+.
> Last revision: 2026-12-14 — added `update_issue` and `update_issue_status` (§2.2) and
> their error reasons (§2.3). Earlier: 2026-11-06 rebuilt §1 and §2 from
> `Civiti.Mcp/Tools/*.cs` and marked §3–§6 as designed but not built.

**32 tools are live**: 23 public and citizen tools in §1 and §2, and 9 admin tools in §3. There are no MCP resources or MCP prompts; §4–§6 keep that design for later phases.

`scripts/check-mcp-tool-inventory.py` runs in CI and fails when the §1 and §2 tables stop matching the code. For URLs, auth and rate limits, see the [technical reference](../README.md).

## Guiding principles

1. **Curated, not exhaustive.** A small set of well-named tools with strong
   descriptions outperforms a 1:1 mirror of the REST API. Agents struggle
   when two tools overlap.
2. **Tools wrap services, not endpoints.** Each handler calls an existing
   method on `Civiti.Application` so business rules and moderation are
   identical to the REST path. No logic duplication.
3. **No tool returns raw DB entities.** Responses are DTOs, and user-supplied
   strings are wrapped as untrusted content (see §2.3).
4. **Public tools mirror the public REST surface exactly.** If the REST
   endpoint is anonymous, its MCP counterpart is anonymous on the same
   terms (filters and public-fields-only filtering).

## Endpoints

Both mounts serve the same MCP server. `tools/list` returns the 23 public and citizen tools on each, plus the 9 admin tools when the token carries an admin scope (§3). What differs is what a call can do:

- **`/mcp/public`** needs no token. Public tools work. Authenticated tools are listed, but calling one returns `{ok: false, reason: "unauthenticated"}`.
- **`/mcp`** needs a bearer token on every request, including `tools/list`. Without one it returns `401`. See [`auth-design.md`](auth-design.md).

The table columns in §1 and §2 mean:

| Column | Values |
| --- | --- |
| Endpoint | **Public**: works anonymously, on either mount. **Authenticated**: needs a token, so in practice `/mcp`. |
| Scope | The scope the handler checks. `none` means it checks nothing. |
| Access | **Read** or **Write**, as seen by the caller. |

## Rate-limit classes

**Only `write.admin` is built**, in process and per admin (§3.2). Every other call counts against one shared limit per source IP; see [Rate limits](../README.md#rate-limits) for what runs today. Per-user limits are tracked in #118. The rest of the table is the design.

| Class | Per-session | Per-user (global) | Notes |
| --- | --- | --- | --- |
| `read.public` | — | — | **30 / min per source IP.** Anonymous tools on `/mcp/public`. No user or session context. |
| `read.cheap` | 60 / min | 300 / min | Profile/leaderboard reads, cached. |
| `read.search` | 20 / min | 120 / min | Authenticated search, hits DB harder. |
| `write.citizen` | 6 / min | 20 / hour | Issue creation, voting, comments. |
| `write.admin` | 10 / min | 60 / hour | Approve/reject. Two-step confirm required. |
| `ai.claude` | Shared budget with REST `/enhance-text` (10 / min / user). | — | Runs through `ClaudeEnhancementService`. |

## 1. Public (anonymous) tools

**Intent:** let an AI agent browse civic data and help a non-user draft a petition email without requiring signup. The citizen still composes and sends the petition from their own inbox; Civiti only counts it via `mark_email_sent`. This mirrors how the Civiti web UI works for unauthenticated visitors.

| Tool | Endpoint | Scope | Access | Purpose |
| --- | --- | --- | --- | --- |
| `search_issues` | Public | none | Read | Search publicly visible issues, with paging, filters and sorting. |
| `get_issue` | Public | none | Read | Get the full details of one issue. |
| `list_authorities` | Public | none | Read | List active local authorities, by city or district. |
| `get_categories` | Public | none | Read | List the issue categories with their Romanian labels. |
| `get_leaderboard` | Public | none | Read | Rank contributors by points, issues, resolved issues or votes. |
| `mark_email_sent` | Public | none | Write | Add one to an issue's public petition-email counter. |
| `whoami` | Public | none | Read | Check the connection: `authenticated`, the token's known Civiti `scopes` and, only for an admin-scoped token, `admin` with `toolsAvailable`, `reason` and `message` from the admin gate. Returns no account identifiers (no `sub`, role, issuer or audience, #116). |

### Parameters worth knowing

- `search_issues`: `page`, `pageSize` (1–100, default 12), `category`, `urgency`, `status` (comma-separated, default `Active`), `district`, `address`, `sortBy` (`date`, `emails`, `votes` or `urgency`; default `date`), `sortDescending` (default `true`). An unrecognised `category`, `urgency` or `status` is ignored rather than rejected.
- `get_leaderboard`: `period` (`all`, `week`, `month` or `year`; default `all`), `category` (`points`, `issues`, `resolved` or `votes`; default `points`), `limit` (1–50, default 50).
- `list_authorities`: `city`, `district`.

### Behaviour and safety

- `search_issues` only returns `Active` and `Resolved` issues, whatever `status` asks for. `get_issue` does the same for anonymous calls, but with a token it also returns the caller's own issues in any status. These rules live in `IssueService`, so REST and MCP can't drift apart.
- With a token, `search_issues` and `get_issue` also hide content from users the caller has blocked and add `HasVoted`. Anonymous calls get neither.
- `mark_email_sent` is the only anonymous write, and it behaves the same on both mounts: it bumps the counter and nothing else, with no activity row or points, even with a token. It only accepts `Active` issues and allows one call per IP, per issue, per hour. The client IP comes from the proxy-trust middleware in `Program.cs`.

## 2. Citizen tools

### 2.1 Read

| Tool | Endpoint | Scope | Access | Purpose |
| --- | --- | --- | --- | --- |
| `get_my_profile` | Authenticated | `civiti.read` | Read | Get the user's Civiti profile. |
| `get_my_gamification` | Authenticated | `civiti.read` | Read | Get the user's points, level, badges, achievements and streak. |
| `list_my_issues` | Authenticated | `civiti.read` | Read | List the issues the user created, filtered by status and sorted by date, status or emails. |
| `list_my_activity` | Authenticated | `civiti.read` | Read | List activity on issues the user follows. |
| `list_my_blocked_users` | Authenticated | `civiti.read` | Read | List the users this user has blocked. |
| `generate_petition_body` | Authenticated | `civiti.read` | Read | Compose a Romanian petition email body for an existing issue the caller can see. |

**`generate_petition_body` belongs to the issue flow, not to petition writing.** It backs the starter email on an issue's page in the web app. Petitions are written by the `civiti-petitions` skill, which will be hosted at `https://civiti.ro/skills/civiti-petitions/SKILL.md` once civiti-web#84 lands.

The tool composes the body with Claude and falls back to a fixed template if Claude is unavailable. Results are cached per issue for 24 hours by default, and `regenerate=true` asks for a fresh wording. Fresh compositions are limited to 10 per minute per user; cached results don't count.

### 2.2 Write

| Tool | Endpoint | Scope | Access | Purpose |
| --- | --- | --- | --- | --- |
| `create_issue` | Authenticated | `civiti.write` | Write | Create an issue, which waits for admin approval before it is public. |
| `update_issue` | Authenticated | `civiti.write` | Write | Edit one of the user's own issues and send it back for admin approval. |
| `update_issue_status` | Authenticated | `civiti.write` | Write | Cancel, resolve or re-open one of the user's own issues. |
| `update_my_profile` | Authenticated | `civiti.write` | Write | Update the user's display name, photo URL, county, city or district. |
| `vote_on_issue` | Authenticated | `civiti.write` | Write | Add or remove the user's vote on an issue. |
| `add_comment` | Authenticated | `civiti.write` | Write | Comment on an issue, or reply to a comment. |
| `vote_on_comment` | Authenticated | `civiti.write` | Write | Mark a comment as helpful, or remove that mark. |
| `report_content` | Authenticated | `civiti.write` | Write | Report an issue or a comment to the moderators. |
| `block_user` | Authenticated | `civiti.write` | Write | Hide another user's content from this user. |
| `unblock_user` | Authenticated | `civiti.write` | Write | Remove a user from the block list. |

**`update_issue`** wraps `IIssueService.UpdateIssueAsync`, the same path as `PUT /api/user/issues/{id}`, with one difference: it takes only the fields that change.

- It reads the issue, builds the full request from the stored values with `UpdateIssueRequest.FromCurrent`, overwrites what the caller passed, and sends that. An omitted field keeps its value. An empty string clears `desiredOutcome` or `communityImpact`, and an empty list clears `photoUrls` or `authorities`.
- `expectedUpdatedAt` is required and must be the `updatedAt` the caller read, from `get_issue` or `list_my_issues`. The tool never substitutes the value it just loaded, so an edit made on stale data is rejected with `edit_conflict` instead of overwriting what changed.
- Editing an `Active` issue takes it off the public site until an admin approves it again. Votes and the petition count are kept. The tool description tells the agent to show the change and get the user's confirmation first.
- Location changes as a unit: `address`, `district`, `latitude` and `longitude` together, or none of them.
- `photoUrls` can only reorder or remove the issue's current photos. There is no upload path over MCP and images aren't moderated, so a new URL is rejected.
- A call that would change nothing, because it passes no field or only the values the issue already has, is refused with `invalid_input`. Saving it would still send the issue back for approval and take an `Active` issue off the site.
- No email goes to the authorities. The edit does announce itself to the admins, through the notification outbox described in the [technical reference](../README.md#operations).

**`update_issue_status`** wraps `UpdateIssueStatusAsync` with `isAdmin` fixed to `false`. It allows `Cancelled` from any non-terminal status, `Resolved` from `Active`, and `Active` from `Resolved`. `Cancelled` is terminal. It takes no resolution photos; those are added in the app.

Both vote tools take `direction` as `up` or `remove`. `add_comment` allows one comment per 10 seconds per user per issue, and rejects identical text repeated within 5 minutes.

### 2.3 Errors, moderation and untrusted content

Tools report expected failures as a normal result with `{ok: false, reason, message}`, so an agent can explain the problem instead of retrying:

| `reason` | Meaning |
| --- | --- |
| `unauthenticated` | An authenticated tool was called without a token. |
| `missing_scope` | The token doesn't carry the scope the tool needs. |
| `missing_subject` | The token has no `sub` claim. |
| `user_profile_missing` | The account has no Civiti profile yet. |
| `moderation_rejected` | Moderation blocked the text. |
| `invalid_input` | A value is outside the allowed list, such as `direction`, or a field breaks the limits the REST API enforces (length, range, count, a valid email). `message` names each field. `create_issue` and `update_issue` check these before calling the service. |
| `not_found` | The issue doesn't exist or the caller can't see it (`generate_petition_body`, `update_issue`, `update_issue_status`). |
| `not_owner` | `update_issue` or `update_issue_status` on someone else's issue. |
| `not_editable` | `update_issue` on an issue whose status doesn't allow edits (`Resolved` or `Cancelled`). |
| `edit_conflict` | `update_issue`: the issue changed since the caller read it. Nothing was saved; read it again and re-apply. |
| `account_deleted` | The caller's account is deleted. Returned by every tool that resolves the caller's profile, which previously surfaced it as a generic tool error. |
| `status_conflict` | `update_issue_status`: the status changed while the request was running. |
| `invalid_transition` | `update_issue_status`: the change isn't allowed from the current status. `message` says why. |
| `rate_limited` | `generate_petition_body` hit the per-user limit. |
| `service_error` | The service refused the operation; `message` says why. |
| `ip_unresolvable` | `mark_email_sent` couldn't determine the client IP. |

`mark_email_sent` puts the service's own error in `reason`, for example `RATE_LIMITED`, and has no `message`. Other failures, such as `add_comment` hitting its limit, come back as a generic MCP tool error (`isError: true`) without the service's message.

`create_issue`, `update_issue`, `update_my_profile` (display name only) and `add_comment` send text through the same OpenAI moderation as the REST API. Moderation lets content through if OpenAI times out or fails, so it reduces abuse rather than guaranteeing a block.

User-supplied strings in tool results, marked `[Untrusted]` on the response DTOs, are returned as an envelope with `value`, `untrusted` and `source` fields rather than as bare strings. See `UntrustedStringConverter` and the [prompt-injection review](../../docs/security/mcp-prompt-injection-review-2026-05-05.md).

## 3. Admin tools

Admin tools let an admin moderate the approval queue from an MCP client. Every one calls `IMcpAdminContext` before anything else, and nothing else in `Civiti.Mcp` grants admin rights. A call passes only when **all** of these hold, checked in this order, and fails closed with the first that doesn't:

| Check | `reason` when it fails |
| --- | --- |
| The request carries a token. | `unauthenticated` |
| The token has the tool's scope, `civiti.admin.read` or `civiti.admin.write`. The two are independent. | `missing_scope` |
| The token has a `sub`. | `missing_subject` |
| The token's role claim is `admin`. | `not_admin` |
| A live Civiti profile matches the `sub`. | `user_profile_missing` |
| That admin's MCP admin access is switched on, read from the database on every call. | `mcp_admin_disabled` |
| The token has an issue time (`iat`). | `missing_issued_at` |
| The token was issued no earlier than the moment access was last switched on. | `connected_before_switch_on` |

The last checks make switching access off, and on again, take effect at once: an issued access token stays valid for up to 15 minutes, but every admin call re-reads the switch and when it was last switched on. See [`auth-design.md` §9](auth-design.md#9-admin-specific-hardening) for the switch and how sessions are revoked.

Each refusal's `message` says what the person can do. The page named in three of them, [civiti.ro/admin/asistent-ai](https://civiti.ro/admin/asistent-ai), is pinned in `McpAdminContext.AdminAccessPageUrl`. No message carries user data.

| `reason` | `message` |
| --- | --- |
| `unauthenticated` | Bearer token required. |
| `missing_scope` | This connection wasn't granted '{scope}'. Admin tools need the separate Civiti admin connector; the steps are at https://civiti.ro/admin/asistent-ai (civiti.ro → Admin → Asistent AI). |
| `missing_subject` | Bearer token has no sub claim. |
| `not_admin` | Admin tools are for Civiti admins only, and this account isn't one. |
| `user_profile_missing` | No active Civiti profile is linked to this account, so the admin tools aren't available. |
| `mcp_admin_disabled` | MCP admin access is switched off for this account. The account's owner can switch it on at https://civiti.ro/admin/asistent-ai (civiti.ro → Admin → Asistent AI), then connect the admin connector again. It can't be switched on from here. |

`whoami` runs the same checks through `IMcpAdminContext.DescribeAsync` and returns the same `reason` and `message`, but only for a token that carries an admin scope.

`tools/list` hides the admin tools unless the token carries an admin scope, so citizens and `/mcp/public` never see them. That is visibility only; the gate above decides every call.

**How an admin reaches these tools.** Through the admin connector, `/mcp/admin`, added with the allow-listed `claude-ai-admin` client id in claude.ai or `--client-id claude-code` in Claude Code. Its discovery asks for the admin scopes, and Civiti.Auth grants them only to those two clients, only to admins, and only while that admin's MCP admin access is switched on. See [`auth-design.md` §9](auth-design.md#9-admin-specific-hardening) and the README's [Connecting as an admin](../README.md#connecting-as-an-admin).

### 3.1 Read

| Tool | Endpoint | Scope | Access | Purpose |
| --- | --- | --- | --- | --- |
| `list_pending_issues` | Authenticated | `civiti.admin.read` | Read | List the issues waiting for moderation, newest change first, with `isReReview` on edits of published issues. |
| `get_pending_issue` | Authenticated | `civiti.admin.read` | Read | Get one issue in full for review, in any status, with its history and, for an edit, the approved version and the changed fields. |
| `get_moderation_stats` | Authenticated | `civiti.admin.read` | Read | Get the calling admin's own moderation numbers. |
| `get_platform_statistics` | Authenticated | `civiti.admin.read` | Read | Get platform-wide numbers for `7d`, `30d`, `90d`, `1y` or `all`. |

They wrap `IAdminService.GetPendingIssuesAsync`, `GetIssueDetailsForAdminAsync`, `GetModerationStatsAsync` and `GetStatisticsAsync`, the same methods as the REST admin endpoints.

- **`list_pending_issues`** sorts by `updatedAt` by default, not by creation date, so an owner's edit of an old issue comes first instead of last. It pages at most 50.
- **`get_pending_issue`** returns everything the web admin shows, resolution photos included, except the author's email and phone and the admins' emails in the history. Those would go to a third-party model with every review, and no decision needs them.
- **Untrusted text.** Every free-text field in these results comes back in the untrusted-content envelope (§2.3), including the photo URLs of an approved snapshot. This is the content being moderated, so it is the likeliest place for a prompt-injection attempt.
- **No `list_reports`.** The design listed it, but no service or REST endpoint lists reports: `IReportService` only creates them. It belongs on REST first.

### 3.2 Write (two-step confirmation)

No admin tool changes an issue in one call. A `propose_*` tool records what would happen and returns it; `confirm_admin_action` carries it out. Text in an issue under review can steer an agent into proposing, but the change needs a second call that the admin asks for after reading the proposal. The confirm tool's description tells the agent to call it only after the user explicitly says yes in a later message. **The server can't tell turns apart**, so that last part is guidance to the agent, not something enforced.

| Tool | Endpoint | Scope | Access | Purpose |
| --- | --- | --- | --- | --- |
| `propose_approve_issue` | Authenticated | `civiti.admin.write` | Write | Propose publishing an issue that is waiting for review. Changes nothing yet. |
| `propose_reject_issue` | Authenticated | `civiti.admin.write` | Write | Propose rejecting an issue that is waiting for review, with the reason sent to the author. Changes nothing yet. |
| `propose_request_changes` | Authenticated | `civiti.admin.write` | Write | Propose asking the author for changes. Changes nothing yet. |
| `confirm_admin_action` | Authenticated | `civiti.admin.write` | Write | Carry out a proposal. |
| `cancel_admin_action` | Authenticated | `civiti.admin.write` | Write | Drop a proposal. |

`bulk_approve` is not offered: one proposal per issue keeps every decision in front of a human.

**Propose.** Each `propose_*` tool takes `expectedUpdatedAt`, the issue's `updatedAt` exactly as `get_pending_issue` returned it. If the issue has changed since, the proposal is refused with `issue_changed`, so a decision is always about the version the admin read. The tool validates its text against the same request DTOs as the REST decision endpoints, then stores a row in `McpPendingAdminActions` with the issue's status and that `updatedAt`. It returns a `pendingActionId`, a summary and the next step. The summary's `whatHappens` sentence is written by the server from fixed text and never contains user content; the issue title, reason and notes are in their own untrusted fields. Approving or rejecting an issue that isn't waiting for review (`Submitted` or `UnderReview`) is refused at once with `issue_not_reviewable`. Requesting changes isn't limited that way, because the service allows it on a published issue too. When the issue has resolution photos, the summary says that requesting changes permanently deletes them.

**Confirm.** It re-runs the full admin gate, so switching access off between the two calls stops the change. Then:

1. It claims the proposal with one conditional update: same admin, not yet confirmed or cancelled, not expired. Of any number of confirms racing on one proposal, exactly one succeeds. A proposal is used up by that claim even if the decision then fails, and the admin proposes again.
2. It calls `IAdminService.ApproveIssueAsync`, `RejectIssueAsync` or `RequestChangesAsync`, passing the `updatedAt` recorded at propose time as `expectedUpdatedAt`. The service applies the decision only if the issue is still that exact version, inside the same conditional update that claims the issue. An owner edit keeps an issue in the queue and only moves `updatedAt`, so this is what stops a decision landing on content nobody read. Every status change moves `updatedAt` too.
3. The decision is recorded through the normal audit path, an `AdminActions` row, plus an `AdminActionOrigins` row with source `mcp`, the OAuth client id when the token carries one, and the proposal's id.

The author is notified as for a web decision, through the notification outbox (see the [technical reference](../README.md#operations)).

**Rules and limits.**

- Only the admin who proposed can confirm or cancel. Another admin gets `pending_action_not_found`, as for an id that doesn't exist.
- Proposals expire after 5 minutes. A proposal that settled or expired more than 24 hours ago is deleted the next time the same admin proposes.
- Propose and confirm are each limited to 10 a minute and 60 an hour per admin. The limit is kept in process, which is exact because Civiti-MCP runs one replica.

| `reason` | Meaning |
| --- | --- |
| `issue_not_reviewable` | Propose: the issue isn't waiting for review. |
| `pending_action_not_found` | No proposal with that id for this admin. |
| `pending_action_expired` | More than 5 minutes passed. Propose again. |
| `pending_action_already_resolved` | Already confirmed or cancelled. |
| `issue_changed` | Propose or confirm: the issue changed after it was read, through an owner edit, another admin's decision or a new report. Nothing was done. Read it again and propose afresh. Retrying a confirm after this says the earlier one did not apply. |
| `rate_limited` | Over the per-admin limit. |

### Pending-action storage

Proposals live in PostgreSQL, not in memory, so a proposal survives a restart or a deploy between the two calls.

```
McpPendingAdminActions
────────────────────────────────────────────────────────────────
Id                   uuid          PK
AdminUserProfileId   uuid          FK → UserProfiles (the admin who proposed)
AdminSupabaseUserId  text
ClientId             text          (nullable) OAuth client of the proposal
ActionType           int           1 approve | 2 reject | 3 request_changes
IssueId              uuid          FK → Issues
Reason               text          (nullable) rejection reason / requested changes
Notes                text          (nullable) approval notes / internal notes
ExpectedStatus       int           issue status at propose time
ExpectedUpdatedAt    timestamptz   issue updatedAt at propose time
CreatedAt            timestamptz
ExpiresAt            timestamptz   CreatedAt + 5 min
ConfirmedAt          timestamptz   (nullable) set by the one successful claim
CanceledAt           timestamptz   (nullable)
Outcome              text          (nullable) applied | issue_changed | failed
OutcomeMessage       text          (nullable)
```

There is no `McpSessionId` column, unlike the original design. A stateless JWT doesn't name its session, and the design never required a session match.

## 4. AI-assisted tools

> **Not built.** The only AI-backed tool today is `generate_petition_body` (§2.1).

### `draft_issue_description`

| Field | Value |
| --- | --- |
| Scope | `civiti.read` (writes no data; LLM-budget cost is bounded by the rate limit below) |
| Backing service | `ClaudeEnhancementService.EnhanceAsync(rawText, category)` |
| Input | `rawText`, `category`, `locale?` |
| Output | `{draft: string, suggestedCategory?: string, suggestedUrgency?: string}` |
| Rate class | `ai.claude` — shared budget with REST `/enhance-text` |

Usage note in the tool description: instructs the agent to present the draft to the user for confirmation before calling `create_issue`.

## 5. Resources

> **Not built.** The server registers no MCP resources.

Resources are URI-addressable reads the agent can fetch without spending a tool call.

| URI template | Returns | Endpoint | Requires scope |
| --- | --- | --- | --- |
| `civiti://me` | Current user's profile + gamification summary | `/mcp` | `civiti.read` |
| `civiti://issue/{id}` | Full issue detail | `/mcp` + `/mcp/public` | `civiti.read` on `/mcp`; none on `/mcp/public` (public fields only) |
| `civiti://authority/{city}` | Authorities servicing that city/district | `/mcp` + `/mcp/public` | `civiti.read` on `/mcp`; none on `/mcp/public` |
| `civiti://leaderboard/global` | Top N users globally | `/mcp` + `/mcp/public` | `civiti.read` on `/mcp`; none on `/mcp/public` |
| `civiti://leaderboard/city/{city}` | Top N in that city | `/mcp` + `/mcp/public` | `civiti.read` on `/mcp`; none on `/mcp/public` |
| `civiti://categories` | Enum of categories with localized labels | `/mcp` + `/mcp/public` | none (public) |
| `civiti://admin/pending-queue` | Summary of pending issues | `/mcp` | `civiti.admin.read` |
| `civiti://admin/report-queue` | Open reports summary | `/mcp` | `civiti.admin.read` |

## 6. Prompts (optional, later)

> **Not built.** The server registers no MCP prompts.

MCP prompts are reusable templates the client can offer as commands in its UI. Proposed starter set:

| Prompt | Trigger |
| --- | --- |
| `/civiti-find-and-petition` *(public)* | Walks an anonymous user through `search_issues` → `get_issue` → drafts a petition email → reminds the user to send from their inbox → calls `mark_email_sent`. |
| `/civiti-report-issue` | Walks the authenticated user through `draft_issue_description` + `create_issue`. |
| `/civiti-my-dashboard` | Fetches `civiti://me`, `list_my_issues`, `list_my_activity` and summarizes. |
| `/civiti-review-queue` (admin) | Fetches `civiti://admin/pending-queue` and offers the agent a moderation workflow. |

Prompts are low priority — iterate on them once we see how users actually interact.

## 7. Phased rollout

1. **v0 (public smoke test):** `/mcp/public` endpoint with §1 tools. No OAuth, no session. **Shipped.**
2. **v1 (authenticated read):** `/mcp` endpoint with §2.1 citizen read tools and the OAuth flow against Civiti.Auth. **Shipped.**
3. **v2 (citizen write):** §2.2 citizen write tools. **Shipped**, without `draft_issue_description` or the §5 resources.
4. **v3 (admin preview, gated):** §3 admin tools with the two-step confirm flow. **Built**, reachable through the admin connector (§3).
5. **v4:** Prompts (§6), broader client onboarding beyond the initial allow-list. Not started.

## 8. Open questions

1. **Naming conventions:** `create_issue` vs. `report_issue` vs. `submit_issue`. REST uses "create". Agents read these names directly — which is clearest to an LLM?
2. **Pagination style:** cursor-based (opaque token, ordering stable) vs. take/skip. REST uses take/skip (and we've mirrored it for `search_issues`); agents handle cursor tokens fine, but the divergence from REST adds cognitive load. Recommend: keep take/skip to stay aligned with REST; revisit if we hit ordering-instability bugs in practice.
3. **Bulk tools beyond admin:** is there value in `vote_on_issues (ids[])` for citizens, or does that invite spam? Recommend: no — keep citizen writes one-at-a-time.
4. **City-scoped `get_leaderboard`.** An earlier draft of §1 called for `get_leaderboard(scope: global|city, city?, take)`. The underlying `IGamificationService.GetLeaderboardAsync` exposes `(period, category, limit)` only — there is no city dimension in the service or on the REST endpoint. §1 now mirrors the existing signature. If the city-scoped leaderboard turns out to matter for MCP agents (e.g. "who's leading in Cluj this month?"), add it on the REST side first and then expose the extra filter through the MCP tool — same guiding principle as "public tools mirror the public REST surface exactly".

## 9. Resolved decisions (log)

- **2026-04-21** — **Public (anonymous) MCP surface in scope for v1.** Mirrors the existing public REST endpoints (`GET /api/issues`, `GET /api/issues/{id}`, `GET /api/issues/{id}/poster`, `POST /api/issues/{id}/email-sent`). Exposed on a dedicated `/mcp/public` endpoint with IP-based rate limiting. Petition-sending is still citizen-originated from their own inbox; Civiti only counts via `mark_email_sent`.
- **2026-04-21** — **`search_issues` filter signature aligned with REST.** Filters: `page`, `pageSize` (1–100), `category`, `urgency`, `status` (comma-separated), `district`, `address`, `sortBy`, `sortDescending`. No invented `city`, `county`, or `query` params; if we want those, they go on the REST endpoint first.
- **2026-04-21** — **Rollout order: public first, authenticated second.** Public endpoint is the simpler smoke test (no OAuth dependencies) and validates the transport + service-wrapping shape before we layer auth on top.
- **2026-04-23** — **§1 backing-service references corrected to match the actual `Civiti.Application` surface** (caught during the v0 skeleton audit, ahead of opening the Civiti.Mcp scaffolding PR):
  - `list_authorities` → `IAuthorityService.GetActiveAuthoritiesAsync(city?, district?, search?)` (the earlier `ListForLocationAsync(city, district?)` reference was aspirational; the real method is a superset and we now pass `search: null` from the MCP handler).
  - `get_leaderboard` → `IGamificationService.GetLeaderboardAsync(period, category, limit)`. The earlier `(scope, city?, take)` signature imagined a city dimension that neither the service nor the REST endpoint exposes. City-scoped leaderboards deferred to §8 open question #4; if needed, ship on REST first.
  - `get_categories` → `CategoryLocalization.GetAll()` (static helper in `Civiti.Application.Localization`). No `IStaticDataService` exists; the data is already in a static class. If a second static-data tool lands later, wrap in a service at that point.
- **2026-12-14** — **Admin tools.** The §3 design is built, with these changes:
  - `list_reports` is left out, because nothing lists reports; `bulk_approve` is left out on purpose.
  - The proposal table has no `McpSessionId`, because a stateless JWT names no session.
  - The opt-in and the audit origin are new tables rather than new columns, for the deploy-order reason in [`auth-design.md` §9](auth-design.md#9-admin-specific-hardening).
  - The confirm's "issue unchanged" check is enforced by `AdminService` through a new optional `ExpectedUpdatedAt`.
- **2026-12-14** — **Owner edit tools.** `update_issue` and `update_issue_status` added under `civiti.write`. `update_issue` takes a partial set of fields and merges them onto the stored issue, because the service and REST endpoint replace the whole body and an agent that omitted a field would otherwise blank it. `create_issue` and `update_issue` now validate their input against the request DTOs' own limits, which only Civiti.Api's `AddValidation()` had been checking. Notifications raised by tool calls now reach Civiti.Api through a database outbox; before, they were dropped.
- **2026-11-06** — **Inventory rebuilt from `Civiti.Mcp/Tools/*.cs`, and a CI check added.** Earlier revisions described plans as if they were live. Corrections: every tool is listed on both mounts, and the 14 authenticated ones fail closed on `/mcp/public`; `mark_email_sent` does the same thing on both mounts, so the "enriched when authenticated" variant was never built; `search_issues` sorts by `emails`, not `popularity`; `get_leaderboard` also takes `year`, and its categories are `points`, `issues`, `resolved` and `votes`; the per-class rate limits and the `Source = "mcp"` audit stamp don't exist. The admin, AI, resource and prompt designs stay in §3–§6, marked as not built.
