# Travel API

ASP.NET Core on .NET 10 (LTS), MSTest, and OpenTelemetry. M01 provides invite-based family access (A), not external identity (B). M02 supports synthetic Singapore reconciliation only. No real data or secrets belong in this repository. The Worker and PWA live in separate project paths.

M08 adds an optional read-only TripIt OAuth 1.0 adapter. It never calls the M02 synthetic import path or silently writes travel records. The owner explicitly selects a TripIt trip to save a private review draft; a separate future confirmation/commit operation is not part of this adapter. The API is opt-in and does not register a provider or contact TripIt without owner configuration and authorization.

For user-facing setup, see [traveler access and trip setup](../../docs/traveler-setup.md), [MCP connection instructions](../../docs/mcp-setup.md), and [Azure hosting](../../docs/azure-hosting.md).

## Run and verify

From the repository root:

```powershell
dotnet restore Travel.sln
dotnet build Travel.sln --no-restore
dotnet test Travel.sln --no-build --no-restore
```

Tests use SQLite in memory as an explicit test fake; there is no production fallback. Cosmos is the default data provider in production and local Aspire. The legacy Worker gateway is opt-in only (`Travel:DataProvider=worker`). To run the API against an explicit local Cosmos emulator connection, set:

```powershell
$env:Travel__BootstrapSecret = '<generate-at-least-32-random-characters>'
$env:Travel__AllowedOrigins__0 = 'https://localhost:5001'
$env:Travel__CosmosConnectionString = '<Aspire emulator connection string>'
dotnet run --project src/Travel.Api --urls https://localhost:5001
```

Aspire provisions the `travel` database and `data` container. On every local start it also reconciles the container's indexing policy, including an existing `travel-cosmos` named volume; the API waits for the emulator's provisioning callback. The local and Azure policies index the reminder equality-filter prefixes (`type`, optional `tripId`, `reminderState`) before the due/claim timestamp and ID, and exclude the private `data` blob from indexing. If the emulator reports index transformation progress, startup waits for it before releasing the API.

The configured bootstrap key is mandatory at startup, including tests (tests use a synthetic value); no default key is shipped. HTTPS is required for origin configuration except explicit development localhost. In production, set `ASPNETCORE_ENVIRONMENT=Production` and `Travel__BootstrapSecret` through protected runtime configuration. Set `Travel__AllowedOrigins__0` to the exact public origin (default `https://travel.jamula.net`); multiple origins are numbered `__1`, `__2`, etc. `Travel__OtelEndpoint` optionally selects an owner-approved OTLP endpoint: HTTPS, loopback HTTP, or the exact private Worker URL `http://travel-otel.internal` without a port/path override. Embedded credentials, queries and fragments are rejected. With no endpoint, OTel SDK instrumentation remains active but does not export externally. An arbitrary custom OTLP `HttpClientFactory` is rejected explicitly because its redirect/cookie policy cannot be verified; register authentication handlers through the named `OtlpTraceExporter` `IHttpClientFactory` client or use protected OTLP headers. For a container, build from the repository root: `docker build -f src/Travel.Api/Dockerfile -t travel-api .`.

## HTTP API

All paths are `/api/v1`. JSON uses camelCase. Responses use `{...}` for success and `{error:{code,message}}` for errors; no token/PII is reflected in errors. Anonymous routes are bootstrap, invite acceptance and recovery. All other routes require a valid session, including health. Unauthenticated/expired/revoked sessions return `401`; insufficient permission returns `403`; unknown/inaccessible trips return the same `404`. `400` invalid, `409` state/revision/last-owner conflict, `429` rate limit, `503` data unavailable, `500` generic internal error.

The separate public `GET /healthz` readiness route checks D1 and returns `200` or `503` without requiring a session or exposing private data.

