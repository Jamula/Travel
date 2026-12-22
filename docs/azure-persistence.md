# Azure Cosmos persistence foundation

This is an opt-in data-plane adapter; it does not provision resources and does not change the default D1/SQLite gateway. It requires `Microsoft.Azure.Cosmos` and the SDK's explicit `Newtonsoft.Json` dependency. The application does not need the Azure management-plane Cosmos package.

## Parent wiring

Register a singleton `CosmosClient` configured with the account endpoint and `TokenCredential` (managed identity in Azure), then call `services.AddCosmosGateway(databaseName, containerName)` **after** `AddTravelApi`. The extension replaces only `IWorkerGateway`; the existing API, options and Azure project are intentionally unchanged. For development, an explicit emulator connection string can instead be used with the SDK; no endpoint or key is included here. The container must already exist, use `/partitionKey` as its partition key, and have default indexing enabled. The adapter uses the fixed partition key `travel`; it does not create a database/container or switch providers based on an environment variable. The parent should gate registration behind an explicit configuration choice and preserve D1 when it is not configured. No Azure resources were provisioned.

Use an identity with data-plane item read/query/write and container metadata read permissions (for example Cosmos DB Built-in Data Contributor); the `/healthz` probe reads container metadata. Do not configure Cosmos diagnostics that log request/response bodies, headers, SQL parameters or private data. The adapter emits only safe operation/outcome telemetry and `data.system=cosmos`; it never includes raw SQL or values in errors or telemetry. Token and CSRF values are hashed by existing application code; command documents retain identifiers, not raw sensitive values. Documents and synthetic import data are stored in Cosmos, not D1 or R2. The adapter is not a migration tool: existing D1 data is not automatically copied.

## Contract and operations

`CosmosGateway.IsSupported(sql)` checks exact constant text (ordinal); queries also validate the exact placeholder count. Arbitrary SQL, altered formatting, triggers and migrations are never executed. Unsupported commands and incorrect arity fail closed as `DataUnavailableException` (the API's existing 503 boundary); they never fall through to D1. The exact supported constants are:

| Area | SQL constants |
| --- | --- |
| M01 | `Sql.Health`, `Session`, `Bootstrap`, `Invite`, `InviteTarget`, `Redeem`, `Recovery`, `RotateRecovery`, `RevokeSession`, `RevokeMemberSession`, `Trips`, `Trip`, `Member`, `EditTrip`, `Members`, `ChangeMember`, `RemoveMember`, `Document`, `SaveDocument` |
| M02 | `ImportSql.Import`, `Itinerary`, `Reservations`, `Sources`, `Source`, `UpdateSource`, `ClearStale`, `Documents`, `Document`, `Conflicts`, `Transportation`, `Readiness` |
| M03 | `M03Sql.Trips`, `Trip`, `TripCreate`, `Settings`, `Lifecycle`, `Member`, `Templates`, `Template`, `TemplateEntries`, `TemplateCreate`, `TemplateUpdate`, `TemplateDelete`, `Clone`, `ClonedEntries`, `RollbackClone` |
| M04 | `M04Sql.Messages`, `Message`, `Trip`, `Command`, `Conflicts`, `Conflict`, `History`, `Identities`, `Identity`, `IdentityLink`, `IdentityUnlink`, `Create`, `EditMessage`, `EditTrip` |
| M05 | `McpSql.Grant`, `Revoke`, `Authenticate`, `Find`, `Command`, `Suggestions` |
| M06 | `IntegrationSql.Trip`, `Revoked`, `Revoke`, `Event`, `State`, `Fallback`, `ReadFallback` |
| M07 | `M07Sql.Access`, `Trip`, `Reminder`, `ReminderByKey`, `Reminders`, `Schedule`, `Retry`, `Due`, `ClaimDue`, `Finish`, `Interrupted`, `Sources`, `Source`, `Freshness`, `Entries`, `Entry`, `AddEntry`, `Itinerary`, `Reservations` |

All data uses the same logical partition to support cross-entity transactional batches. Each mutation includes an ETag-protected coordinator document, so global owner/slug/identity uniqueness and last-owner rules cannot race. The adapter retries optimistic conflicts up to ten times and rejects transactions above Cosmos's 100-operation limit; it never splits an atomic operation into independently committed pieces. Session revocation may touch every active session for an owner, and interrupted reminder recovery can touch many reminders; when a transaction would exceed the SDK limit it returns 503 without partial writes. This is a deliberately bounded single-partition foundation, not an unbounded multi-tenant design: there is no cross-partition transaction or distributed saga, and a single partition has a 20 GB service limit. Individual documents are bounded by Cosmos's 2 MB limit; raw uploads are capped at the API's 1,048,576 bytes (base64 encoded in the SDK document). Synthetic import and template entries are packed to avoid one operation per fixture record.

The store abstraction permits deterministic fake tests for contract behavior, transaction rollback/retry and privacy. The real SDK store uses point reads, parameterized fixed-partition queries and `TransactionalBatch`; it has not been exercised against an emulator or Azure account in this change. Optional emulator use requires a separately configured endpoint; no provisioning or cost commitment is part of this work.
