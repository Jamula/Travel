# M01: dedicated Azure release accounts

Issue [#50](https://github.com/Jamula/Travel/issues/50) is an operator setup and live-evidence gate under [#16](https://github.com/Jamula/Travel/issues/16). The local verifier and fixtures do not create accounts or prove that protected credentials exist. Do not bootstrap a real owner, use a real traveler session, put credentials in Git or logs, or modify Azure/GitHub protected settings from an agent.

## Operator setup for each environment

Repeat these steps independently for `preview` and `production`. The two data environments are separate: neither the global owner, release account, trip ID, session, CSRF nor deployment token may be shared between them. The global owner must already exist in each environment; if absent, the operator handles bootstrap and private recovery material separately under [#49](https://github.com/Jamula/Travel/issues/49).

1. Use the operator's session and matching CSRF token, with an allowed HTTPS origin, to create a trip through `POST /api/v1/trips`. Use `{"title":"Release verification","slug":"release-verification"}`. The slug must be exactly `release-verification` or have lowercase alphanumeric hyphen-separated suffixes, for example `release-verification-preview`. Keep the trip empty and synthetic; do not use a real trip or store private trip data in it. Capture its UUID as the dedicated trip ID for that environment.
2. With that same operator session, call `POST /api/v1/auth/invites` with `{"tripId":"<dedicated-trip-id>","role":"viewer"}`. Use a fresh cookie-free client to call `POST /api/v1/auth/accept-invite` with `{"token":"<invite-token>","displayName":"Synthetic release account"}`. Keep the invitation token private and single-use. Capture only the invited account's session cookie (`__Host-travel_session`) and matching `csrfToken` (also `__Host-travel_csrf`); do not use the global operator session.
3. With that invited account's cookie pair, call `GET /api/v1/auth/session`: `isOwner` must be explicitly `false`. Call `GET /api/v1/trips`: `trips` must contain exactly one row, with the dedicated UUID, `role: "viewer"` and the slug above. The account must not have access to a real trip or any other trip. The same read-only checks are enforced by the verifier before preflight mints an MCP token.
4. In the matching protected GitHub environment, set `AZURE_TRAVEL_RELEASE_SESSION` and `AZURE_TRAVEL_RELEASE_CSRF` as **secrets**, and `AZURE_TRAVEL_RELEASE_TRIP_ID` as an **environment variable**. Do not put a session or CSRF in a repository variable or in job logs. `AZURE_TRAVEL_RELEASE_MCP_TOKEN` is an optional environment secret only for standalone verification; the normal Azure workflow mints a fresh trip-scoped `read` MCP token in preflight and passes it privately to later steps in that same job. The preview and production jobs use distinct temporary paths; the token is not a GitHub output. The GitHub deployment token is separate and must remain environment-specific.
5. Run the `Deploy Travel to Azure` workflow normally (not `initial_bootstrap=true`) against an approved `main` revision or `v*` tag for production; selecting production also runs preview first. Leave `AZURE_TRAVEL_REQUIRE_API` at its default `true` for preview; production always requires it. Record the workflow run and exact 64-character revision showing successful authenticated preflight and verification in **both** environments. The account setup and live gate remain open until that evidence is available.

Sessions expire after 14 days. Before expiry, the operator invites the same dedicated trip again and replaces that environment's protected session/CSRF pair. The MCP token minted by preflight expires after at most one hour. Never use bootstrap or recovery to replace a release session, and never expose recovery material.

## Reproduce without live credentials

From the repository root, run:

```powershell
node --test infra/worker/test/azure-release.test.mjs infra/worker/test/azure-mcp-release.test.mjs
```

These tests cover environment-scoped wiring, explicit non-owner privilege, a single dedicated synthetic viewer trip, and refusal before token minting when those checks fail. The tests use only synthetic fixtures and do not modify protected credentials or Azure resources. For an operator-run standalone check, the verifier accepts `PUBLIC_ORIGIN`, `EXPECTED_BUILD_ID`, `RELEASE_SESSION`, `RELEASE_CSRF`, `RELEASE_TRIP_ID` and `RELEASE_MCP_TOKEN` through the environment; use a trip-scoped `read` token only. For production, `RELEASE_ENVIRONMENT=production` and a distinct `PREVIEW_ORIGIN` are required. The normal workflow does not require a pre-provisioned MCP token.
