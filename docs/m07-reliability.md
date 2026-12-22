# M07 local reliability and archive groundwork

This is a local API/service foundation, not a live notification integration or rollout. It uses the existing M01/M03 trip membership and M03 archive/restore state; M02 source and itinerary records are read only. No PWA, live provider calls or deployment configuration are included.

## Parent wiring

- `Api.AddTravelApi` registers the service with `services.AddReliability();`.
- `Api.UseTravelApi` maps the endpoints on the authenticated `/api/v1` group with `api.MapReliability();`.
- Apply `infra/d1/migrations/0007_m07.sql` after `0001_m01.sql`, `0002_m02.sql` and `0003_m03.sql`; it does not depend on M04/M05/M06. The production migration list, if separately maintained, needs this filename. The SQLite test gateway applies all migrations in order; M07 tests also explicitly apply 0007.
- Keep M03 `POST /trips/{tripId}/archive` and `POST /trips/{tripId}/restore`; M07 composes `MultiTripService.Lifecycle` and does not replace those endpoints. M07 also exposes `POST /trips/{tripId}/archive/restore` as an explicit archive alias.
- The standalone API registers a background scheduler. It checks for pending due reminders every 30 seconds by default (`Travel:ReminderSchedulingSeconds`; `0` disables it, `1`–`3600` is supported). It calls `ReliabilityService.DispatchDueAsync(null, 100, token)`; the HTTP dispatch is trip-owner-only. Failed delivery remains visible and is retried only by an owner; it is never automatically re-submitted.
- The Azure Static Web Apps managed Functions adapter is HTTP-only. Its process timer is gated off unless `Travel:UnattendedRemindersEnabled=true` is explicitly configured on a supported always-on host; leave it unset or `false` on managed Azure, even when the interval is positive. The standalone API retains its default timer when unset; `false` disables it there too. No external scheduler is approved or deployed. Do not rely on site traffic, a managed Functions timer or the owner-only HTTP endpoint for unattended delivery; an owner-approved external scheduler or supported scheduling host is still required before enabling reminders for unattended use.
- Cosmos reminder scans use parameterized fixed-partition queries with a server-side `TOP`: pending due reminders are ordered by due time and reminder ID, and interrupted recovery queries at most 99 claims per batch. The `data` payload remains excluded from indexing; `reminderId`, `reminderState`, `reminderDueAt` and `reminderClaimedAt` are copied to indexed top-level fields when reminder items are written. `infra/azure/main.bicep` defines composite indexes for global and trip-scoped queries in both containers. On the first reminder query per store instance, legacy items missing index fields are backfilled from their encoded `data` with ETag-protected replacements; conflicts retry from the latest item. No deployed M07 data is assumed.

## API

All paths are relative to `/api/v1`. The same M01 cookie/CSRF/authentication middleware applies. Unknown or inaccessible trips return `404`; insufficient trip permission returns `403`; invalid inputs return `400`; state conflicts return `409`.

