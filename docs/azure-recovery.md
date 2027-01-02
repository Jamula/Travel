# Azure recovery: disposable data restore

Issue [#51](https://github.com/Jamula/Travel/issues/51) requires a verified production recovery artifact **and** an independently reproducible disposable restore of synthetic data and access. The release artifact and data restore are different gates. Never run this procedure against real trip data, a production container, or an operator's global-owner session. No paid resource or cloud mutation is required for the local tests.

## Production artifact status

- The production workflow saves `azure-production-known-good-<run-id>-<run-attempt>` only after a normal, fully authenticated production release; `initial_bootstrap=true` explicitly skips saving it. The artifact is the immutable static/API package and deployment scripts, not a Cosmos data backup.
- [Run 51164787361](https://github.com/Jamula/Travel/actions/runs/51164787361) succeeded for revision `275a4771be7090a15e3197a259f75a725b49d1244b415c9db1bacfb8974dc196` in initial-bootstrap mode. Production public routes passed, but `Save verified production artifact for recovery` was skipped; only the intermediate `azure-release-*` package was saved. It is not a recovery baseline.
- [Run 51196150156](https://github.com/Jamula/Travel/actions/runs/51196150156) failed preview preflight for revision `6948589470003eab6e91a48248f8706cc2d929321ca6a017f44b6c9ce5906d60`: the preview environment had no release session, CSRF or trip ID. The production job was skipped; no baseline was saved. The artifact listing showed no `azure-production-known-good-*` artifact at inspection time.
- The next operator gate is to provision a separate, invited synthetic release account for each environment, configure the protected preview and production session/CSRF/trip settings, then run a **normal** production release (not `initial_bootstrap`). Use the exact full revision and successful production save step as evidence. Do not place tokens in Git, chat or logs.
- The repository has no production Cosmos data export/restore command or verified Cosmos data backup. The disposable restore below verifies the application data path, not Azure's backup/restore service or production recovery. The `M07` trip archive/restore API is a separate per-trip lifecycle operation; it is not a recovery of the global owner, sessions, memberships or private document payloads.

## Reproduce a synthetic Cosmos restore

From the repository root:

```powershell
dotnet test tests/Travel.Api.Tests/Travel.Api.Tests.csproj --filter FullyQualifiedName~CosmosRecoveryTests
```

The default `Fake_Cosmos_snapshot_restores_synthetic_records_roles_and_private_document_in_fresh_store` test runs without credentials or network access. It seeds synthetic owner/editor/viewer membership, a trip, sessions and a private document via `CosmosGateway`, exports all stored items, serializes the artifact to an isolated in-memory representation, deletes the source records and verifies the source is empty, then restores into a fresh fake. It compares stable item IDs/types/trip scope/data, all three roles (including the indexed minimal-membership read), trip records, hashed session/CSRF access, consumed invitations and private document bytes. It also verifies an unrelated user/trip is denied, raw synthetic tokens are absent from the artifact, and a repeated restore cannot overwrite an already populated target. It is a deterministic fixture check, not proof of an Azure restore.

The opt-in `Emulator_Cosmos_snapshot_restores_synthetic_records_roles_and_private_document_after_source_deletion` test exercises the SDK on a disposable **localhost** Cosmos emulator. Start an isolated emulator with a local-only port and no cloud credentials. The `TRAVEL_TEST_COSMOS` variable must be a connection string with a loopback account endpoint; the test refuses other endpoints. The command below uses the emulator's default HTTP mode on localhost port `8081`; use HTTPS instead if an existing emulator explicitly requires it. The [Microsoft emulator instructions](https://learn.microsoft.com/en-us/azure/cosmos-db/emulator-command-line-parameters) describe its public, non-production key.

If the emulator is not running, start a disposable instance with Docker (the local port and container name are examples; do not reuse an existing container):

```powershell
docker run -d --name travel-m01-recovery-emulator -p 127.0.0.1:8081:8081 mcr.microsoft.com/cosmosdb/linux/azure-cosmos-emulator:vnext-latest
```

The example `vnext` image exposes its public emulator key in its local helper script. Read it without printing it, then immediately build the connection string and run the test in the same shell. Skip only the startup step if the example emulator is already running; the key and connection-string steps still apply in a fresh shell:

```powershell
$env:TRAVEL_LOCAL_EMULATOR_KEY = docker exec travel-m01-recovery-emulator sh -c 'grep -oE "C2y6yDjf5[A-Za-z0-9+/=]+" /scripts/cosmoshell.sh | head -1'
$env:TRAVEL_TEST_COSMOS = 'AccountEndpoint=http://localhost:8081/;AccountKey=' + $env:TRAVEL_LOCAL_EMULATOR_KEY
dotnet test tests/Travel.Api.Tests/Travel.Api.Tests.csproj --filter FullyQualifiedName~Emulator_Cosmos_snapshot_restores_synthetic_records_roles_and_private_document_after_source_deletion
```

If the emulator is still starting, wait for `curl.exe -fsS http://localhost:8081/` to return HTTP `200` before running the test. For an existing emulator from a different image, obtain its public key from the linked Microsoft instructions and use the same connection-string assignment.

The test creates a unique disposable database and separate `source`/`target` containers. It seeds only fixed synthetic data, exports the full logical partition to JSON, deletes the source container, asserts that it is absent, then imports into the empty target with `CosmosStore.Commit` (an ETag-free, single-partition transaction). The fixture asserts that the snapshot fits in one batch and contains unique IDs and no source ETags; its expected trip, three memberships, three sessions and private document are explicit. It compares the same application reads and the canonical exported records before and after restore, verifies that replay into the populated target is rejected without changing records, and deletes the disposable database in `finally` with a separate, bounded cleanup token; cleanup failures do not obscure an existing failure. The checked-in test is safe to rerun: each invocation uses a new database name and refuses non-local endpoints. An emulator failure is not evidence of a production restore. To remove only the example emulator when finished:

```powershell
docker rm -f travel-m01-recovery-emulator
```

The artifact in these tests is intentionally held in memory and contains synthetic data only. The production package artifact is not a substitute for this data snapshot. The checked-in tests and this procedure are not evidence that a real production data backup, a production baseline, or operator recovery has been verified.
