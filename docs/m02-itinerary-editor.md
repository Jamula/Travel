# M02 manual itinerary editor

The trip page lets owners and editors add and edit itinerary entries. Viewers can read entries and their source status but cannot mutate them. The editor is available online; it does not queue itinerary mutations offline. Opt-in offline storage still contains only itinerary titles, kinds, statuses, days and positions.

## Supported fields

| Field | Behavior |
| --- | --- |
| `title` | Required for creation; 1–160 characters after trimming. No control characters or labeled booking references. |
| `kind` | Defaults to `activity`; 1–40 lowercase letters, digits, underscores or hyphens, starting with a letter. Examples: `activity`, `arrival`, `departure`, `transfer`, `hotel`. |
| `status` | `unverified` (default for manual entries), `optional`, `conflicted` or `confirmed`. Explicit confirmation requires a confirmed, fresh source; new manual entries cannot be confirmed. |
| `dateOnly` | `true` for a date-only entry; `false` for timed entries. If omitted, a supplied `localDate` without a start implies `true`. |
| `localDate` | Required for date-only entries; `YYYY-MM-DD`. For timed entries it is derived from the start and time zone; if supplied, it must match. |
| `startsAtUtc`, `endsAtUtc` | Timed entries require a start with an explicit offset (`Z` or `±HH:mm`). The end is optional and cannot precede the start. The API returns UTC. |
| `timeZone` | An IANA zone such as `Asia/Singapore` or `America/New_York`. Required for timed entries; optional for date-only entries. |
| `position` | Nonnegative integer (0–2147483647); if omitted on creation, it follows the highest current position, or starts at 0. |
| `key` | Optional stable creation key (1–64 letters, digits, underscores or hyphens). If omitted, a key is generated. The key is immutable. |
| `revision` | Required for edits; starts at 1. A stale edit returns `409` with `expectedRevision` and `currentRevision`; refresh and retry explicitly. |
| `idempotencyKey` | Optional 1–100 letters, digits, underscores or hyphens, scoped to trip and actor. Retrying an identical mutation returns the saved entry without a new revision; reusing it with a different mutation returns `409`. |

Unknown fields are rejected, including `bookingReference`, `confirmationNumber`, `sourceId`, `sourceReference` and `reservationId`. Provenance, source status and reservation links are read-only and retained on edits. Manual entries use a reserved unverified `manual` source; editing an existing imported or template entry retains its original source. Keys cannot collide with an existing entry ID or key, including before a synthetic import. No private booking references, passenger details, passport information, credentials or protected documents belong in any field.

If a mutation loses its response or receives a server error, the PWA keeps the draft and retries with the same key and payload; a reconnect does not discard that pending retry. The change may already have been saved. Refreshing after a conflict preserves the draft if fresh data cannot be loaded.

## API

- `GET /api/v1/trips/{tripId}/itinerary` lists entries and day groups.
- `POST /api/v1/trips/{tripId}/itinerary` adds an entry (`201`).
- `GET /api/v1/trips/{tripId}/itinerary/{entryIdOrKey}` reads an entry.
- `PATCH /api/v1/trips/{tripId}/itinerary/{entryIdOrKey}` edits supplied fields (`200`). `PUT` is also accepted as a revision-protected edit; omitted fields are preserved.

The editor displays source status and time zone alongside entries. Freshness can change independently of an entry's saved status; a source that is stale or unverified cannot be used to explicitly confirm an entry. The mutation rechecks confirmation and max age atomically; a source at or beyond its max age cannot confirm an entry. An edit that omits `status` preserves a previously confirmed entry even if its source has since become stale. The synthetic `SG-TEST` import is separate and remains owner-only; manual edits survive repeated fixture imports.

When an existing manual or template entry collides with a fixture ID or key, including an exact ID/key pair, the first import returns `409 itinerary_collision` without overwriting any data. An import that already succeeded still retries without duplicating its entries. Entry lookups prefer an exact ID over a key fallback.