| Method/path | Access | Contract |
| --- | --- | --- |
| `GET /trips/{tripId}/reminders` | Member | Visible reminders, including failed attempts |
| `POST /trips/{tripId}/reminders` | Owner | `{key,kind,message,dueAt}`; key is 1–100 ASCII letters, digits, underscores/hyphens, kind is a lowercase token, message is 1–500 safe characters; dueAt must include `Z` or an explicit offset. Repeating the same key and content returns the same reminder; conflicting content returns `409`. |
| `GET /trips/{tripId}/reminders/{reminderId}` | Member | Current state, attempts, failure and retryability |
| `POST /trips/{tripId}/reminders/dispatch` | Owner | Dispatches due, pending reminders only; safe concurrent dispatches claim once |
| `POST /trips/{tripId}/reminders/{reminderId}/retry` | Owner | Empty body or `{attempt}`; if supplied, attempt must equal the latest failed attempt. Replays for an accepted/submitting reminder or stale attempt never submit again. |
| `GET /trips/{tripId}/freshness` and `/freshness/{key}` | Member | Source labels, last verification and optional maximum age |
| `PATCH /trips/{tripId}/freshness/{key}` | Owner | `{stale?,maxAgeSeconds?,checkedAt?}`; a nonfuture explicit-offset `checkedAt` updates source verification and clears explicit staleness unless `stale:true`. `maxAgeSeconds` is 1–31536000. |
| `POST /trips/{tripId}/memories` and `/lessons` | Editor/owner | `{title,body}`; title 1–120, body 1–2000 safe characters |
| `GET /trips/{tripId}/memories` and `/lessons` | Member | Entries, including before archive |
| `GET /trips/{tripId}/archive` | Member | Archived trip, memories, lessons and sanitized itinerary, reservations and sources; `409` when not archived |
| `GET /trips/{tripId}/archive/export` | Owner | Same allowlist plus `format:"travel-trip-archive"`, `version:1` and trip metadata; `409` when not archived |
| `GET /trips/{tripId}/archive/memories` and `/archive/lessons` | Member | Archived entries only; `409` when not archived |
| `POST /trips/{tripId}/archive/restore` | Owner | Optional `{revision}`; delegates to M03, retains all records and removes only the archive flag |

Freshness labels are `confirmed`, `stale`, `unverified`, `suggested` or `conflicted`; only a nonstale source marked confirmed with a verification timestamp is `confirmed`. Explicitly stale sources preserve `lastVerifiedAt`/`checkedAt`. When an age is set, it becomes stale exactly at that age. `suggested` is never presented as confirmed. M02 source lists and nested itinerary/reservation/document source statuses, plus MCP suggestions, use the same labels. An M02 owner verification rejects future timestamps and atomically records verification and clears explicit staleness without changing the maximum age.

Export is an owner-only allowlist: trip ID/slug/title/dates/archive time, safe itinerary and reservation fields, source key/reference/type/freshness and archive entries. It omits booking references, document bytes/keys, source URLs, user/session/invite/recovery/credential fields, and trip settings/preferences; no cross-trip joins or unrelated user data are used. The archive is not a database backup or import format. Restore uses M03 to preserve the existing records, rather than replaying untrusted export JSON. Obvious credential/booking/private-document labels in user-authored reminder and archive text are rejected; unknown fields are not copied. Known secret patterns in existing exported text are redacted.

## Travel notification boundary

Travel owns scheduling, recipient policy, delivery and retry. Register an owner-approved `ITravelNotificationDelivery` implementation to replace the default `UnavailableTravelNotificationDelivery`; the default does not contact a network. `SubmitAsync(TravelNotificationRequest, CancellationToken)` receives `tripId`, `reminderId`, `idempotencyKey`, `kind`, `message` and UTC `dueAt`. The idempotency key is exactly `travel-reminder:{reminderId}` for the lifetime of that reminder, across retries and restarts. A replay recognized as already accepted must return `Accepted`; a failure must remain visible to Travel. Statuses are `Accepted`, `Unavailable`, `Rejected`, `Timeout` and `Failed`; typed `TravelNotificationException` or HTTP/timeout exceptions are mapped to safe categories. No provider error text is persisted or emitted.

Travel claims a due reminder atomically, records attempts, and records `pending`, `submitting`, `accepted` or `failed`. The owner can explicitly retry failed handoff. A submitting claim older than five minutes is surfaced as `interrupted` at the next dispatch/retry; subsequent handoff uses the same key. The remaining gate is owner verification of Travel's notification transport, recipient policy, delivery/retry/idempotency semantics and a live contract test. No live calls were made here.

OTel emits `travel.reminder.count`, `travel.freshness.count` and `travel.archive.count` with only safe operation/outcome tags; the M03 archive endpoints continue to use the existing request instrumentation. Notification content, trip IDs and exported data are never OTel tags.