| Method/path | Input | Result |
| --- | --- | --- |
| `POST /auth/bootstrap` | Header `X-Travel-Bootstrap-Key`; JSON `{displayName,tripTitle?,tripSlug?}` | `201`: `{userId,sessionId,csrfToken,expiresAt,tripId,recoveryToken,recoveryExpiresAt}`; second bootstrap `409` |
| `POST /auth/invites` | Owner; `{tripId,role:"owner"\|"editor"\|"viewer",targetUserId?}` | `201`: `{id,token,tripId,role,expiresAt}` |
| `POST /auth/accept-invite` | `{token,displayName?}`; display name required for a new user | `200`: session result with `tripId`; `/auth/invites/redeem` is an alias |
| `GET /auth/session` | Valid session | `{userId,sessionId,isOwner,csrfToken}` |
| `POST /auth/logout` | Valid session | `200`: `{revoked:true}` |
| `POST /auth/recovery` | `{token}` | `200`: session result plus replacement `recoveryToken`/`recoveryExpiresAt`; revokes prior owner sessions |
| `POST /auth/recovery/rotate` | Global owner, valid session | `200`: `{token,expiresAt}`; rotates old recovery tokens |
| `POST /trips/{tripId}/sessions/{sessionId}/revoke` | Trip owner; target must belong to this trip | `200`: `{revoked:true}` |
| `GET /health` | Valid session | `200`: `{status:"ok"}`; checks Worker and D1 |
| `GET /trips` | Valid session | `200`: `{trips:[{id,slug,title,revision,role}]}` |
| `GET /trips/{tripId}` | Member | `200`: `{id,slug,title,revision,role}` |
| `PATCH /trips/{tripId}/content` | Editor/owner; `{title,revision}` | `200`: updated trip; `409` stale revision |
| `GET /trips/{tripId}/members` | Owner | `200`: `{members:[{userId,displayName,role}]}` |
| `PUT /trips/{tripId}/members/{userId}` | Owner; `{role}` | `200`: `{userId,role}`; last owner cannot be demoted |
| `DELETE /trips/{tripId}/members/{userId}` | Owner | `200`: `{userId,removed:true}`; last owner cannot be removed |
| `GET /trips/{tripId}/documents/{key}` | Member | `200`: raw `application/octet-stream`; `404` absent |
| `PUT /trips/{tripId}/documents/{key}` | Editor/owner; raw bytes, max 1 MiB | `200`: `{key}`; key is 1–64 ASCII letters/digits/underscore/hyphen |
| `POST /trips/{tripId}/import` | Trip owner; `{fixture:"SG-TEST"}` | `201` first import; `200` repeat with no duplicates; returns reconciliation counts |
| `GET /trips/{tripId}/imports/capability` | Trip owner | `200`: `{available:boolean}`; `true` only when staged preview, confirm and commit routes are registered; never writes import data |
| `POST /trips/{tripId}/imports/icalendar/preview` | Trip owner; raw `text/calendar`, optional repeated `knownKey` query | `200`: stateless normalized draft, in-file/caller-known duplicate keys and explicit limitations; never commits |
| `GET /trips/{tripId}/itinerary` | Member | `200`: itinerary entries and provenance |
| `GET /trips/{tripId}/reservations` | Member | `200`: reservations and explicit source status |
| `GET /trips/{tripId}/reservation-editor` | Member | `200`: redacted editor projection with revision and freshness; excludes imported booking references |
| `GET /trips/{tripId}/sources` | Member | `200`: source inventory; owner-only mutations are available |
| `GET /trips/{tripId}/readiness` | Member | `200`: dietary options, transfer buffers and sourced entry readiness |
| `POST /trips/{tripId}/integrations/tripit/authorization` | Trip owner | `201`: `{authorizationUrl,expiresAt}`; the owner opens this TripIt-hosted URL |
| `GET /integrations/tripit/callback` | Public OAuth callback; state proof required | `200`: `{authorized,tripId}`; returns sanitized errors for denial/expiry |
| `GET /trips/{tripId}/integrations/tripit/status` | Trip owner | `200`: `{configured,authorized}` |
| `DELETE /trips/{tripId}/integrations/tripit/authorization` | Trip owner | `200`: local token revocation is immediate; optional remote revocation outcome is explicit |
| `GET /trips/{tripId}/integrations/tripit/trips?page=1&past=false` | Trip owner, authorized | `200`: `{trips,page,maxPage,past,warnings}` |
| `GET /trips/{tripId}/integrations/tripit/trips/{providerTripId}` | Trip owner, authorized | `200`: normalized preview; does not store a draft |
| `GET /trips/{tripId}/integrations/tripit/objects/{type}/{objectId}` | Trip owner, authorized | `200`: provider object response; `type` is one of the documented read-only object types |
| `POST /trips/{tripId}/integrations/tripit/drafts` | Trip owner, authorized; `{providerTripId}` | `201`: `{draft,committed:false}`; upserts the owner's private review draft |
| `GET /trips/{tripId}/integrations/tripit/drafts/{providerTripId}` | Trip owner | `200`: `{draft,committed:false}`; `404` if absent |
| `DELETE /trips/{tripId}/integrations/tripit/drafts/{providerTripId}` | Trip owner | `200`: `{discarded:true,committed:false}`; never deletes committed itinerary |

