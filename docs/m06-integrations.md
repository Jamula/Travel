# M06 integration foundations

M06 is a provider-neutral, fixture-testable boundary. The default API does not
register live providers, fetch external data, execute spending, or book travel.
No provider tokens are stored in Git, D1, client responses or integration logs.

## Wiring

- Apply `infra/d1/migrations/0006_m06.sql` after `0001_m01.sql`. Parent-owned
  migration wiring should also apply it to the existing `TestGateway` fixture
  for shared integration tests; M06 tests explicitly apply it themselves.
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
- The fetch route accepts only a `credentialId` reference and optional
  `subjectId`; it never starts a booking. For provider webhooks, parent must wire a separate
  provider-authenticated boundary (not a public unauthenticated route or a
  family session cookie) to `IntegrationService.IngestAsync`. The parent must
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
  attempt. A live
  operator must also revoke/rotate the external provider credential where
  supported; this foundation cannot revoke an external account by itself.

## Behavior and live gates

- `IntegrationService.IngestAsync` verifies HMAC, deduplicates an event ID and
  hash, ignores an older or tied sequence without regressing state, and
  surfaces hash conflicts for the same event ID. The latest higher sequence
  wins per trip/kind/provider/subject. A valid provider `confirmed` status is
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
  an applicable provider, kind, type, source reference and freshness to be
  `Sourced`. Otherwise they are `Unverified`; all suggestions are
  non-guaranteed and never execute spending.
- Fallbacks are owner-approved import-only records, with source and
  `checkedAt`; automatic sync is always false and cannot be requested.
- OTel records `travel.integration.count`, `travel.integration.duration`,
  and `travel.integration.retries` with only fixed operation/outcome
  labels. No provider ID, subject, raw event, token or secret is emitted.
- Each live email, calendar, travel, loyalty and credit-card provider needs
  separate owner approval of scope and credentials, a real transport and
  credential-store implementation, provider signature/refresh semantics,
  failure/retry verification and opt-in sandbox tests. Real account access,
  API availability, OAuth/secret configuration and provider-specific limits
  remain unverified. Use the owner-approved import-only fallback when an API
  is unavailable; never label it as automatic sync.
