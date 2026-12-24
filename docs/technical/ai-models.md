# AI models (Claude)

Civiti uses one Claude model for every AI feature, in both backend services:

| Feature | Entry point | Runs in |
|---|---|---|
| Issue text enhancement (`POST /api/issues/enhance-text`) | `ClaudeEnhancementService.EnhanceTextAsync` | Civiti-Server |
| Report draft from photos (`POST /api/issues/draft-from-photos`) | `ClaudePhotoDraftService.CreateDraftAsync` | Civiti-Server |
| Petition drafting (`POST /api/issues/{id}/petition-body`) | `ClaudeEnhancementService.GeneratePetitionBodyAsync` | Civiti-Server |
| MCP `generate_petition_body` tool | same method (see below) | Civiti-MCP |

The web and mobile apps never name a model; they call these endpoints.

Content moderation is separate. It uses OpenAI's `omni-moderation-latest` alias (`OpenAIConfiguration`), which updates itself and is not covered here.

## Where the model is set

The model is set in one place: **`ClaudeConfiguration.Model`** in `Civiti.Infrastructure/Configuration/ClaudeConfiguration.cs`.

| Setting | Where | Current value |
|---|---|---|
| Model | `ClaudeConfiguration.Model` (code only) | `claude-sonnet-5-6` |
| Effort (`output_config.effort`), text features | `ClaudeConfiguration.Effort` (code only) | `medium` |
| Effort, photo drafts | `ClaudeConfiguration.PhotoDraftEffort` (code only) | `low` |
| Thinking | not sent, so the model uses its default (adaptive, scaled by effort) | - |
| Max output tokens, text features | `DefaultMaxTokens`, overridable with `CLAUDE_MAX_TOKENS` | 4096 |
| Request timeout, text features | `DefaultTimeoutSeconds`, overridable with `CLAUDE_TIMEOUT_SECONDS` | 30s |
| Per-user rate limit, text features | `DefaultRateLimitPerMinute`, overridable with `CLAUDE_RATE_LIMIT_PER_MINUTE` | 10/min |
| Max output tokens, photo drafts | `DefaultPhotoDraftMaxTokens`, overridable with `CLAUDE_PHOTO_DRAFT_MAX_TOKENS` | 4096 |
| Request timeout, photo drafts | `DefaultPhotoDraftTimeoutSeconds`, overridable with `CLAUDE_PHOTO_DRAFT_TIMEOUT_SECONDS` | 30s |
| Photo drafts per user per minute | `DefaultPhotoDraftRateLimitPerMinute`, overridable with `CLAUDE_PHOTO_DRAFT_RATE_LIMIT_PER_MINUTE` | 3/min |
| Photo drafts per user per day | `DefaultPhotoDraftDailyLimit`, overridable with `CLAUDE_PHOTO_DRAFT_DAILY_LIMIT` | 20/day |
| Petition cache TTL | `DefaultPetitionCacheHours`, overridable with `PETITION_CACHE_HOURS` | 24h |
| API key | `CLAUDE_API_KEY` env var, set on Civiti-Server and Civiti-MCP | - |

Civiti-MCP has the key too, so `generate_petition_body` calls the same model there as the web app does. Without the key, a service returns the deterministic template and logs a warning at startup.

The model and effort can't be overridden from env vars or appsettings, on purpose. A new model usually needs request changes too, and an env var that swaps only the model is how the code and the model drift apart. `CLAUDE_MODEL` / `Claude:Model` are ignored. If either is still set, both services log a startup warning; delete the variable.

Both services register the Claude stack through `AddClaudeEnhancement` (`Civiti.Infrastructure/Services/Claude/ClaudeServiceCollectionExtensions.cs`), so they always run the same model. Each service logs `Claude AI configured with model: … (effort …)` at startup, which is the quickest way to confirm what production runs. The effort in that line is the one of the text features.

