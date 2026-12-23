# Azure Cosmos persistence foundation

Cosmos is the default data provider for Azure and local Aspire. The legacy D1/SQLite Worker gateway is opt-in only (`Travel:DataProvider=worker`). The adapter requires `Microsoft.Azure.Cosmos` and the SDK's explicit `Newtonsoft.Json` dependency; production authentication uses `Azure.Identity`. The application does not need the Azure management-plane Cosmos package.

## Parent wiring

`AddTravelApi` registers Cosmos by default. Production uses `Travel:CosmosEndpoint` and `DefaultAzureCredential`; local Aspire injects `ConnectionStrings:cosmos` from the emulator. `Travel:CosmosDatabase` defaults to `travel`, and `Travel:CosmosContainer` defaults to `data`. The container must already exist, use `/partitionKey`, and have default indexing enabled except for the encoded document payload. The adapter uses fixed partition `travel`; it does not create resources or fall back to D1 when Cosmos is unavailable. Set `Travel:DataProvider=worker` explicitly only for legacy development/tests.

Aspire models the Cosmos account, `travel` database and `data` container, runs the emulator with a named local volume, and waits for it before starting the API. Existing SQLite data is not copied automatically. For Azure, `infra/azure/main.bicep` defines a Free Tier account, 1,000 RU/s shared database throughput, a hard throughput cap and optional container-scoped data RBAC. The existing Static Web App is referenced, not changed. Supply `cosmosPrincipalId` to provision the role for an approved service principal or managed identity; no role is created when it is omitted. Storage beyond the Free Tier allowance can still incur cost.

The current Static Web App is on Free, which does not support managed identity. Microsoft also documents that managed Functions cannot use the site's identity for API access; a secretless API requires a separate Azure Functions app with its own managed identity and supporting storage, which is not guaranteed free. The current account was provisioned as `travel-bvww5at5dkdf4`, with database `travel` and container `data`. To keep the current Free hosting without adding metered resources, use a dedicated Microsoft Entra service principal with a certificate credential and container-scoped RBAC: `pwsh -NoProfile -File infra/azure/configure-service-principal.ps1`. The tenant policy rejects password credentials. The script stores `AZURE_TENANT_ID`, `AZURE_CLIENT_ID` and `Travel__CosmosClientCertificate` only in production Azure app settings and preserves unrelated settings. The private key is sent only over HTTPS in memory; it is never printed, committed, placed in command arguments or shell history, or logged. Run with `-Preview` to configure a separate identity for the isolated `preview-data` container. For custom names, pass `-SiteName` and `-Container` to match the selected environment in `configure-cosmos.ps1`; the service-principal script forwards them to Bicep for that environment's role scope. It appends a new certificate when explicitly rerun, so rotate it before expiry and remove obsolete credentials after rollout. The API loads the protected PFX in memory using an ephemeral key set. Cosmos key auth remains disabled.

Use an identity with data-plane item read/query/write and container metadata read permissions (for example Cosmos DB Built-in Data Contributor); the `/healthz` probe reads container metadata. Do not configure Cosmos diagnostics that log request/response bodies, headers, SQL parameters or private data. The adapter emits only safe operation/outcome telemetry and `data.system=cosmos`; it never includes raw SQL or values in errors or telemetry. Token and CSRF values are hashed by existing application code; command documents retain identifiers, not raw sensitive values. Documents and synthetic import data are stored in Cosmos, not D1 or R2. The adapter is not a migration tool: existing D1 data is not automatically copied.

## Contract and operations