Session token is an opaque 256-bit value in the `__Host-travel_session` Secure/HttpOnly/SameSite=Strict cookie. The companion `__Host-travel_csrf` cookie is Secure/SameSite=Strict but not HttpOnly; the same token is in JSON. For authenticated cookie mutations send exact allowlisted `Origin` **and** `X-Travel-CSRF` from `csrfToken`; missing/wrong values are denied. The token is hashed in D1 and bound to the session. `GET /auth/session` can recover the CSRF value after a reload. Anonymous browser flows validate `Origin` when provided; no cookie means CLI/no-origin bootstrap, invite and recovery requests are accepted (bootstrap still needs its separate key). A stale/revoked cookie does not block anonymous recovery/invite flows when origin is valid. Public flows are rate limited; session cookies expire by default after 14 days, invite tokens after 60 minutes, and recovery tokens after 365 days. Recovery/invite tokens are random single-use bearer proofs; share them through a separate trusted family channel, never logs or a URL. Rotate recovery tokens from an active owner session if lost; the original owner is the only global recovery account. The API does not provide an email/identity provider in M01.

## Private Worker gateway and D1

The API sends no data or tokens to a public D1/R2 URL. The Worker should implement the following **private outbound** contract:

- `GET http://travel-data.internal/health`: 2xx means available; `{status:"ok"}` is suitable.
- `POST http://travel-data.internal/query`: JSON `{sql,params}`, where `sql` is a single SQLite statement and `params` is a positional array (use `?` placeholders). Return `{success:true,results:[{column:value}],meta?:...}`; use D1 `.all()` so `RETURNING` rows are returned. Values are strings/numbers/null. Invalid SQL/failed query should return non-2xx (e.g. `400`/`500`); API returns sanitized `503` and does not log SQL/params.
- `GET /documents/{key}`: raw bytes, `404` if absent. `PUT /documents/{key}`: raw `application/octet-stream`; 2xx on success. Keys are generated/opaque, not public URLs. No public R2 binding; every API document operation checks membership in D1 first.

M01 migration: `infra/d1/migrations/0001_m01.sql`. From `infra/worker` (once Worker agent integrates it), a disposable check can use `wrangler d1 execute <database> --local --file ../d1/migrations/0001_m01.sql` twice. The migration is idempotent and keeps `schema_migrations`. Auth state transitions use single-statement `INSERT ... RETURNING` plus SQLite triggers, so D1 does not need multi-statement transaction support. Back up disposable D1 with `wrangler d1 export <database> --local --output <safe-temp-file>`, then restore to an empty disposable database with `wrangler d1 execute <database> --local --file <safe-temp-file>` (review the backup for secrets before storing it; never commit it). Production backup/restore and deployed D1/R2 transaction/trace verification are not claimed here and still require the owner’s Cloudflare account/credentials and the Worker agent’s wiring.

M02 migration: `infra/d1/migrations/0002_m02.sql`. Apply it after M01 to a disposable D1 using `wrangler d1 execute <database> --local --file ../d1/migrations/0002_m02.sql`. The synthetic import is owner-only and repeatable; real Singapore source data remains blocked pending owner access and approval.

M08's [normalized import contract](../../docs/m08-import-contract.md) and [TripIt calendar preview](../../docs/m08-tripit-calendar.md) are separate from the M02 synthetic import and require no external credentials.