Every request is built in `ClaudeEnhancementService.BuildMessageParameters`; photo drafts use its overload for images, a JSON schema and their own effort. A reply is used only when `stop_reason` is `end_turn` (`ReadCompletedText`). A refusal or a reply cut off at `max_tokens` falls back to the deterministic text instead of being shown or cached.

## How a report sounds

`ReportVoice` holds the rules for the tone of a report: a citizen who reports a problem, not somebody who describes a picture. The photo draft and the text enhancement both include them, so change them there and not in one prompt. What a text may claim is not in there, because it differs: a draft says firmly what the photos show, and an enhanced text stays exactly as sure as the citizen was. After a change, try both features: a text that says less than it should, or claims more than the photos show, is not caught by any test.

## Drafts from photos

The endpoint is described in [`docs/api/endpoints/draft-from-photos.md`](../api/endpoints/draft-from-photos.md). What matters for the model:

- The prompt, the answer schema and the message layout are in `PhotoDraftPrompt`. The photos come first, each after a label (`Imaginea 1:`), then the user's note as a JSON value.
- The answer is JSON that follows a schema (`output_config.format`). The API does not enforce lengths, so `PhotoDraftParser` checks them, and `PhotoDraftTextRules` drops any text with a link, a number plate or a phone number.
- The category follows from the problem type in code (`IssueProblemType.ToCategory`). The model's own category is used only when the problem type is `Other`.
- Effort is `low` because the user waits for the draft and corrects it anyway.
- There is no retry. Any failure gives an empty draft with `usedFallback=true`, never an error.
- Each draft logs its duration, photo count, input and output tokens and stop reason. The photos, the note and the draft are never logged.
- The limits are per user. The total is bounded by the monthly spend limit set in the Claude Console.
- The daily limit is counted in the `PhotoDraftUsage` table. A limit of 0 turns photo drafts off without a deploy of new code; users then get the empty draft.

## Changing the model

1. **Read the migration notes for the new model** (Anthropic's model migration guide). Look for:
   - parameters the new model rejects: thinking types, sampling parameters, prefill, effort levels;
   - default changes: thinking on or off, default effort, `display`;
   - tokenizer changes, which affect `DefaultMaxTokens`;
   - new stop reasons or refusal categories.
2. **Check the SDK.** The project uses the community `Anthropic.SDK` package (`Civiti.Infrastructure.csproj`). Bump it if the new model needs request fields the pinned version can't send.
3. **Edit `ClaudeConfiguration.Model`.** Adjust `Effort`, `PhotoDraftEffort`, `DefaultMaxTokens` and `DefaultPhotoDraftMaxTokens` if the notes call for it, and `BuildMessageParameters` if the request shape changes.
4. **Don't touch the petition cache.** The model is part of the petition content hash, so changing `Model` invalidates every cached petition core automatically.
5. **Test with real Romanian issues.** Try 3-5 issues with short, long and messy descriptions, in both text features, and a few sets of photos, and compare the output with the previous model. The prompts are in Romanian, and tone or length can shift between models.
6. **Watch latency.** Photo drafts log their duration; the server gives up after 30s. The web petition modal gives up after 15s (`AI_TIMEOUT_MS` in the frontend's `email-modal.component.ts`) and falls back to its own template. The server finishes anyway and caches the result.
7. **Update the table above**, then deploy. Both services pick up the change from `master`.

To roll back, revert the commit. There's no env-var switch.

## History

| Date | Model | Effort | Notes |
|---|---|---|---|
| 2026-12 | `claude-sonnet-5-6` | `medium`, photo drafts `low` | Added drafts from photos. The text features send the same requests as before. |
| 2026-12 | `claude-sonnet-5-6` | `medium` | Moved from Sonnet 5.5, same price. Effort raised from `low` to `medium`, the model's own default. No other request changes needed. |
| 2026-11 | `claude-sonnet-5-5` | `low` | Moved from Haiku 4.5. Added effort, a stop-reason check and the model in the petition hash; SDK 5.8.0 → 5.10.0. |
| earlier | `claude-haiku-4-5` | (default) | Could be overridden per service with `CLAUDE_MODEL`. |
