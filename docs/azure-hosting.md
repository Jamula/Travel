# Travel on Azure Free

Travel targets a dedicated Azure subscription and resource group. Static Web Apps Free hosts the Blazor PWA and manages the .NET 10 isolated HTTP Functions runtime; there is no separate Functions, storage, or monitoring resource in the template. The repository already targets .NET 10. [Managed runtime support][runtime] and [API limits][api] apply, including `/api` routing and a 45-second request limit.

## Build the Azure packages

From the repository root with the .NET 10 SDK:

```powershell
pwsh -NoProfile -File .\infra\azure\publish.ps1
```

The static package is `artifacts\azure\web\wwwroot`; the managed Functions package is `artifacts\azure\api`. The runtime setting is copied to the static package root. The only Functions route is `GET /api/live`. It checks host liveness, not application readiness; sign-in, trips, documents and MCP are **not implemented in the Azure host**. Do not publish these packages as a live Travel application or point custom DNS at them.

`infra\azure\main.bicep` declares only the Static Web App with SKU `Free`, with no GitHub connection. Use the existing Travel resource group and the dedicated subscription. Leave Microsoft 365 DNS, the Cloudflare account, and other apps unchanged.

## Gates for a usable rollout

- Adapt the existing API to Functions without depending on ASP.NET Core endpoint routing or middleware running automatically. Verify authorization, secure session cookies and CSRF, imports, and MCP compatibility under `/api/v1/mcp`.
- Design the Cosmos persistence layer around atomic operations. Travel's existing SQLite triggers and queries cannot run against Cosmos DB for NoSQL. Microsoft documents [transactional batches][batch] within one container and logical partition; test the owner bootstrap, invite redemption, and membership updates explicitly.
- Do not provision persistent data until the $0 boundary is verified. [Cosmos Free Tier][cosmos] covers 1,000 provisioned RU/s and 25 GB per eligible account; the [throughput cap][throughput] is not a storage cap. The target subscription has no spending limit. An Azure budget or delayed storage metric is not a hard stop. Account for indexes, documents, backups and any other metered services before accepting real data.
- Preserve privacy-filtered OpenTelemetry when wiring the application operations. Keep metered telemetry exporters disabled unless their cost controls have been verified.
- Exercise the full app on its Azure-generated hostname before adding the two Travel CNAMEs in Microsoft 365. The `www` and `s` `/travel` links are separate website changes.

[runtime]: https://learn.microsoft.com/en-us/azure/static-web-apps/languages-runtimes
[api]: https://learn.microsoft.com/en-us/azure/static-web-apps/apis-overview
[cosmos]: https://learn.microsoft.com/en-us/azure/cosmos-db/free-tier
[throughput]: https://learn.microsoft.com/en-us/azure/cosmos-db/limit-total-account-throughput
[batch]: https://learn.microsoft.com/en-us/azure/cosmos-db/transactional-batch