OTel emits request and gateway spans, request/denial/gateway counters, durations and structured request logs. Only operation names/outcomes/statuses are retained; URL paths, raw queries, headers, credentials, SQL parameters, names and document keys are stripped from spans/logs. W3C context is propagated by standard .NET HTTP instrumentation. No OTLP collector/retention policy is assumed.

## TripIt configuration and boundaries

Set `Travel:TripIt:Enabled=true`, `ConsumerKey`, `ConsumerSecret`, `CallbackUrl` (the exact public HTTPS `/api/v1/integrations/tripit/callback` endpoint), and `TokenProtectionKey` (base64-encoded 32 random bytes) via protected runtime configuration. Consumer credentials and protection keys are never supplied by the browser, committed, returned, or logged. The protection key must remain stable across instances and restarts; retain and rotate it through an owner-approved secret-management process. Losing it invalidates stored OAuth credentials and requires fresh owner authorization. The adapter encrypts token and secret separately with AES-GCM and binds each to its state ID; raw provider data is never stored.

The official v1 documentation describes OAuth 1.0 HMAC-SHA1 and instructs the consumer to discard tokens when the user asks it to forget; it does not document a remote revocation endpoint. Revocation therefore deletes local credentials and owner-selected drafts immediately and reports `local_only` by default; the owner can separately revoke an application's authorization from their TripIt account's applications page. An optional `Travel:TripIt:RevocationUrl` can be set only to an owner-qualified HTTPS `api.tripit.com/oauth/` endpoint; when configured it is signed and called after local deletion. If remote revocation fails, the response still reports local `revoked:true` and `providerRevocation:"failed"` with `warning:"provider_revocation_failed"`. No remote endpoint is guessed or contacted in tests. Provider qualification and live verification are separate owner-authorized gates.

Membership and invite cleanup is best-effort after the committed access change; it must not turn a successful invite redemption into a failed response or withhold the single-use session cookie. The standalone API and Azure Functions adapter run the durable cleanup worker for interrupted cleanup. Provider warnings are sanitized on both list and object responses; private provider warning descriptions are never returned.

When remote revocation is configured, transient failures retry up to five times with exponential delays from 30 seconds to 15 minutes; terminal provider denials are retired immediately. Local-only revocation rows are purged without decryption or provider calls.

Draft previews and selection accept at most 100 object pages, 2,500 provider objects and 2,000,000 aggregate UTF-8 bytes. Selection also checks the escaped Cosmos envelope before saving; excess data returns `502 tripit_draft_too_large`. Both operations recheck trip ownership and the captured authorization between provider calls and before returning. Cosmos uses Strong reads for those checks and rechecks ownership and generation when saving or discarding a draft; saving also requires the stored access credential to be the one captured for the read, so a replacement that keeps the generation returns `409`. If Strong reads are unavailable, the operation fails closed. A demoted owner receives `403` at the access check, and in-flight revocation or replacement returns `409` without exposing a partial draft. The legacy D1 TripIt migration is `0014_m08_tripit.sql` (version 14); M07 freshness owns 11, M02 itinerary editing owns 12, and M08 import owns 13 on its stacked branch. Wrangler tracks complete filenames: an existing D1 database that applied `0011_m08_tripit.sql` will reapply the idempotent renamed file and gain version 14 without deleting version 11 or existing TripIt data. Cosmos does not use these migrations.

M05 suggestion snapshots own D1 version 21 and the itinerary ordering index owns version 22; these do not overlap M08 import version 13 or the M04 consent migrations at 15-20.

Reservations map air to `Flight`, lodging to `Lodging`, car/parking/rail/transport to `GroundTransport`, and cruise/restaurant/activity to `Itinerary`, preserving `providerType`. Directions, map, notes and weather are read-only `Unknown` items with explicit warnings when fields are missing; no unrecognized provider fields are committed. A `Warning` from TripIt is surfaced as `provider_warning`, without reflecting provider text. Throttling returns `429` and a sanitized `retryAfter` when supplied; denied or expired provider access returns `403` with `tripit_authorization_denied` for provider `401`, preserving the valid Travel session. Provider failures never reflect raw bodies. OpenTelemetry emits only fixed TripIt operations/outcomes and coarse request duration; no provider IDs, tokens, private fields or URLs are telemetry tags.
