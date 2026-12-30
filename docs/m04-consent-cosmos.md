# M04 consent and collaboration on Azure Cosmos

The consent/collaboration API targets the existing `travel` Cosmos database and the environment-isolated `data` (production) and `preview-data` (preview) containers. The Azure release workflow publishes packages only; it never deploys Bicep, modifies indexing or provisions paid resources. The Cosmos collaboration `ORDER BY` requires the following ascending composite index in **each** selected container:

```text
/type, /tripId, /collaborationActor, /collaborationCreatedAt, /collaborationId
```

`infra/azure/main.bicep` already defines it alongside the reminder indexes. Existing containers do **not** acquire it from an API package or from Aspire's `CosmosIndexing.EnsureContainerAsync`: that initializer runs only in the local Aspire host. The managed Functions adapter starts and stops the registered collaboration backfill independently of reminder enablement; it does not start the inner HTTP host or unrelated background services. The backfill runs immediately and then once per minute, retries unavailable data without exposing private values, and is only registered when real Cosmos is configured. It does not create indexes.

## Operator prerequisite and release gate

Before enabling a release that uses collaboration queries, the operator must apply the current Bicep indexing policy to every existing target container and wait for transformation. This is a deliberate infrastructure update, not part of the release package. Use the approved subscription and `rg-travel`, preserve the existing Cosmos account/database/container names, and use `deploymentEnvironment=preview` or `production` to select the target. For example, using the same parameter values as the original deployment:

```powershell
az deployment group create --resource-group rg-travel --template-file infra/azure/main.bicep --parameters deploymentEnvironment=preview cosmosAccountName=<actual-account>
az deployment group create --resource-group rg-travel --template-file infra/azure/main.bicep --parameters deploymentEnvironment=production cosmosAccountName=<actual-account>
```

The existing Bicep Free Tier and 1,000 RU/s hard cap are unchanged. Do not switch Free Tier off or introduce another metered resource. Confirm the subscription's Free Tier allowance before provisioning; a budget is not a hard stop. The gate is required even for an initial-bootstrap release; it checks infrastructure, not release-account credentials. The preview gate precedes preview deployment, and the independent production gate precedes production deployment (and any rollback); a failed gate prevents that upload.

The owner must also confirm that every serving and automatic-rollback artifact understands invitation fences and purge replay markers. An older writer can ignore those protections, so the owner must fence incompatible versions or disable that rollback path before enabling group revocation/purge mutations. This is a protected deployment decision, not a local test or a reason to provision paid resources. See the [linked rollout review](https://github.com/Jamula/Travel/pull/144#discussion_r5080427870).

Configure these GitHub environment/repository variables (environment values take precedence; do not share production credentials with preview):

| Variable | Purpose |
| --- | --- |
| `AZURE_COSMOS_READINESS_CLIENT_ID` | Dedicated, read-only Microsoft Entra application/client ID for the gate. |
| `AZURE_COSMOS_READINESS_TENANT_ID` | Microsoft Entra tenant ID. |
| `AZURE_COSMOS_READINESS_SUBSCRIPTION_ID` | Approved Azure subscription ID. |
| `AZURE_COSMOS_RESOURCE_GROUP` | Existing resource group, normally `rg-travel`. |
| `AZURE_COSMOS_ACCOUNT` | Existing globally unique Cosmos account name; no endpoint or secret. |
| `AZURE_COSMOS_DATABASE` | Optional; defaults to `travel`. |
| `AZURE_COSMOS_PREVIEW_CONTAINER` / `AZURE_COSMOS_CONTAINER` | Optional; default to `preview-data` / `data` respectively. |

The gate uses GitHub OIDC (no client secret). Configure a federated credential on the dedicated identity for `repo:Jamula/Travel:environment:preview` and/or `repo:Jamula/Travel:environment:production`, with issuer `https://token.actions.githubusercontent.com` and audience `api://AzureADTokenExchange`. Prefer distinct identities per environment. The identity needs ARM Reader (or equivalent `Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers/read`) on the selected account and Cosmos **Built-in Data Reader** on each selected container, including `readMetadata` and query permissions. The API runtime identity is not reused for the gate. GitHub job permissions request only `id-token: write`; the gate does not mutate Azure data or configuration.

To run the same gate locally with an approved operator login (no secret output):

```powershell
az login
az account set --subscription <approved-subscription>
$env:AZURE_COSMOS_RESOURCE_GROUP = 'rg-travel'
$env:AZURE_COSMOS_ACCOUNT = '<actual-account>'
$env:AZURE_COSMOS_DATABASE = 'travel'
$env:AZURE_COSMOS_CONTAINER = 'preview-data'
node infra/azure/run-cosmos-index.mjs
```

The script checks the management-plane policy, requests data-plane index transformation progress and verifies that Cosmos executes the exact production `ORDER BY` with a synthetic trip/actor and `SELECT TOP 1 VALUE 1` (no private record or field is returned). It waits up to 12 attempts for progress to reach `100`; if the progress header is absent, it still requires that Cosmos execute the `ORDER BY` successfully. Missing policy, failed authentication, invalid progress, exhausted retries or a failed query stop release. Rerun once the operator confirms that the index transformation has completed. The policy and readiness are prerequisites; they are not live verification of consent or authenticated application behavior.
