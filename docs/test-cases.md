# Test cases: Jamula Travel

**Status:** Approved planning document (2026-12-21); specifications and local verification status. Real-device and production gates remain open.

**Date:** 2026-12-21

**Decision owner:** @cyrusjamula

**Related:** [Architecture](architecture.md) | [Design and requirements](design.md) | [Project README](../README.md)

## 1. Baseline and execution policy

- Repository baseline: only `README.md`, `LICENSE` and `.gitignore` were tracked at the initial audit. M01-M05 now have local implementations and tests; no live deployment or production test result is claimed.
- GitHub baseline (2026-12-21): the initial audit found no issues or milestones; [issue #2](https://github.com/Jamula/Travel/issues/2) was subsequently observed open and unmapped. On 2026-12-22 M01-M08 became [GitHub milestones](https://github.com/Jamula/Travel/milestones); issue #2 and the remaining work are mapped to them.
- These case IDs are proposed traceability identifiers, not GitHub issue IDs. The tables describe expected behavior; the local verification summary below is separate.
- **P00**: release-blocking privacy, authorization, data integrity, or explicitly requested approval gate. **P01**: milestone gate. **P02**: later regression/operational depth, not a substitute for P00/P01.
- Proposed gates: unit/contract plus relevant integration/security tests on every PR; E2E for user-facing flows; synthetic data and fakes for default CI; live-provider tests opt-in only. Local .NET, Worker and roadmap checks exist; GitHub CI has not been observed as green.
- No real trip data, booking references, passenger details, passport details, tokens or trip messages belong in Git or test logs. Use synthetic values and dedicated disposable resources. Logs and failure reports must be checked for synthetic PII/token sentinels.
- The design document's exact HTTP status conventions, role names, date boundaries and state names are proposals for owner approval; if changed, update both docs and the linked cases before implementation.
- Implemented .NET tests use MSTest and disposable D1/R2 emulation; FluentAssertions/Moq remain optional recommendations. Run `dotnet test Travel.sln` for the API, Web and Azure adapter suites. D1/R2 references below are local/legacy equivalents; deployed M01 gates must use the active Azure Functions/Cosmos path. No real-device E2E or live Azure data verification is claimed.
- M06 and M07 now have local foundations and fixture tests, including all five integration kinds, replay/order/signature/revocation/fallback cases, exact reminder scheduling, failed delivery and retry, freshness across M02/MCP surfaces, and owner-safe archive/export/restore. Live provider credentials, Travel notification delivery, physical devices and rollout remain separate gates.

## 2. Proposed test layers and fixtures

| Layer | Responsibility | Proposed setup |
| --- | --- | --- |
| Unit | State transitions, dates/timezones, import rules, validation, source status and retry decisions | Fixed clock and in-memory fakes; no credentials/network. |
| Integration | D1 migrations/rollback, per-trip data isolation, import repeatability, private R2 authorization and recovery | Disposable D1/R2 or local platform emulation; separate preview/production resources. |
| Contract | Versioned HTTP/MCP shapes, authorization boundaries, idempotency and provider adapters | Schema assertions plus recorded or synthetic provider fixtures; live-provider tests are opt-in. |
| E2E and PWA | Traveler flows, accessibility, installation/offline and responsive behavior | iPhone/Android/desktop targets; synthetic users and data; fresh browser profiles. |
| Security / privacy | Anonymous, expired, revoked and cross-trip access; private caches, audit and sensitive log sentinels | Two distinct traveler/trip fixtures, explicit access/deny matrices and no real PII. |
| OTel / observability | Logs, metrics, distributed traces and business-operation coverage | In-memory/test OTLP collector and synthetic PII/token sentinels; no external telemetry service in default tests. |

Shared fixture proposals: `GROUP-A` with `OWNER-A`, `EDITOR-A`, `VIEWER-A`; `GROUP-B` with `OWNER-B`; `TRIP-A` and `TRIP-B` distinct; a synthetic `SG-TEST` trip with 2 reservations, 3 itinerary entries and 1 document metadata record. Use fixed UTC/`Asia/Singapore` dates (including an explicit `2027-04-02T09:30+08:00` = `2027-04-02T01:30Z`), plus a second time zone and a DST boundary for conversion tests. No real Singapore source is supplied or verified.

## 3. Milestone case catalog

### M01: Bootstrap and secure traveler access

| ID | Priority / layer | Setup and action | Pass condition | Design |
| --- | --- | --- | --- | --- |
| M01-U01 | P00 / unit | Start with a missing required secret or invalid environment config. | Startup or protected operation fails closed, with no secret or PII in the diagnostic. | M01-01 |
| M01-I01 | P00 / integration | Apply migrations to disposable D1/SQLite twice and run the health check; use the Azure persistence equivalent for the deployed gate. | Migrations are repeatable; health reports status without trip data, tokens or PII. | M01-01, M01-03 |
| M01-S01 | P00 / security | Anonymous, expired and revoked sessions request `TRIP-A`; authorized owner requests it; `OWNER-B` requests `TRIP-A`. | `401` for invalid sessions, `200` for the authorized owner, `404` for inaccessible trip; revocation takes effect on the next request. | M01-02 |
| M01-S02 | P00 / security | Editor, viewer and owner attempt content edits and membership changes; anonymous user requests a private document. | Editor can edit content; viewer cannot; only owner can manage membership; no public document access. | M01-02, M01-03 |
| M01-S03 | P00 / security | Send protected mutation with missing/wrong origin and replay a consumed single-use invite or recovery token. | Origin/CSRF mismatch and consumed invite/recovery token are denied; no mutation occurs; ordinary session reuse is allowed until expiry/revocation. | M01-02, M01-03, M01-08 |
| M01-C01 | P01 / contract | Exercise protected API error and success responses with a synthetic token/PII sentinel. | Stable versioned response shape and machine-readable errors; no token/PII in response or logs. | M01-03 |
| M01-I02 | P00 / integration | Backup/export synthetic data, delete disposable storage, restore it, and compare records and access. | Data and access are restored without secrets or private document leakage; procedure and results are recorded before production trip data. | M01-01, M01-03 |
| M01-E01 | P01 / E2E | Synthetic trip member with no ChatGPT account follows the approved access flow. | Access to the authorized trip succeeds without a ChatGPT account; protected trip still requires Travel authorization. | M01-04 |
| M01-O01 | P00 / observability | Trigger successful and failed synthetic API requests and inspect the test OTLP collector. | At least one structured log, request metric and span are emitted for each outcome; operation and status are safe and observable. | M01-05 |
| M01-O02 | P00 / security / observability | Send synthetic names, booking references, document URLs, token and raw query sentinels through an instrumented API operation. | Sentinels are absent from logs, metrics and traces; allowed attributes and trace correlation remain present. | M01-05, M01-03 |
| M01-O03 | P00 / integration / observability | Follow a synthetic Azure edge-to-API-to-Cosmos operation on deployed preview/disposable bindings, using a test collector and known W3C trace context. | Edge, API and data-boundary spans share a trace ID and parent relationships; safe route/operation names are present. | M01-05, M01-06 |
| M01-C02 | P01 / contract | Inspect the proposed solution and project manifests in a clean checkout once implemented. | Core API and PWA are .NET; Worker TypeScript/JavaScript is confined to Cloudflare edge/bindings; the .NET OTel SDK is referenced. | M01-05, M01-06 |
| M01-E02 | P00 / E2E | Bootstrap the first owner and onboard a trip member via the approved flow; test expired/consumed invites if invite-based and verify owner recovery. | Owner bootstrap and onboarding succeed without a ChatGPT account; when invite-based, expired/consumed invites are denied; recovery verifies owner control. | M01-04, M01-07 |
| M01-S04 | P00 / security | Reuse a valid session, then logout and revoke another session; try recovery without owner verification. | Valid session is reusable until expiry/revocation; logout/revocation affect the next protected request; unverified recovery is denied. | M01-08 |
| M01-S05 | P00 / security | Run owner/editor/viewer/nonmember operations against API/PWA for membership, content and document reads. | Only owner manages membership; editor writes content; viewer reads; nonmember denied; API/PWA share the same policy. | M01-09 |
| M01-I03 | P00 / integration | Through deployed Azure Functions -> Cosmos/private storage, commit and roll back a synthetic transaction, then request a private document without access. | Commit/rollback and private document denial are proven through the real Azure binding path; errors surface without PII. | M01-01, M01-06, M02-02 |
| M01-O04 | P01 / operational | Trigger a synthetic failed release/health probe, then a successful rerun; inspect the owner-visible notification and no-cost reporting dashboard. | The owner receives the failure; the successful rerun clears it without duplicate alerts. The dashboard reports exact revision and evidence state, defines refresh cadence and retention, and proves a refresh updates the report; no secrets, private trip data or paid monitoring are required. | M01-05 |

### M02: Singapore migration and reconciliation

| ID | Priority / layer | Setup and action | Pass condition | Design |
| --- | --- | --- | --- | --- |
| M02-I01 | P00 / integration | Import synthetic `SG-TEST` fixture once into disposable D1/R2. | Exactly 1 trip, 2 reservations, 3 itinerary entries and 1 document metadata record; relationships, source references and status preserved. | M02-01 |
| M02-I02 | P00 / integration | Rerun import unchanged; then retry a partially failed import. | Zero duplicate records; unchanged IDs and stable source/relationship references; failed rows do not commit. | M02-02 |
| M02-I03 | P00 / integration | Introduce a malformed row, missing trip reference and conflicting source for the same reservation. | Atomic rollback for malformed input; actionable redacted errors; conflicts remain explicit and are not silently confirmed. | M02-02, M02-03 |
| M02-U01 | P01 / unit | Convert `2027-04-02T09:30+08:00`; group date-only and timed events across day boundaries and a DST transition. | Exactly `2027-04-02T01:30Z`; day grouping and displayed zone follow explicit input rules; date-only entries are not silently converted. | M02-01, M02-03 |
| M02-E01 | P01 / E2E | `VIEWER-A` opens reconciled itinerary; `OWNER-B` attempts same trip; viewer attempts a mutation. | Authorized viewer sees itinerary with source status; different traveler group cannot see it; viewer mutation is denied. | M02-03, M01-02 |
| M02-S01 | P00 / security | Compare import and document access with public/anonymous access and a revoked session; check Git/test logs for fixture sentinels. | Documents remain private; revoked sessions cannot access them; no sensitive sentinel in Git or logs. | M02-04, M01-03 |
| M02-M01 | P00 / manual gate | Owner reviews real source inventory, expected counts, conflicts, document inclusion and recovery procedure. | Real import is blocked until owner signs off; synthetic success never substitutes for real-data approval. | M02-04 |
| M02-U02 | P01 / unit | Synthetic dietary requirement, overlapping events and an insufficient transportation buffer; entry requirement with and without an official source. | Suitable alternatives and conflicts surface; inadequate transfer buffer is flagged; unsourced entry claim is unverified, not confirmed. | M02-05 |
| M02-E02 | P01 / E2E | Open an itinerary with a dietary requirement and an entry requirement with an official source. | Suitable options and transfer buffers are visible; entry requirement shows official source link and freshness. | M02-05 |
| M02-O01 | P01 / observability | Import the synthetic fixture once, repeat it, then inject a conflict. | OTel records import count, duplicate count and conflict outcome without source contents or booking references. | M02-02, M02-05 |
| M02-S02 | P00 / security | Owner imports synthetic data; editor/viewer attempt import or source management; a revoked member requests a document. | Only owner imports/manages sources; editor/viewer denied; revoked member receives no document. | M02-06 |

For the manual `M02-M01` gate, use the [Singapore source inventory and owner approval checklist](m02-singapore-inventory.md#6-completion-evidence-and-owner-handoff). It separates protected owner decisions from the public evidence allowed in [#55](https://github.com/Jamula/Travel/issues/55); `pending`/`withheld` are not approval or zero. The owner must approve the real inventory and protected recovery procedure before transfer; #39 reconciliation and #72 import remain separate gates. No real data belongs in a test, log, issue or PR.

### M03: Multi-trip dashboard and lifecycle

| ID | Priority / layer | Setup and action | Pass condition | Design |
| --- | --- | --- | --- | --- |
| M03-U01 | P01 / unit | Fixed clock: before, at start, at end and after end; a trip with no dates; end earlier than start. | Upcoming, active, active, not active and explicit unscheduled, respectively; invalid date range rejected. | M03-01, M03-02 |
| M03-I01 | P00 / integration | Seed three trips for `GROUP-A` and one for `GROUP-B`; request lists as each owner. | Each sees only authorized trips in the correct lists; no other traveler group's trip IDs/data returned. | M03-01 |
| M03-I02 | P00 / integration | Create two trips from the same template; mutate one; include a PII/booking/document sentinel in template input. | New independent IDs/data; mutations do not affect template or sibling; sentinel data is excluded. | M03-03, M03-04 |
| M03-E01 | P01 / E2E | Owner archives and restores a trip; viewer attempts archive; perform an invalid transition. | Records survive archive/restore; viewer is denied; invalid transition is rejected without loss. | M03-04 |
| M03-C01 | P01 / contract | Request dashboard with no trips and an inaccessible trip ID; create an unscheduled trip and archive/restore it. | Empty list is explicit, not a failure; inaccessible trip returns the same `404` as unknown; unscheduled and archived filtering follows lifecycle state. | M03-01 |
| M03-E02 | P01 / E2E | Revoke the synthetic session during creation (session preflight or mutation), and delay a previous selection until a dashboard refresh denies access. | The sign-in state clears trip links and selected/member data; a late successful selection cannot repopulate a denied dashboard. | M03-01, M03-04 |
| M03-C02 | P01 / contract | Editor updates budget, zone and non-sensitive traveler preferences; viewer attempts to edit; another traveler group requests data. | Editor change persists, viewer is denied, and another traveler group cannot disclose the trip's data. | M03-05 |
| M03-O01 | P01 / observability | Exercise dashboard, template creation and archive/restore with synthetic trips. | OTel records each operation/outcome in aggregate without trip IDs, names, budgets or private preferences. | M03-01, M03-03, M03-04 |
| M03-S01 | P00 / security | Owner adds/removes a member and changes roles; promoted owner self-demotes while another owner remains; attempt last-owner removal; inspect minimal session membership and access to another trip. | Next protected request and session membership reflect removal/role change; only current owners can manage membership; last owner cannot be removed; another trip is unaffected. | M03-06 |

### M04: Installable PWA and trip collaboration

| ID | Priority / layer | Setup and action | Pass condition | Design |
| --- | --- | --- | --- | --- |
| M04-E01 | P01 / E2E | Install and reopen on iPhone, Android and desktop; explicitly cache an approved itinerary and go offline. | Install/reopen succeeds; approved itinerary remains readable offline; no sensitive document is present by default. | M04-01, M04-02 |
| M04-S01 | P00 / security | Visit private trip, then logout; inspect browser caches/storage and reopen as anonymous. | Private cached data is absent after logout; protected documents were never cached by default; anonymous user sees no private content. | M04-02 |
| M04-E02 | P01 / E2E | Editor submits a suggestion/message; viewer reads; other traveler group requests same trip. | Authorized trip members see persisted content; other traveler group is denied; change is auditable. | M04-03 |
| M04-O01 | P00 / integration | Edit offline, reconnect and retry; two clients edit same revision. | No duplicate mutations; conflict surfaces under the approved policy; no silent loss or overwrite. | M04-04 |
| M04-O02 | P01 / integration | Disconnect/reconnect two clients; refresh and inspect history. | Both converge on the persisted/audited state after reconnect; conflict status remains visible when unresolved. | M04-04 |
| M04-A01 | P01 / E2E | Keyboard-only and screen-reader navigation through trip, suggestions and error state; mobile viewport. | Focus is visible, controls are named, key flows work without a mouse, and mobile content has no horizontal overflow. | M04-01, M04-03 |
| M04-O03 | P01 / observability | Trigger client flow timings, offline replay and a conflict; inspect an in-memory/browser test collector. | OTel-compatible client measurements are present without PII or content; replay/conflict counters are safe and correlate when supported. | M04-01, M04-03, M04-04 |
| M04-S02 | P00 / security | Remove a member while offline, reconnect and replay queued edits/messages; try to read shared history. | Removal takes effect; queued mutations and message access are denied on reconnect; no cached private content is exposed. | M04-05 |
| M04-A02 | P00 / E2E / security | Link an existing invite-based Travel account to external identity B (provider fake until selected); then try a new external identity without membership. | Existing account retains trip roles/membership; a new identity cannot gain trip access by itself; provider selection remains open. | M04-06 |

### M05: Authenticated MCP

| ID | Priority / layer | Setup and action | Pass condition | Design |
| --- | --- | --- | --- | --- |
| M05-C01 | P00 / contract | Discover tools and call them without authentication, with wrong trip and with an out-of-scope operation. | Discovery/call requires auth; wrong trip/out-of-scope access denied without data; valid scopes succeed. | M05-01 |
| M05-S01 | P00 / security | Replay, expire or revoke auth; attempt cross-trip read/write and a write with read-only scope. | No unauthorized data or mutation; revocation and read/write scope apply on next call. | M05-01, M05-03 |
| M05-I01 | P00 / integration | With synthetic data and fakes only, invoke a consequential action with approval omitted (missing), rejected, or granted for the wrong target, action, trip or actor; then approve the exact action/target/trip/actor. | Omitted approval yields `400` input validation; rejected or wrong approval is denied. Every denied attempt makes zero external calls and zero command, effect or audit mutations; exact approval permits only the specified action and produces an auditable effect. | M05-02 |
| M05-I02 | P00 / integration | With synthetic data and fakes only, replay an approved mutation using the same idempotency key (including after timeout); race two requests using distinct keys for the same approved action. | Each scenario yields exactly one external effect and one audit record for the approved command; same-key replay and the distinct-key race cannot duplicate either. | M05-03 |
| M05-I03 | P01 / integration | Request synthetic suggestions with a missing source, stale evidence, a prompt with no match and a viewer write grant; compare with confirmed reservations. | Suggestions expose source ID/reference and freshness timestamp; missing or mismatched provenance and reservation-linked entries are excluded. No matching prompt returns empty/unverified; suggestions stay unconfirmed, viewer writes are denied and no booking or mutation occurs. | M05-04, M05-02 |
| M05-O01 | P01 / observability | Exercise read/write tool calls, denied scope and consequential approval/denial. | OTel emits operation and outcome counts without tool arguments, trip IDs, tokens or assistant content. | M05-01, M05-02 |
| M05-S02 | P00 / security | Remove a trip member or downgrade to viewer; replay MCP write and attempt a broader scope. | MCP uses M01/M03 authorization; no write or elevation is allowed; there is no separate account bypass. | M05-05 |
| M05-I04 | P00 / integration | Immediately use a freshly minted bearer token while Cosmos grant lists are stale; revoke it, then immediately retry. | The new token works without a list refresh; revocation takes effect on the next request; legacy grants still work when their index is absent. | M05-01, M05-03 |

### M06: Email, calendar, travel, loyalty and credit-card integrations

| ID | Priority / layer | Setup and action | Pass condition | Design |
| --- | --- | --- | --- | --- |
| M06-C01 | P01 / contract | Stub email, calendar, travel, loyalty and credit-card success and invalid-signature fixtures. | Each adapter has isolated fixture/contract coverage; invalid signature is denied, never mapped to a confirmed booking. | M06-01, M06-02 |
| M06-I01 | P00 / integration | Replay duplicate events, send out of order, then send a newer valid update. | No duplicates; old event cannot regress current state; latest valid event persists. | M06-02 |
| M06-S01 | P00 / security | Send a provider token sentinel through an adapter; revoke credential and retry access. | No token in client, Git or logs; revocation stops access and failure surfaces. | M06-02, M06-03 |
| M06-I02 | P01 / integration | Stub `429`, timeout and `5xx`; retry until recovery or exhausted budget. | Explicit surfaced failure, bounded backoff and no duplicate effect; booking is never silently confirmed. | M06-03 |
| M06-C02 | P01 / contract | Request benefit/credit eligibility and spending suggestions with and without applicable source. | Sourced and unsourced recommendations are distinguishable; unsourced is unverified; no spending or benefit guarantee is executed. | M06-04 |
| M06-O01 | P01 / observability | Stub successful and failed provider calls, retry and a revoked credential. | OTel captures dependency latency, retries and safe failure categories; provider tokens and payloads are absent. | M06-02, M06-03 |
| M06-C03 | P01 / contract | Owner selects an import-only fallback for an unavailable provider; attempt to mark it automatically synced. | The import is explicitly labeled with source and freshness; automatic sync is not claimed. | M06-05 |

### M07: Reminders, freshness, reliability and archive

| ID | Priority / layer | Setup and action | Pass condition | Design |
| --- | --- | --- | --- | --- |
| M07-U01 | P01 / unit | Fixed-clock reminder before, at and after deadline; cross timezone/day boundary and retry delivery. | Due exactly at the deadline instant; no early delivery or duplicate retry; timezone rollover preserves instant. | M07-01 |
| M07-U02 | P01 / unit | Mark source stale; show stale/unverified and confirmed data side by side. | Stale source shows last verification timestamp; it is not presented as confirmed. | M07-02 |
| M07-I01 | P00 / integration | Fail notification, retry, then recover; archive, export and restore synthetic trips. | Failure is visible and retried without duplicates; restore preserves expected authorized records and excludes secrets. | M07-02, M07-03 |
| M07-E01 | P00 / E2E | Traveler group A views an archived trip and requests export; Traveler group B attempts same trip and export. | Only authorized archive data is visible/exported; no cross-trip/trip data or secret fields. | M07-03 |
| M07-E02 | P01 / E2E | Authorized trip member views archived memories/lessons; another trip's viewer requests them. | Authorized member sees them; out-of-trip user cannot view or export them. | M07-04 |
| M07-O01 | P01 / observability | Trigger a due reminder, failed/retried delivery, and archive/export/restore. | OTel records each operation/outcome and failure, not notification contents, trip IDs or exported data. | M07-01, M07-02, M07-03 |

### M08: Existing-trip import

Local cases can pass with synthetic fixtures. Live gates cannot. The [M08 evidence gates](m08-evidence-gates.md) name the local tests and the separate owner actions. A local pass does not prove live provider access.

| ID | Priority / layer | Setup and action | Pass condition | Design |
| --- | --- | --- | --- | --- |
| M08-C01 | P00 / contract | Parse synthetic TripIt iCalendar with timed, all-day, recurring and cancelled events; include malformed input and a duplicate UID. | Correct timezone and event state; unknowns remain explicit; malformed input fails visibly and duplicates are identified. | M08-01, M08-02 |
| M08-C02 | P00 / contract | Extract synthetic flight/lodging PDF fixtures, including an ambiguous date and an unsupported/unsafe file. | Only supported fields are proposed with source-page evidence; ambiguity is unverified and unsafe input is rejected. | M08-01, M08-02 |
| M08-I01 | P00 / integration | Preview, owner-confirm and commit a fixture; replay unchanged; inject conflict and a partially failed commit. | No write before confirmation; replay yields no duplicates; conflicts require selection; failed writes roll back atomically. | M08-03 |
| M08-S01 | P00 / security | Editor, viewer and another trip's owner request uploads, drafts, commit and deletion; send synthetic private/token sentinels. | Owner-only access; cross-trip and role denials; no private data or tokens in logs, output or telemetry. | M08-04 |
| M08-E01 | P01 / E2E | Run end-to-end import for at least one no-credential path (`.ics` or synthetic PDF), then replay. | Owner sees source/confidence/unknowns and confirms; one trip/record set persists without duplication. | M08-01, M08-03 |
| M08-L01 | P01 / live gate | Owner provides a sanitized real TripIt calendar export or explicitly approves a protected path. | Actual export shape, event types and timezone limitations are recorded without private data; fixture success does not replace this gate. | M08-01, M08-05 |
| M08-L02 | P01 / live gate | Owner separately qualifies optional TripIt OAuth API access and credentials. | Verify only the approved API source with sanitized evidence; if access is unavailable, record an explicit owner fallback and do not claim live sync. Fixture adapter success does not satisfy this gate. | M08-02, M08-05 |
| M08-L03 | P01 / live gate | Owner explicitly approves real PDF processing, processor allowance, retention and $0 eligibility before any real document is sent. | Record sanitized approval and cost evidence; synthetic PDF fixtures do not satisfy this gate, and no paid Azure service is provisioned. | M08-02, M08-05 |
| M08-P01 | P00 / cost and configuration | Inspect default import configuration and exercise the synthetic calendar/PDF paths with a spy for paid Azure/provider calls; attempt to enable a metered processor without verified $0 eligibility. | The fixture makes zero paid provider/resource calls; metered processing stays disabled and fails visibly unless $0 eligibility is verified. The spy cannot certify configured Azure cost; owner approval alone is not cost evidence. | M08-01, M08-02, M08-05 |
| M08-P02 | P01 / live cost gate | Inspect configured Azure/provider resources and their free-tier eligibility, applicable quotas/limits and storage-cost controls before real import; use synthetic or owner-approved configuration evidence only. | Record the actual $0 eligibility and limits for the selected resource; Cosmos storage has no hard cap and a budget alert is not a hard stop. Do not authorize real processing without this evidence. | M08-01, M08-02, M08-05 |

#### M08 issue-to-case and evidence ownership

The owner of each issue is `@cyrusjamula` for acceptance and evidence decisions; the assigned implementer owns producing the linked evidence. Synthetic proof is local unless a row explicitly requires an owner-approved live source. Every row must link its evidence to its GitHub issue before that issue is closed.

| GitHub issue | Required local evidence | Live/owner gate |
| --- | --- | --- |
| [#80](https://github.com/Jamula/Travel/issues/80) PDF extraction | M08-C02 and M08-P01: field confidence, source-page evidence, ambiguity and unsafe-input rejection; default extraction makes no paid calls. | M08-L03 only when real PDF processing is approved and $0 eligibility is verified; no real data is required for fixture completion. |
| [#81](https://github.com/Jamula/Travel/issues/81) Preview and confirmation | M08-I01 and M08-S01: source/unknowns and owner confirmation before any write; role denials. | None beyond protected owner access if tested live. |
| [#82](https://github.com/Jamula/Travel/issues/82) Commit and rollback | M08-I01: replay, conflicts and synthetic partial failure with atomic rollback. | None beyond owner approval for real import. |
| [#83](https://github.com/Jamula/Travel/issues/83) API qualification | M08-L02 and M08-P01: record official API access, consent, read-only permission, revocation and cost evidence; use public docs when no owner credentials exist. | Owner decides go/no-go and records any fallback; do not claim live access or $0 eligibility from documentation alone unless it explicitly verifies the cost. |
| [#84](https://github.com/Jamula/Travel/issues/84) API adapter | M08-S01, M08-L02 and M08-P01: synthetic OAuth/retrieval, denied/throttled access, provenance, no token leakage and no paid default calls. | #99 owns live API verification; fixture completion does not require provider credentials. |
| [#85](https://github.com/Jamula/Travel/issues/85) Privacy and retention | M08-S01: owner-only upload/draft/commit/delete, cross-trip denial, retention and redacted sentinels. | Owner approves real-source processing boundaries and retention; record sanitized live evidence when applicable. |
| [#86](https://github.com/Jamula/Travel/issues/86) E2E import | M08-E01 plus M08-I01 and M08-S01: full no-credential import, replay and denial evidence. | Real import remains separately owner-approved; E2E fixtures are sufficient for local completion. |
| [#87](https://github.com/Jamula/Travel/issues/87) Import contract | M08-C01, M08-C02 and M08-I01: normalize source, confidence, unknowns and duplicate keys; document synthetic examples. | None; owner approval is required only for real-source processing. |
| [#88](https://github.com/Jamula/Travel/issues/88) iCalendar parser | M08-C01: timezone, all-day, recurring/cancelled events, malformed input and duplicate UID. | #89 owns actual export compatibility; parser fixtures do not require TripIt credentials. |
| [#89](https://github.com/Jamula/Travel/issues/89) Calendar compatibility | M08-C01: sanitized compatibility fixtures and field limitations. | M08-L01: owner provides a sanitized TripIt `.ics` or approves a protected path; record the gate if unavailable. |
| [#95](https://github.com/Jamula/Travel/issues/95) Public roadmap | Roadmap updater tests: M08 native milestone/title/label mapping, numeric issue links and generated Gantt status. | Verify live GitHub-generated status is mapped and linked; no trip data is used. |
| [#99](https://github.com/Jamula/Travel/issues/99) Live TripIt API | M08-L02 and M08-P01: fixture-backed adapter and read-only request/denial contract from #84; verify $0 eligibility. | Owner-approved API access; verify selected-trip import, revocation and sanitized evidence, or explicitly record owner fallback. |
| [#111](https://github.com/Jamula/Travel/issues/111) Test/evidence tracking | This mapping, [evidence gates](m08-evidence-gates.md) and M08-C01/C02, M08-I01/S01/E01/P01: the cases, evidence owners and $0 boundary are explicit. | M08-L01, M08-L02 and M08-L03 are separate owner gates for a sanitized calendar export, optional TripIt API access and real PDF processing. M08-P02 separately verifies configured cost eligibility. No live or cost claim comes from fixture passes alone. |
| [#197](https://github.com/Jamula/Travel/issues/197) Migration version defect | Not an import source, confirmation, rollback or privacy case. Local evidence is the existing migration repeatability assertion once the TripIt migration version is unique. | None for import. Renumbering a migration does not authorize a live provider or real trip data. |

## 4. Release gates and traceability

| Gate | Required evidence |
| --- | --- |
| Document approval, before coding | @cyrusjamula approved [architecture](architecture.md), [design](design.md) and [test cases](test-cases.md) on 2026-12-21. No application code, migrations or CI were created in this planning phase. |
| M01 secure foundation | All M01 P00 cases pass, including onboarding/recovery, session/role security, deployed binding M01-O03/I03, restore M01-I02 and OTel M01-O01/O02; environment and access assumptions are verified before production trip data. |
| M02 real-data import | Synthetic M02 P00 cases pass and `M02-M01` owner checklist is complete; expected real counts and conflicts are reconciled without committing real data. |
| M03 multi-trip | Isolation and template P00 cases pass; lifecycle, empty and invalid state cases pass. |
| M04 PWA/collaboration | Offline privacy P00 and conflict/idempotency P00 cases pass; device/browser and accessibility checks are recorded. |
| M05 MCP | Authentication, scope, replay and exact consequential-approval P00 tests pass. The owner-operated ChatGPT synthetic discovery/read receipt is separately tracked in [#67 and its evidence guide](m05-chatgpt-connection.md); it is not established by local tests. |
| M06 integrations | Default tests use synthetic adapters; each live provider needs owner-approved scope/credentials and separate opt-in verification. |
| M07 reliability/archive | Reminder failure, restoration and authorization P00 tests pass; Travel's notification delivery contract is verified and no provider or access secrets appear in exports. |
| M08 existing-trip import | M08-C01, M08-C02, M08-I01 and M08-S01 pass locally and E2E replay is verified. M08-P01 remains incomplete until the combined calendar/PDF zero-call spy exists. Each approved live source has its own evidence or explicit owner scope decision. [Evidence gates](m08-evidence-gates.md) keep sanitized export, TripIt API, real PDF and configured cost as separate NOT RUN owner gates. |

Coverage is a proposal: later milestones are not marked complete merely because earlier gates pass. Add/renumber cases when the owner changes requirements; use the linked GitHub issue/milestone inventory and do not invent GitHub IDs.