`CosmosGateway.IsSupported(sql)` checks exact constant text (ordinal); queries also validate the exact placeholder count. Arbitrary SQL, altered formatting, triggers and migrations are never executed. Unsupported commands and incorrect arity fail closed as `DataUnavailableException` (the API's existing 503 boundary); they never fall through to D1. The exact supported constants are:

| Area | SQL constants |
| --- | --- |
| M01 | `Sql.Health`, `Session`, `Bootstrap`, `Invite`, `InviteTarget`, `Redeem`, `Recovery`, `RotateRecovery`, `RevokeSession`, `RevokeMemberSession`, `Trips`, `Memberships`, `Trip`, `Member`, `EditTrip`, `Members`, `ChangeMember`, `RemoveMember`, `Document`, `SaveDocument` |
| M02 | `ImportSql.Import`, `Itinerary`, `Reservations`, `Sources`, `Source`, `UpdateSource`, `ClearStale`, `Documents`, `Document`, `Conflicts`, `Transportation`, `Readiness` |
| M03 | `M03Sql.Trips`, `Trip`, `TripCreate`, `Settings`, `Lifecycle`, `Member`, `Templates`, `Template`, `TemplateEntries`, `TemplateCreate`, `TemplateUpdate`, `TemplateDelete`, `Clone`, `ClonedEntries`, `RollbackClone` |
| M04 | `M04Sql.Messages`, `Message`, `Trip`, `Command`, `Conflicts`, `Conflict`, `History`, `Identities`, `Identity`, `IdentityLink`, `IdentityUnlink`, `Create`, `EditMessage`, `EditTrip` |
| M05 | `McpSql.Grant`, `Revoke`, `Authenticate`, `Find`, `Command`, `Suggestions` |
| M06 | `IntegrationSql.Trip`, `Revoked`, `Revoke`, `Event`, `State`, `Fallback`, `ReadFallback` |
| M07 | `M07Sql.Access`, `Trip`, `Reminder`, `ReminderByKey`, `Reminders`, `Schedule`, `Retry`, `Due`, `ClaimDue`, `Finish`, `Interrupted`, `Sources`, `Source`, `Freshness`, `Entries`, `Entry`, `AddEntry`, `Itinerary`, `Reservations` |

All data uses the same logical partition to support cross-entity transactional batches. Each mutation includes an ETag-protected coordinator document, so global owner/slug/identity uniqueness and last-owner rules cannot race. The adapter retries optimistic conflicts up to ten times and rejects transactions above Cosmos's 100-operation limit; it never splits an atomic operation into independently committed pieces. Session revocation may touch every active session for an owner, and interrupted reminder recovery can touch many reminders; when a transaction would exceed the SDK limit it returns 503 without partial writes. This is a deliberately bounded single-partition foundation, not an unbounded multi-tenant design: there is no cross-partition transaction or distributed saga, and a single partition has a 20 GB service limit. Individual documents are bounded by Cosmos's 2 MB limit; raw uploads are capped at the API's 1,048,576 bytes (base64 encoded in the SDK document). Synthetic import and template entries are packed to avoid one operation per fixture record.

The single-region Azure account must use `Strong` consistency so release membership queries see prior writes from other API clients. The operator must approve and apply that account change separately before deploying this API; package upload does not change Cosmos account consistency. Verify `az cosmosdb show --name <account> --resource-group rg-travel --query consistencyPolicy.defaultConsistencyLevel -o tsv` returns `Strong`. Ordinary client reads default to `Session` to preserve the lower RU cost; only membership reads and index migration explicitly use `Strong`. Strong reads on a single-region account use roughly twice the RU of equivalent Session reads; the database still shares its 1,000 RU/s hard cap, so do not raise provisioned throughput without explicit owner approval.

Memberships are indexed by top-level `memberUserId`. The request path never backfills: it checks indexed memberships and a bounded set of up to 100 legacy unindexed membership records, so a legacy writer cannot silently hide another trip after the first request. If more than 100 unindexed records remain, it fails closed with `503`; do not increase that limit on the request path. The operator can run a bounded, resumable migration ahead of deployment or whenever the endpoint reports a backlog. It processes up to 25 records per invocation by default, ETag-protects changes and can safely be rerun; after a conflict it may be retried on the next invocation. The query returns only matching membership IDs/roles and never scans trip documents or returns trip details. Existing writers may continue to create unindexed records during transition; the read path still checks for them, and migration should be rerun until zero remain.

With an operator-authorized data-plane identity (for example Cosmos DB Built-in Data Contributor) and separate approval for the account consistency change, run:

```powershell
$env:TRAVEL_COSMOS_ENDPOINT = 'https://<account>.documents.azure.com:443/'
$env:TRAVEL_COSMOS_DATABASE = 'travel'
$env:TRAVEL_COSMOS_CONTAINER = 'data'
dotnet run --project infra/azure/MembershipIndexMigration -- --limit 25
```

The output is only `updated=<count>`; rerun until it reports zero, separately for `preview-data` when applicable. The migration does not use application secrets or real trip data and does not change account consistency. A `Session`-configured account rejects the Strong request; do not bypass that failure or deploy as authenticated-ready before operator verification.

The store abstraction permits deterministic fake tests for contract behavior, transaction rollback/retry and privacy. The real SDK store uses point reads, parameterized fixed-partition queries and `TransactionalBatch`. Azure resource provisioning and local emulator verification are separate from application-level restore and transaction acceptance.

## M03: opt-in deployed multi-trip verification

`infra/azure/verify-m03.mjs` is an operator-run probe for the deployed Azure Functions-to-Cosmos API. It is separate from the release liveness/MCP check and is not a deployment, CI production mutation, or a substitute for M01 routing/readiness. It defaults to read-only; it does not bootstrap users or create accounts. No real trip data, global-owner sessions or recovery tokens are accepted for this probe.

Provision two disposable synthetic trip-owner accounts (not the global operator) and two distinct trips in the target environment:

1. Use the operator's protected session to create two dedicated trips with slugs such as `m03-synthetic-a` and `m03-synthetic-b`. The probe rejects slugs outside `m03-synthetic-`.
2. For each trip, invite a separate synthetic account as `owner` through `POST /api/v1/auth/invites`, then redeem each invitation in a fresh cookie-free client through `POST /api/v1/auth/accept-invite`. Use distinct display names, and store each account's session cookie and matching CSRF token privately; do not use the global-owner account or a real traveler's session. The script enforces that neither account is the global owner, and that A cannot access B and B cannot access A before membership changes. This setup does not assume Microsoft, Google, Meta or any other traveler identity provider; it uses the current Travel invitation/session flow. Separate invited accounts are required even if the same provider is later used for both. The existing release viewer account is not a substitute for either trip-owner account.
3. Inject the protected session/CSRF values using the operator's secret environment (never as command-line values, in Git or in logs): `M03_A_SESSION`, `M03_A_CSRF`, `M03_B_SESSION`, `M03_B_CSRF`. Set `M03_PUBLIC_ORIGIN` to the target Azure-generated HTTPS origin, `M03_BUILD_ID` to the exact 64-character deployed revision, and `M03_A_TRIP_ID` / `M03_B_TRIP_ID` to the two trip UUIDs. The probe checks `/api/live`'s build ID and authenticated `/api/v1/health` for Cosmos readiness. Missing configuration reports all absent names together and never prints values. No bootstrap secret, invite token, recovery token or global-owner session belongs in this process.

Run from the repository root with Node 22 or later:

```powershell
node infra/azure/verify-m03.mjs --read-only
node infra/azure/verify-m03.mjs --mutate-synthetic
```

Local integration compatibility can be run without credentials; the Azure Functions test exercises M03 dashboard, trip and lifecycle routing in-process, and the API test runs the same scenarios against SQLite and the deterministic Cosmos fake:

```powershell
dotnet test src/Travel.Azure/Tests/Travel.Azure.Tests.csproj --filter FullyQualifiedName~TravelHttpTests
dotnet test tests/Travel.Api.Tests/Travel.Api.Tests.csproj --filter FullyQualifiedName~MultiTripTests
dotnet test tests/Travel.Web.Tests/Travel.Web.Tests.csproj --filter FullyQualifiedName~TravelApiTests
node --test infra/worker/test/azure-m03.test.mjs
npm --prefix infra/worker run test:e2e -- dashboard.spec.js
```

The dashboard browser fixture covers empty and unscheduled states, creation, archive/restore revision protection and clearing inaccessible links/member data after a protected `404`. The browser fixture and verifier tests use synthetic responses; they are not live Azure/Cosmos evidence. The tracker [#19](https://github.com/Jamula/Travel/issues/19) retains the live acceptance gates for [#56](https://github.com/Jamula/Travel/issues/56), [#73](https://github.com/Jamula/Travel/issues/73) and [#75](https://github.com/Jamula/Travel/issues/75). The operator must provision the distinct synthetic trip-owner accounts described above; the protected M01 release-account setup [#50](https://github.com/Jamula/Travel/issues/50) remains a separate hard gate and does not by itself supply those accounts.

Read-only verifies separate account sessions, dashboard isolation and identical `404` errors for inaccessible/unknown trips. The mutation flag is an explicit operator action for disposable synthetic data only: it creates and deletes templates, clones two trips, temporarily adds/changes/removes B's membership on A, verifies viewer/editor/owner and last-owner rules, and archives/restores a clone while checking retained itinerary/settings and revision. It checks template entry order, itinerary dates and positions, the synthetic template source, and that no reservation or private sentinel is copied. It retries only `GET` requests on transient network failures, `429` or `503` (up to two retries); mutations are never retried automatically. It cleans up temporary membership and templates and archives both clones, because there is no trip-delete API; archived synthetic trips remain and must be identified by their `m03-synthetic-` slugs for later operator cleanup. If a mutation response is lost, it looks up only exact, run-specific synthetic template names and clone slugs before cleanup. A is used only for temporary B membership and a revision-only editor update (same title); B is never mutated. If interrupted, inspect A's membership and any still-active synthetic clones before rerunning; the probe refuses if B already has A access. It emits only check labels, numeric clone revisions and the public build revision, never account IDs, trip IDs, tokens, names or response bodies. Use the read-only command first; mutation mode requires explicit owner authorization for the target environment. No live production mutation or production acceptance is claimed by local tests.
