# M06 integration foundations

M06 is a provider-neutral, fixture-testable boundary. The default API does not
register live providers, fetch external data, execute spending, or book travel.
No provider tokens are stored in Git, D1, client responses or integration logs.

[Issue #14: Plan travel loyalty, miles, points and provider access](https://github.com/Jamula/Travel/issues/14)
is tracked in [M06: Integrations and travel rewards](https://github.com/Jamula/Travel/milestone/6).
It explicitly does **not** authorize provider access, data transfer, spending or
release. The local foundation and synthetic fixtures below are not live
verification: no live provider is configured, and no live access or provider
contact is claimed here. The issue covers travel-specific miles/points and
travel loyalty provider scope; unrelated lifestyle rewards, financial-card and
employer-benefit work remains in Andreja. The Travel credit-card integration
boundary in this document is limited to generic credit/spending suggestions;
it does not authorize that separate work or any provider access.

## Owner-approved completion scope (2026-12-22)

Owner @cyrusjamula explicitly accepted manual-only completion: no live
provider, provider qualification out of scope for M06, and closure when
evidence is recorded. This is a scope decision, not authorization for live
access, credentials, real account data, spending, transfer or release. The
owner-approved manual path uses supplied account facts and itinerary reward
estimates; the existing fallback persists only selected metadata and never
claims automatic sync. The provider-specific G1–G7 live gates below remain
documented but are deferred, not satisfied or represented as provider
qualification. Any future live provider needs separate owner approval and
evidence; do not infer it from this decision.

Completion evidence: the owner-only planning and all-five-kind adapter/fallback
contracts pass synthetic tests; HTTP coverage verifies explicit unverified,
freshness and expiry labels and rejects unsupported action/credential fields.
The full API suite passed 118 tests with one skipped retained-container Cosmos
emulator test (`TRAVEL_TEST_COSMOS` was not configured); targeted M06/Cosmos
tests passed 36/36. The open PR records exact revisions and validation. No
browser/assistive-technology or live-provider verification is claimed.

## Wiring

- Apply `infra/d1/migrations/0006_m06.sql` after `0001_m01.sql`. The shared
  `TestGateway` fixture applies all migrations in order; M06 tests also apply
  the explicit fixture migrations for standalone coverage.
- In `Api.AddTravelApi`, call `services.AddIntegrations()` (no live providers)
  or `services.AddIntegrations("approved-provider-id", ...)` for explicitly
  owner-approved provider IDs. Register server-only implementations of
  `IIntegrationCredentialStore` and `IIntegrationProviderTransport` before
  or after this call; the defaults explicitly return unavailable.
- In `Api.UseTravelApi`, call `api.MapIntegrations()` inside the authenticated
  `/api/v1` group. The routes are owner-only through trip membership:
  `POST /trips/{tripId}/integrations/{kind}/fallback`,
  `GET /trips/{tripId}/integrations/{kind}/{provider}/fallback`,
  `POST /trips/{tripId}/integrations/{kind}/{provider}/credentials/{credentialId}/revoke`,
  `GET /trips/{tripId}/integrations/{kind}/{provider}/state?subjectId=...`,
  `POST /trips/{tripId}/integrations/{kind}/{provider}/fetch`,
  and `POST /trips/{tripId}/integrations/{kind}/suggestions`.
  `kind` is `email`, `calendar`, `travel`, `loyalty`, or `credit-card`.
- `POST /trips/{tripId}/integrations/loyalty/planning` is owner-only and
  accepts `accounts` and `rewards` in one request; it does not call providers
  or persist submitted loyalty data. It returns the trip's existing itinerary
  entries (including template entries) with supplied rewards grouped by key.
  An unknown itinerary key is rejected. The endpoint reuses the M02 itinerary
  read and its source reference/checked timestamp and existing M07 source
  freshness; it does not import or modify itinerary data. Entries expose
  `startsAtUtc`, `endsAtUtc` and `timeZone` when present. `localDate` uses the
  stored date if present; for a timed entry without one, it is computed from
  `startsAtUtc` in the entry's `timeZone` when both are present. This is
  itinerary display data, not a provider-local loyalty expiry cutoff.
  `sourceStatus` is the itinerary source's existing freshness/status, not
  provider verification of a loyalty account or reward: `stale` overrides
  other status if marked stale or if a checked source reaches its configured
  maximum age; otherwise `confirmed` requires a checked timestamp, `conflicted`
  and `suggested` are retained, and other cases are `unverified`.
- The fetch route accepts only a `credentialId` reference and optional
  `subjectId`; it never starts a booking. For provider webhooks, parent must wire a separate
  provider-authenticated boundary (not a public unauthenticated route or a
  Travel session cookie) to `IntegrationService.IngestAsync`. The parent must
  bind the trip/provider/credential and the provider event, and must apply
  request size limits, replay controls and provider-specific parsing. A
  webhook endpoint is not enabled by this foundation.
- Use `IntegrationSignature.Sign` only for synthetic tests. The signature
  protocol is `hmac-sha256:` plus uppercase hex HMAC-SHA256 over UTF-8 fields
  separated by newline: provider, kind, event ID, decimal sequence, UTC
  `DateTimeOffset` round-trip timestamp, subject ID (empty when absent),
  provider status, and raw payload (last field). Provider-specific ingress
  must translate its signed contract into this boundary; never treat a
  missing or invalid signature as a confirmed event.
- Credential IDs are non-secret server-side references. The credential store
  must return a credential bound to that provider and ID; secrets must be
  sourced from a server-only secret store, never from client inputs or Git.
  `IntegrationCredential` has no public secret or token property, redacts
  `ToString()`, and event payloads are never serialized or persisted.
- The D1 credential tombstone revokes further access for that trip, provider
  and credential ID across all kinds sharing it; it is checked before every
  attempt. A live operator must also revoke/rotate the external provider credential where
  supported; this foundation cannot revoke an external account by itself.

## Behavior and live gates

- `IntegrationService.IngestAsync` verifies HMAC, deduplicates an event ID and
  hash, ignores an older or tied sequence without regressing state, and
  surfaces hash conflicts for the same event ID. The latest higher sequence
  wins per trip/kind/provider/subject. It persists event/state metadata and
  a hash, not the raw event payload; fetch returns events without automatically
  ingesting them. A valid provider `confirmed` status is
  provider evidence only: `BookingConfirmed` remains false and no external
  booking action exists. Parent must obtain explicit approval and a separate
  booking boundary before any consequential action.
- The transport supports `429`, timeout, `5xx` and unavailable failures via
  `IntegrationProviderException`; it retries only transient failures, checks
  revocation before each attempt, caps attempts and delay, and surfaces the
  failure without claiming a booking. The default is 3 attempts, 250 ms
  initial delay, 5 seconds maximum delay and 10 seconds per attempt. The
  service also translates `HttpRequestException` and per-attempt timeout.
- Loyalty/travel benefit and credit-card credit/spending suggestions require
  an applicable provider, kind, type, valid source reference and nonfuture
  `checkedAt` to be `Sourced`. Otherwise they are `Unverified`. This route
  exposes `checkedAt`, not a maximum-age or freshness field; all suggestions
  are non-guaranteed and never execute spending.
- Loyalty planning accepts each `account` as `provider`, `program`, `unit`
  (`Miles` or `Points`), optional `balance`, `status` (tier), `statusExpiresOn`,
  `balanceExpiresOn` and `source`. `rewards` require `itineraryKey`, `provider`,
  `program`, `unit` and nonnegative `amount`; `source` is optional. The
  reference is an identifier such as `owner-import:statement`, not a credential.
  A source requires `reference` and `checkedAt` (timestamp with explicit UTC
  offset, e.g. `2026-12-21T12:00:00Z` or `2026-12-21T20:00:00+08:00`); a
  missing offset is rejected. `maxAgeSeconds` is optional (1–31536000 when
  supplied). A missing, malformed-reference, default or future source yields no
  provenance and account facts are `Unverified`; an account with only a valid
  source also remains `Unverified`. A valid source with account facts and no
  age policy is `Sourced` with freshness `Unknown`. Below the maximum it is
  `Current`; at or beyond the maximum it is `Stale` and account verification
  becomes `Unverified`. Valid provenance retains reference, checked timestamp,
  age in whole seconds and maximum age; stale is not silently discarded.
  Reward amounts are always `Unverified`, `estimated: true` and
  `guaranteed: false`, even when a valid/current source is supplied; their
  source may still report freshness independently. Balances and rewards remain
  separate per provider/program/unit; no conversion or aggregation is performed.
  Date-only expiry is evaluated in UTC: `Unknown` when absent, `Expired` before
  today, `ExpiresToday` on today, `Active` after today; status and balance
  expiry are independent. No provider-local time zone or time-of-day cutoff
  is supported. All planning responses explicitly report `persisted: false`,
  `spendingExecuted: false`, `redemptionExecuted: false`,
  `transferExecuted: false` and `providerVerified: false`; the outer
  `bookingConfirmed` is also false. `providerVerified: false` applies even
  when account facts are `Sourced` or an itinerary source is `confirmed`;
  neither means a live provider verified loyalty data. A request accepts at
  most 100 accounts and 200 rewards; a supplied balance must be nonnegative.
  Unknown fields are rejected, including attempted action fields or credential
  fields at the request, account, reward or source level; do not send secrets.
  Duplicate accounts for the same provider/program are rejected, comparing
  program case-insensitively regardless of unit. Duplicate rewards for the
  same itinerary key/provider/program are also rejected (case-insensitive
  program), even if amount, unit or source differs. The same provider/program
  must use the same `Miles` or `Points` unit in its account and every
  matching reward; a mismatch is rejected, not converted. Different itinerary
  keys may each carry a reward for the same program; without a matching account,
  different units across different keys are not checked globally. Invalid
  targets or data return `invalid_request` (HTTP 400).
- Fallbacks are owner-approved import-only records, with source and
  `checkedAt`; automatic sync is always false and cannot be requested. The
  persisted fallback metadata is trip/kind/provider plus source reference,
  `checkedAt` and `automatic_sync=0`; it is not an import of loyalty account
  balances, status, expiry or rewards. The fallback has no maximum-age field
  or computed freshness state; it records when the owner checked the source.
- OTel records `travel.integration.count`, `travel.integration.duration`,
  and `travel.integration.retries` with only fixed operation/outcome
  labels. No provider ID, subject, raw event, token or secret is emitted. Do not
  put secrets in Git, logs or telemetry; do not put raw provider payloads or
  private account identifiers in logs or telemetry either.
- Each live email, calendar, travel, loyalty and credit-card provider needs
  separate owner approval of scope and credentials, a real transport and
  credential-store implementation, provider signature/refresh semantics,
  failure/retry verification and opt-in sandbox tests. Real account access,
  API availability, OAuth/secret configuration and provider-specific limits
  remain unverified. Use the owner-approved import-only fallback when an API
  is unavailable; never label it as automatic sync.

## Privacy, security, accessibility and legal boundaries

- The planning API is owner-only and returns explicit verification, freshness
  and expiry strings (`Sourced`, `Unverified`, `Unknown`, `Current`, `Stale`,
  `Active`, `ExpiresToday`, `Expired`) and booleans for estimates and actions.
  They are reviewable without relying on color or an inferred guarantee. The
  HTTP fixture verifies these machine-readable states, including missing expiry
  and `ExpiresToday`. There is no M06 browser UI; assistive-technology, visual
  and contrast checks are not claimed. Any future UI must expose the same
  explicit labels and must not present an estimate as guaranteed.
- The planning path accepts only owner-supplied data; it does not call a
  provider, scrape credentials or persist balances, tier, expiry or rewards.
  The existing fallback persists only owner-selected metadata, not account
  facts. No real data or credentials are used in these fixtures. Provider
  payloads and secrets are excluded from integration telemetry and logs; a
  source reference is not authorization or proof of live verification.
- The endpoint offers no purchase, redemption, transfer or booking; a future
  consequential action requires its own exact owner approval and separate
  boundary. This does not provide legal, tax or financial advice. Provider
  terms, permitted use and retention, jurisdiction-specific requirements and
  any partner approval must be independently reviewed before live access;
  nothing here waives those gates. The owner has chosen to keep live access
  blocked; no provider/program has been selected or qualified for live use.

## Owner and provider decisions

The current decisions below describe the local contract, not approval for a live
provider. No specific provider, access mode, credential, retention period or
provider-local expiry policy has been approved by this document. For each
provider/kind, record the owner, provider contact, decision date, evidence links
and approval status separately; unknown means blocked, not permission to
proceed. Do not record tokens, passwords, authorization codes or raw account
data in Git, issue comments, logs or telemetry; reference a secure record
instead.

| Decision | Current contract / boundary | Required owner/provider decision before live use |
| --- | --- | --- |
| Provider and mode | Default: no live providers, adapters or transport; `AddIntegrations()` is empty by default. Planning accepts supplied data without calling a provider. | Identify the provider, integration kind and intended use; select **official** API, **partner** access, or **manual** owner import. Record provider and environment, evidence links, terms and permission for each; select only an approved ID/mode. Manual is import-only, not an API fallback that claims sync. |
| Persistence and access | Planning is stateless: it does not persist submitted accounts or rewards, or alter itinerary data. The trip's existing itinerary/provenance is read; planning and integration routes are owner-only through trip membership, not available to editors/viewers. The separate owner-selected fallback persists only its metadata. Credential revocation tombstones and ingested event/state metadata can persist; raw event payloads and secrets do not. | Decide whether owner-entered loyalty data may ever persist (currently **no**): if yes, enumerate fields (e.g. provider/program/unit, balance, tier/status, each expiry, source reference and checked time, reward estimates and itinerary keys), owner vs other member visibility, trip/user scope, encryption/access controls, and whether to retain copies after edits or exports. No other member is authorized by default. Decide separately for fallback, event/state and revocation metadata; no automatic sync or ingestion from a planning request. |
| Retention and deletion | No M06 retention duration or lifecycle cleanup is specified here. The fallback selection is persisted, but there is no fallback deletion or disconnect-all endpoint in these routes. A local revocation tombstone is not external revocation or account disconnection. | Set duration and trigger for each data class (including copies, backups/exports and logs); decide whether to delete or retain, and for how long, at trip deletion, archive, restore and member removal (including owner role change or loss of access). Identify owner/provider obligations, who can request deletion, how it is verified, and whether archive preserves or suppresses access. Decide if the last owner can disconnect and whether shared credentials are affected across trips/kinds; record the external provider deletion/retention terms and any exceptions. Do not assume archive, restore, member removal or trip deletion currently cleans integration data or disconnects a provider. |
| Freshness and timestamp precision | Loyalty source timestamps require an explicit offset; current freshness is `Unknown` without `maxAgeSeconds`, `Current` below it, `Stale` at or beyond it (1–31536000 seconds). Account facts with a stale source are `Unverified`; rewards are always `Unverified` estimates. Generic suggestions/fallbacks record `checkedAt` but do not compute a maximum-age policy. Itinerary `sourceStatus` separately uses existing source freshness; it is not loyalty-provider verification. | For each provider/program and data class (balance, status, each expiry, reward/eligibility), choose the maximum age (seconds), refresh cadence or manual recheck, and behavior when unknown, stale or missing. Record timestamp source and precision (e.g. second vs date-only), allowed offsets, display time zone, and whether to use provider update time or owner-checked time. Do not infer `Current` when no policy is supplied. |
| Expiry and cutoffs | Date-only status and balance expiry are compared to the UTC date: `Unknown`, `Active`, `ExpiresToday`, `Expired`. `ExpiresToday` does not mean already expired; no provider-local cutoff is supported. | Obtain the provider's expiry terms and time zone/cutoff (including DST if applicable), for status and balance separately, and for any earning/credit windows. Decide whether to show a manual warning or leave UTC-only behavior; if a local cutoff is required, treat it as a separate change requiring owner/provider approval and tests, not a current capability. Choose how to present ambiguous or conflicting dates; never invent a cutoff. |
| Earning, eligibility and rewards | Planning takes supplied itinerary reward amounts; it does not calculate earning or verify eligibility. Rewards are always `Unverified`, `estimated: true`, `guaranteed: false`; there is no conversion, aggregation or auto-spend. Generic benefit/credit suggestions do not auto-spend. | Record provider/program terms and evidence for eligible itinerary items, booking channel, fare/rate, partner, tier, qualifying spend/currency, exclusions, caps, bonus/stacking and earning/expiry/credit windows. Decide how to label pending vs posted rewards and who can verify them; record the basis and assumptions for each estimate. Do not claim eligibility, a guaranteed amount or a credit/benefit from a source reference alone. |
| Live access and consequential authorization | No live provider is configured. Access, credentials and provider configuration are opt-in; import-only fallback is separate. The foundation has no external redemption, spending, transfer or booking action. | Separately approve minimum read scopes and any sandbox/live account access (including identity/permission and credential custody); then require a distinct, explicit owner authorization for each consequential action before a separate action boundary can execute it. An access approval, suggestion, source reference or provider `confirmed` event is not action approval. |

## Exact Live-Gate Evidence Checklist

Repeat this checklist **per provider and kind** (email, calendar, travel,
loyalty, credit-card), and per account/program where terms differ. All items
are pending for live access unless an owner-approved, linked evidence record
explicitly marks them satisfied. `Official` and `partner` are access modes;
`manual` means owner-selected import-only fallback, not live access. A missing
API, permission or evidence is not a reason to scrape credentials or bypass
the gate. Keep evidence references, not secrets, in Git.

- [ ] **G1 – Provider and permission:** Record provider name/ID, kind/program,
  mode (`official`, `partner`, or `manual`), environment (sandbox vs live),
  owner approver/date and provider contact or approval reference. Link official
  API/docs and applicable terms (including changes/restrictions), and link
  or securely reference written permission/partner authorization and the
  owner approval of that exact scope. List permitted read operations, data
  fields and purposes, denied scopes, account/trip binding, quotas/rate limits
  and availability; explicitly record if no usable API/permission exists and
  select manual fallback instead. No live access is authorized by this checklist.
- [ ] **G2 – Credentials and disconnect:** Identify the server-only secret
  store and owner/operator responsible for custody, access control and audit.
  Record credential reference/ID (not the secret), provider binding, grant/
  revocation mechanism and least-privilege scopes; document setup and
  refresh/expiry behavior (including OAuth if applicable), rotation cadence and
  incident rotation, emergency revocation and disconnect/reconnect procedure.
  Verify local revocation blocks access for the trip/provider/credential across
  kinds; separately verify provider-side revocation/disconnect where supported
  and define the manual operator fallback if it is not. No secrets in Git,
  D1/client responses, logs or telemetry; never scrape credentials.
- [ ] **G3 – Persistence, retention and deletion:** Record the owner’s
  yes/no for persisting owner-entered loyalty data and exactly which fields,
  whose data and which trip/member roles can view it; confirm the default is
  stateless if not approved. Separately document fallback, event/state and
  credential-tombstone handling. Link retention/deletion terms and approval;
  state the period, trigger and deletion method for each data class (including
  backups/exports and telemetry), and explicitly cover trip deletion, archive,
  restore and member/owner removal or role change. Include who can request
  deletion, how to verify it, and how any provider-side retention or legal
  exception is handled. If persistence/deletion is not implemented, keep it
  as a blocker for that proposed capability, not an implied guarantee.
- [ ] **G4 – Freshness and expiry:** Record provider/program-specific
  `maxAgeSeconds` (or explicit no-policy/`Unknown`), refresh/manual recheck
  cadence, behavior for stale/missing/future data, and source timestamp
  precision/offset rules for balance, status, each expiry and reward/eligibility
  data. Link terms for status and balance expiry, provider time zone, date/time
  cutoff, DST rules and expiry/earning windows as applicable. Record whether
  dates are date-only and how UTC `ExpiresToday` is presented; no local cutoff
  is implemented. If provider terms cannot support the required precision, use
  a manual warning or keep the gate blocked; do not invent a cutoff.
- [ ] **G5 – Earning, eligibility and review:** Link provider/program terms
  and permitted evidence for the itinerary rewards and benefit/credit
  suggestions in scope. Record qualification, exclusions, caps, multipliers/
  stacking, qualifying spend/currency, booking channel/partner, status/tier,
  earning/credit windows and pending vs posted rules. Record how each estimate
  is sourced, who reviews it and how it is labeled as unverified and
  non-guaranteed; no automatic conversion, aggregation, eligibility guarantee
  or spending. Keep redemption, purchase/spending and transfer separate from
  earning suggestions.
- [ ] **G6 – Runtime and privacy verification:** For live modes, document
  and separately verify a real server-only credential store and transport,
  provider event/signature and refresh semantics, and a provider-authenticated
  ingress if webhooks are proposed (trip/provider/credential binding, request
  size/replay controls and parsing). Run opt-in sandbox tests for authorization,
  expiry/refresh, invalid or missing signatures, replay/order conflicts,
  revocation, `429`/timeout/`5xx`/unavailable behavior, bounded retries and
  surfaced failures; record sanitized evidence and any live-account permission
  separately. Verify owner-only access, redaction in responses/logs/telemetry,
  accessible labels for unverified/unknown/stale/expiry states and no secret
  or raw payload exposure. Fixture tests alone do not close this gate.
- [ ] **G7 – Separate consequential approval:** Keep no automatic redemption,
  spending, transfer, credential scraping or booking. For any future
  consequential action, record a separate explicit owner approval naming the
  exact action, provider/program/account, trip/itinerary target, amount/units
  or currency and applicable limits, plus an auditable review/confirmation;
  define rejection, expiry and cancellation of that approval. Require a
  separate action boundary and replay/idempotency controls before any effect.
  A live access grant, fallback selection, suggestion or provider `confirmed`
  status does not grant this authorization; M06 provides no such action.

## Fixture-to-Gate Trace

These links are local evidence only; none demonstrates provider terms,
permission, credential setup, live access or production readiness.

| Local fixture / contract | Gate or decision it informs |
| --- | --- |
| [IntegrationTests.cs](../tests/Travel.Api.Tests/IntegrationTests.cs): five adapter contracts; signature, duplicate/order, revocation and retry tests | G2/G6: synthetic event integrity, failure and revocation boundaries; live provider semantics and external revocation remain separate. |
| [IntegrationTests.cs](../tests/Travel.Api.Tests/IntegrationTests.cs): `Loyalty_planning_separates_balances_status_expiry_and_unverified_itinerary_estimates`, `Loyalty_planning_rejects_invalid_targets_and_data_without_disclosing_other_trips`, `Loyalty_planning_marks_absent_invalid_and_future_sources_unverified_and_dates_active` | G3–G5: stateless owner-only planning, supplied account facts vs unverified rewards, UTC expiry and source/freshness rules; duplicate accounts/rewards and ambiguous units are rejected; not provider eligibility, earning or live data. |
| [IntegrationTests.cs](../tests/Travel.Api.Tests/IntegrationTests.cs): `Loyalty_planning_uses_trip_itinerary_dates_and_source_freshness_including_template_entries` | G4: itinerary time zone, computed local date for a timed entry, stored date for a template entry and existing source status/freshness; not loyalty expiry cutoffs or live verification. |
| [IntegrationHttpTests.cs](../tests/Travel.Api.Tests/IntegrationHttpTests.cs): `Loyalty_planning_route_is_owner_only_and_serializes_unverified_estimates_without_live_access` | G3/G4/G6: HTTP owner-only access, explicit-offset validation, stateless/no-action/no-provider-verification flags, itinerary time fields/source status and zero transport calls in the fixture; not live verification. |
| [IntegrationTests.cs](../tests/Travel.Api.Tests/IntegrationTests.cs): `Owner_import_only_fallback_preserves_provenance_freshness_and_rejects_auto_sync` and telemetry/redaction tests; [M06 migration](../infra/d1/migrations/0006_m06.sql) | G1–G3/G6: fallback metadata is persisted only by owner selection, with no automatic sync; no raw payload or secret storage; provider retention and deletion decisions still require evidence. |
