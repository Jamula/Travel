# Travel on Azure Free

Travel targets a dedicated Azure subscription and resource group. Static Web Apps Free hosts the Blazor PWA and manages the .NET 10 isolated HTTP Functions runtime. Cosmos DB for NoSQL is the default data provider; the template defines a Free Tier account, a 1,000 RU/s shared database and a `data` container. Preview uses a separate Static Web App and an isolated `preview-data` container in the same database, without additional provisioned throughput. There is no separate Functions or monitoring resource in the template. [Managed runtime support][runtime] and [API limits][api] apply, including `/api` routing and a 45-second request limit.

## Build the Azure packages

From the repository root with the .NET 10 SDK:

```powershell
pwsh -NoProfile -File .\infra\azure\publish.ps1
```

The static package is `artifacts\azure\web\wwwroot`; the managed Functions package is `artifacts\azure\api`. The runtime setting is copied to the static package root. The deployed Functions package currently exposes only `GET /api/live`. It checks host liveness, not application readiness; sign-in, trips, documents and MCP are **not available on the deployed Azure host**. Do not point custom DNS at the foundation.

`infra\azure\main.bicep` references the existing `travel-web` Free app and declares Cosmos Free Tier, database/container and optional container-scoped data RBAC. Static Web Apps Free does not support managed identity; no role is assigned unless an owner-approved `cosmosPrincipalId` is supplied. The same template creates `travel-web-preview` (Free), its own Cosmos container, and optional preview-only RBAC via `previewCosmosPrincipalId`. It does not create a GitHub connection. Use the existing Travel resource group and dedicated subscription. Cloudflare is not required for hosting or data; it remains optional only for legacy feedback protection.

After provisioning, run `pwsh -NoProfile -File infra/azure/configure-cosmos.ps1 -CosmosAccountName <actual-account-name>` to configure distinct Cosmos containers and allowed origins on the two apps. The script discovers their Azure-generated hostnames, removes obsolete numbered `Travel__AllowedOrigins__*` keys when the origin list shortens, and preserves unrelated settings and secrets; it never sets the legacy preview slot. Configure distinct `Travel__BootstrapSecret` values separately through protected Azure app settings; never commit them. The tenant policy rejects password credentials, so Free hosting uses separate Microsoft Entra service principals with certificate credentials. Run `infra/azure/configure-service-principal.ps1` for production and with `-Preview` for preview; it stores `AZURE_TENANT_ID`, `AZURE_CLIENT_ID` and the protected PFX in `Travel__CosmosClientCertificate` only in each app's Azure settings, preserving unrelated settings. When using custom names, pass the same `-SiteName` and `-Container` to the service-principal script as the selected site's `-SiteName`/`-Container` or `-PreviewSiteName`/`-PreviewContainer` in `configure-cosmos.ps1`; preview defaults to `travel-web-preview` and `preview-data`. The private key is sent only over HTTPS in memory, never in command arguments, logs, shell history or source control; production credentials are never reused in preview. The API loads the PFX in memory with an ephemeral key set; Cosmos key auth remains disabled.

The local integration branch now also contains an in-process Azure Functions adapter that reuses the existing ASP.NET API pipeline and exposes `/api/v1/{*path}`, `/api/mcp/{*path}`, `/mcp/{*path}` and `/healthz`. Static Web Apps forwards managed Functions only under `/api`; use `/api/mcp` for bearer clients. The `/mcp` route remains available to direct Functions clients, and `/api/v1/mcp` remains the cookie/CSRF compatibility route. Its tests verify anonymous auth/MCP `401`, cookie/CSRF forwarding and explicit `503` when persistence is unavailable. It is not part of the deployed foundation until the Cosmos adapter and live gates are ready.

## Release

The latest foundation is deployed to the existing `travel-web` Free app in `rg-travel`:

- Production: `https://blue-flower-061bd8910.5.azurestaticapps.net`
- Legacy preview slot: `https://blue-flower-061bd8910-preview.centralus.5.azurestaticapps.net` (not used by the new workflow).
- New preview: `https://lively-beach-0225d8e10.6.azurestaticapps.net`, provisioned separately from production by `infra/azure/main.bicep`.

The legacy endpoints return `200` at `/` and `{"status":"alive"}` at `/api/live`. The production deployment was explicitly requested as a foundation; `/api/v1/auth/session` currently returns `404`. Do not point custom DNS at it until the full app is ready.

The manual `Deploy Travel to Azure` workflow runs the same release gates as Cloudflare, packages only the exact gated commit once, and reuses that immutable artifact for preview and production. Production can only run from `main` or a `v*` tag; preview permits arbitrary refs but must never receive the production token. Configure GitHub environments as follows:

| Scope | Setting | Purpose |
| --- | --- | --- |
| `preview` secret | `AZURE_STATIC_WEB_APPS_PREVIEW_API_TOKEN` | Deployment token from **only** `travel-web-preview`; never copy the production token. |
| `production` secret | `AZURE_STATIC_WEB_APPS_API_TOKEN` | Deployment token from `travel-web`; never expose it to preview. Protect production with required reviewers and trusted refs. |
| Repository variable | `AZURE_TRAVEL_PREVIEW_URL` | Required HTTPS origin of the separate preview app, as returned by Bicep. |
| Repository variable | `AZURE_TRAVEL_PRODUCTION_URL` | Optional override for the known production origin above; it must differ from preview. |
| Each environment, secrets | `AZURE_TRAVEL_RELEASE_SESSION`, `AZURE_TRAVEL_RELEASE_CSRF`, `AZURE_TRAVEL_RELEASE_MCP_TOKEN` | Separate synthetic owner session, CSRF token and trip-scoped read MCP token for that environment; never use a real traveler session. |
| Each environment, variable | `AZURE_TRAVEL_RELEASE_TRIP_ID` | ID of that environment's synthetic trip, owned by the release session. |
| `preview` variable | `AZURE_TRAVEL_REQUIRE_API` | Defaults to `true`; set `false` only for an explicitly foundation-only manual preview. Production always overrides it to `true`. |

Provision a synthetic owner and trip separately in each data environment, using its distinct protected bootstrap secret. Capture the session and CSRF tokens from the secure cookies (and the trip ID from the bootstrap response); rotate the credentials before the 14-day session expiry. Use that session to mint a `read` MCP token for the configured trip through `/api/v1/mcp/authorizations`, with the allowed origin and CSRF header; set the protected environment secret to that token immediately before a manual release and rotate it before its maximum one-hour expiry. Do not log tokens or use a real trip. The same `travel.get_trip` probe runs through `/api/mcp` in preview and production using only `Authorization: Bearer <token>`; anonymous auth/MCP requests must return `401`, authenticated session and MCP tools must return real successes, and `/api/v1/health` must return `{"status":"ok"}` from persistence. The public `/api/live` remains only a host-liveness check. A 401 alone never passes the full gate.

When production is selected, preview is automatically deployed and verified **before** the production job starts. Production then verifies the identical packages after upload. If post-deployment verification fails and a prior verified artifact exists, the workflow restores it with the production token and the current deployment script, then rechecks the same surface; the run remains failed. The previous artifact must come from a separate successful run of this workflow, with a successful production job and successful verification/save steps, from `main` or a `v*` tag that resolves to the run's commit. It is recorded only after successful production verification, retained for up to 90 days (subject to repository policy), and is never taken from an unverified or preview run. The first production run has no automatic baseline; if none is available, or restoration fails, manually redeploy a known-good trusted `v*` tag or `main` commit through this workflow, verify it independently, and investigate before retrying the failed release. Do not use the preview token for production recovery.

## Gates for a usable rollout

- Adapt the existing API to Functions without depending on ASP.NET Core endpoint routing or middleware running automatically. Verify authorization, secure session cookies and CSRF, imports, and bearer MCP compatibility under `/api/mcp`.
- Design the Cosmos persistence layer around atomic operations. Travel's existing SQLite triggers and queries cannot run against Cosmos DB for NoSQL. Microsoft documents [transactional batches][batch] within one container and logical partition; test the owner bootstrap, invite redemption, and membership updates explicitly.
- Do not provision persistent data until the $0 boundary is verified. [Cosmos Free Tier][cosmos] covers 1,000 provisioned RU/s and 25 GB per eligible account; the [throughput cap][throughput] is not a storage cap. The target subscription has no spending limit. An Azure budget or delayed storage metric is not a hard stop. Account for indexes, documents, backups and any other metered services before accepting real data.
- Preserve privacy-filtered OpenTelemetry when wiring the application operations. Keep metered telemetry exporters disabled unless their cost controls have been verified.
- Exercise the full app on its Azure-generated hostname before adding the two Travel CNAMEs in Microsoft 365. The `www` and `s` `/travel` links are separate website changes.

[runtime]: https://learn.microsoft.com/en-us/azure/static-web-apps/languages-runtimes
[api]: https://learn.microsoft.com/en-us/azure/static-web-apps/apis-overview
[cosmos]: https://learn.microsoft.com/en-us/azure/cosmos-db/free-tier
[throughput]: https://learn.microsoft.com/en-us/azure/cosmos-db/limit-total-account-throughput
[batch]: https://learn.microsoft.com/en-us/azure/cosmos-db/transactional-batch
