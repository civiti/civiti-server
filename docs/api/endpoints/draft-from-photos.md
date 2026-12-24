# Draft a report from photos

`POST /api/issues/draft-from-photos` suggests the texts and the classification of a report from 1 to 4
photos. Nothing is saved. The user checks and changes the draft, then creates the issue as usual with
`POST /api/issues`.

The app calls it while the user confirms the place, so no address, district or coordinates are
accepted. Authorities depend on the place and come from a separate call, see
[`suggested-authorities.md`](suggested-authorities.md).

---

## Request

Authentication: `Authorization: Bearer <JWT>`. Content type: `application/json`.

```json
{
  "photos": [
    { "mediaType": "image/jpeg", "data": "<base64>" }
  ],
  "note": "E aici de câteva luni."
}
```

| Field | Rule |
| --- | --- |
| `photos` | Required, 1 to 4 |
| `photos[].mediaType` | `image/jpeg`, `image/png` or `image/webp`; the first bytes of the file must match it |
| `photos[].data` | Plain base64, without a `data:` prefix; at most 1 MB (1,048,576 bytes) after decoding |
| `note` | Optional, at most 500 characters |

The whole body can have at most 6 MB (6,291,456 bytes). Photos of about 1024 px on the long side are
enough. The server stops reading at a fifth photo, never downloads a photo from a URL, and ignores fields it
does not know.

## Response 200

```json
{
  "isCivicIssue": true,
  "problemType": "illegalParking",
  "category": "transportation",
  "urgency": "medium",
  "title": "Mașini parcate pe trotuar",
  "description": "Mai multe mașini sunt parcate pe trotuar și îl ocupă aproape complet. Trecerea pietonilor poate fi îngreunată.",
  "desiredOutcome": "Solicit eliberarea trotuarului și montarea unor stâlpișori care să împiedice parcarea.",
  "communityImpact": "Pietonii, mai ales părinții cu cărucioare, pot fi nevoiți să meargă pe carosabil.",
  "confidence": {
    "problemType": "high",
    "category": "high",
    "urgency": "medium",
    "title": "high",
    "description": "high",
    "desiredOutcome": "medium",
    "communityImpact": "medium"
  },
  "privacy": {
    "facesVisible": false,
    "licensePlatesVisible": true,
    "photoIndexes": [0]
  },
  "usedFallback": false,
  "warning": null
}
```

Every field is always present.

| Field | Values |
| --- | --- |
| `isCivicIssue` | `true`, `false`, or `null` in a fallback. With `false` the four texts are always `null` |
| `problemType` | `illegalParking`, `abandonedVehicle`, `pothole`, `sidewalk`, `lighting`, `waste`, `greenSpace`, `strayAnimals`, `illegalConstruction`, `trafficSign`, `waterSewer`, `other` or `null` |
| `category` | `infrastructure`, `environment`, `transportation`, `publicServices`, `safety`, `other` or `null` |
| `urgency` | `low`, `medium`, `high`, `urgent` or `null` |
| `title` | At most 150 characters or `null`; usually about 80 |
| `description` | 10 to 2000 characters or `null` |
| `desiredOutcome`, `communityImpact` | At most 1000 characters or `null` |
| `confidence.*` | `low`, `medium` or `high`; `low` for a field that is `null` |
| `privacy.photoIndexes` | Positions in `photos`, from 0, of the photos that show a face or a number plate |
| `warning` | A sentence in Romanian to show to the user, or `null` |

A single field can be `null` in a normal draft: the model was not sure, or the server dropped it because
it was too long or held a link, a number plate or a phone number.

### Category

The server sets `category` from `problemType`, so the same kind of problem always gets the same category:

| `problemType` | `category` |
| --- | --- |
| `pothole`, `sidewalk`, `illegalConstruction`, `waterSewer` | `infrastructure` |
| `waste`, `greenSpace` | `environment` |
| `illegalParking`, `abandonedVehicle`, `trafficSign` | `transportation` |
| `lighting` | `safety` |
| `strayAnimals` | `other` |
| `other` or `null` | the model's own choice |

The table follows the examples on the category cards of the website, for example "Animale abandonate" under
"Altele". When the category comes from the table, `confidence.category` equals `confidence.problemType`.

### From the draft to the issue

`category` and `urgency` use the same names as [`POST /api/issues`](../../api-specification.md) and can be
sent there unchanged. When `urgency` is `null`, leave it out of that request: it does not accept `null`, and
the default is `medium`. `category` is required there, so the user has to choose one when the draft has none.
`problemType` is not part of an issue; it is meant for
[`GET /api/authorities/suggested`](suggested-authorities.md).

### When the AI cannot help

The answer is still `200`, with `usedFallback: true`, `null` in every field above `confidence`, `low`
everywhere in `confidence`, both `privacy` flags `false` with an empty list, and a `warning`. In a
fallback the privacy flags mean "not checked", not "nothing found".

This covers a missing API key, a limit set to 0, a timeout, a refusal, a cut-off or unreadable answer, an
error from the provider, and a daily counter that cannot be read. Without a key, or with a limit of 0, the
fallback comes before the body is read, so an invalid body gets it too.

## Other status codes

| Status | Body | When |
| --- | --- | --- |
| `400` | `{ "error": "…" }` | Invalid JSON or base64, no photos, more than 4, a photo that is empty, too large or of another type, a note that is too long |
| `401` | empty | No valid token, or no profile |
| `403` | `ProblemDetails` with `title` `Account Deleted` | The account is deleted |
| `413` | `{ "error": "The request is larger than 6 MB" }` | The body is over the limit |
| `415` | empty | The content type is not JSON, or it names an unknown charset |
| `429` | `{ "error": "…", "code": "PHOTO_DRAFT_RATE_LIMITED" }` | More than 3 requests within a minute |
| `429` | `{ "error": "…", "code": "PHOTO_DRAFT_DAILY_LIMIT" }` | More than 20 drafts today, in Romanian time |

`error` is in English and meant for developers. Apps should decide by status and `code`.

**Both `429` codes mean "go on without a draft".** The limit per minute is checked first, so a user who has
used up the day can also get `PHOTO_DRAFT_RATE_LIMITED`. An app should not promise that waiting a minute
helps.

The answer can come before all photos are sent, and then the connection may close. An app that is still
sending can see a network error instead of the `429`, so it should treat one the same way: go on without a
draft.

## Limits

Both limits are per user and can be changed with environment variables, see
[`ai-models.md`](../../technical/ai-models.md).

- **Per minute:** a sliding window of one minute, in the memory of each server instance. It is checked
  before the body is read, so every request of a signed-in user counts, also one that is then refused with
  `400`, `413` or `415`.
- **Per day:** the `PhotoDraftUsage` table, one row per user. One SQL statement checks the limit and adds
  one, so parallel requests and several instances cannot pass it.

A draft is counted just before the call to the model and is not given back when the call fails, because a
failed call can still be billed. A request that is refused with `400`, `413`, `415` or `429` is not counted
toward the day.

When the counter itself fails, no draft is made and the user gets the fallback. The daily limit protects
the budget, so the AI step is what stops, not the report.

## Privacy

Photos, notes and drafts are never logged or stored by this endpoint. The log holds the duration, the
number of photos, the token counts and the stop reason. The photos and the note are sent to Anthropic, inline.
