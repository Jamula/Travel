# Connect an assistant to Travel MCP

Travel exposes a stateless MCP Streamable HTTP endpoint. It is **not** an stdio server or a public, unauthenticated tool registry. The same trip membership and roles as the PWA apply.

An anonymous `401` from Azure `/api/mcp` was observed; that proves routing at the time checked, not a connected ChatGPT account. Local bearer-token MCP exists, and provider-neutral OAuth discovery merged in [PR #28](https://github.com/Jamula/Travel/pull/28) after the deployed revision `275a477`; it is not claimed live here. See the [ChatGPT synthetic connection and evidence guide](m05-chatgpt-connection.md) for [issue #67](https://github.com/Jamula/Travel/issues/67), and [the parent integration issue](https://github.com/Jamula/Travel/issues/24) for the live gate.

For independently reproducible security-gate checks and the remaining live verification requirements, see [MCP security-gate evidence](mcp-security-gates.md) ([issue #77](https://github.com/Jamula/Travel/issues/77): denials, revocation, and replay/idempotency). [Issue #92](https://github.com/Jamula/Travel/issues/92) separately owns exact consequential approvals.

## 1. Choose the endpoint

| Environment | Endpoint |
| --- | --- |
| Local Aspire | `http://localhost:5080/mcp` |
| Azure (when deployed) | `https://travel.jamula.net/api/mcp` (or `<azure-generated-origin>/api/mcp`) |

Azure Static Web Apps forwards managed Functions under `/api`; `/mcp` remains a direct Functions/local alias, and `/api/v1/mcp` remains a cookie/CSRF compatibility alias for the PWA, not an OAuth resource. The transport supports JSON-RPC `POST`, not SSE subscriptions or session creation: `GET` and `DELETE` at the MCP root return `405` for an authenticated caller. An assistant must support remote HTTP MCP and static bearer headers, or an owner-approved OAuth integration that can issue tokens this API actually accepts. DNS, TLS and M01 live routing are verified for `travel.jamula.net`; the anonymous MCP endpoint now returns `401`, not `404`. Local tests and anonymous live routing do not establish a live ChatGPT connection.

## 2. Obtain a trip-scoped token

1. Open the PWA and sign in through **Traveler access**. If you do not have access, ask the trip owner for an invitation; see [traveler setup](traveler-setup.md).
2. Open **Help** > **MCP access** (or go to `/help#mcp`), select the trip and scope, and choose **Create MCP token**.
3. Use `read` for assistants that only inspect trips/suggestions. Choose `write` only if the assistant needs trip-title updates or explicit approval actions; a viewer cannot write even with a write token.
4. Copy the token immediately and store it in your MCP client's protected secret store. It is displayed once, and it never belongs in Git, screenshots, public issues or chat. The grant ID is shown separately for revocation.
5. The default expiration is 60 minutes; the API accepts 60-3600 seconds. The token also stops working when its originating Travel session expires, is logged out or is revoked; removing trip membership also removes access. Use a fresh token as needed.

If you cannot use the PWA, an authenticated owner/editor/viewer can call `POST /api/v1/mcp/authorizations` (or `/api/mcp/authorizations` on Azure, or `/mcp/authorizations` directly) with their Travel session cookie, allowlisted `Origin` and `X-Travel-CSRF` header. The request body is `{"tripId":"<UUID>","scope":"read","expiresInSeconds":3600}`. The response contains `id`, `token`, `tripId`, `scope` and `expiresAt`. This is not a public minting endpoint.

## 3. Configure the client

Configure a remote/HTTP MCP server named `travel` with the endpoint above and a bearer header:

```text
Authorization: Bearer <your-trip-scoped-token>
```

For a VS Code workspace that supports remote HTTP MCP, an example `.vscode/mcp.json` is:

```json
{
  "inputs": [
    {
      "type": "promptString",
      "id": "travel-token",
      "description": "Travel MCP token for this trip",
      "password": true
    }
  ],
  "servers": {
    "travel": {
      "type": "http",
      "url": "https://travel.jamula.net/api/mcp",
      "headers": {
        "Authorization": "Bearer ${input:travel-token}"
      }
    }
  }
}
```

Use `http://localhost:5080/mcp` instead for local Aspire. Do not paste the token into the JSON itself. Other clients may call this a remote HTTP/SSE setting; select HTTP transport and enter the header through their secret mechanism. The API only implements the stateless POST transport; no stdio command or SSE connection is provided.

The owner’s ChatGPT account was used to inspect **Plugins > Add > Add custom MCP server**. The UI offered **OAuth**, **No authentication**, and **OAuth or no authentication**; it did not offer a static bearer-header field. Do not choose unauthenticated access for Travel. The documented endpoint is `https://travel.jamula.net/api/mcp`; select OAuth only with an owner-approved issuer and configuration. The API advertises OAuth discovery only when an owner explicitly configures an authorization server; it does not implement OAuth token issuance or accept arbitrary provider-issued access tokens. Do not configure an issuer merely to make a connector appear connected: static trip-scoped grants remain supported, and external token interoperability must preserve traveler/trip/session mapping. No provider, client ID, client secret, or OAuth credential is bundled with Travel. Follow the [synthetic connection guide](m05-chatgpt-connection.md) for the owner-operated verification and evidence.

This MCP configuration does not automatically enable traveler sign-in through Hotmail/Microsoft, Gmail/Google, Facebook/Meta, LinkedIn, or other OIDC providers. M04 owns named provider registrations and account linking; each requires owner-approved registration and live verification. LinkedIn publishes OIDC discovery, but it is not configured here. The separate Travel external tenant currently has an email/password user flow; that is not direct Hotmail, Gmail, Facebook, or LinkedIn sign-in. No live M04 provider registration is claimed.

When an owner has selected a real authorization server, the provider-neutral app settings are:

| Setting | Value |
| --- | --- |
| `Travel__McpPublicOrigin` | The explicit public HTTPS origin, for example `https://travel.jamula.net`; never a path, query, fragment or embedded credentials. Development localhost HTTP is allowed. |
| `Travel__McpAuthorizationServers__0` | The exact HTTPS issuer URL advertised by the owner-approved provider (including its tenant path, if present); distinct issuer URLs can be added at indexes `1`, `2`, etc. |
| `Travel__McpOAuthScopes__0` | Optional, exact OAuth scope token approved for this resource; add distinct scopes at further indexes. Omit if no scope is agreed. These are not automatically the `read`/`write` grant scopes below. |
| `Travel__McpOAuthAudience` | Canonical HTTPS MCP resource: `https://travel.jamula.net/api/mcp` for ChatGPT, or the configured public origin or `/mcp` alias when that is the intended resource. Without it, external tokens remain disabled. The token's `aud` must equal this value unless the issuer explicitly overrides it with `TokenAudience` below. |
| `Travel__McpOAuthIssuers__0__Issuer` | The same exact issuer listed in `McpAuthorizationServers`; optional per-issuer algorithm allowlist and pinned HTTPS `JwksUri` are `Travel__McpOAuthIssuers__0__Algorithms__0` and `Travel__McpOAuthIssuers__0__JwksUri`. Without a pin, discovery fetches only same-origin signing keys from approved issuer metadata. The Worker allows only the exact normalized pinned URL when a pin is present, even if the issuer or pin hostname is different. |
| `Travel__McpOAuthIssuers__0__TokenAudience` | Optional exact issuer token `aud` override when the issuer uses an application GUID or API URI rather than the canonical MCP resource. For example, Entra uses the MCP application GUID as token `aud`; the canonical MCP resource remains `https://travel.jamula.net/api/mcp`. |

For the active Azure production site, `infra/azure/configure-mcp-oauth.ps1` applies only these public MCP settings and preserves unrelated settings and secrets. The checked-in [public production configuration](../infra/azure/mcp-oauth.json) records the owner-approved issuer, pinned JWKS, token audience and scope mappings already used in [PR #36](https://github.com/Jamula/Travel/pull/36). It contains no credentials; the MCP app registration, client credentials (if required), and approval to use them remain owner-managed. The file is a reproducible input, not evidence that settings have been applied. Run it after M05 is deployed; do not enable an issuer against an older build that cannot validate external tokens.

```powershell
pwsh -NoProfile -File infra/azure/configure-mcp-oauth.ps1 -ConfigurationFile infra/azure/mcp-oauth.json -WhatIf
pwsh -NoProfile -File infra/azure/configure-mcp-oauth.ps1 -ConfigurationFile infra/azure/mcp-oauth.json
```

`-WhatIf` validates the manifest and reports the setting count without calling Azure. The actual command requires authenticated Azure CLI access and explicit operator authorization. The script owns issuer index `0`; it preserves unrelated settings and other issuer indexes, and removes its own stale indexed settings and optional JWKS/token audience when omitted. It reads settings after confirmation and replaces them in one in-memory request using Azure's `ETag`/`If-Match`; it fails closed when the snapshot lacks an ETag or Azure rejects a stale snapshot. App-settings writers share a site-scoped local mutex; if operators or CI can run from different hosts, supply the same `-SettingsLockUri` to `configure-mcp-oauth.ps1`, `configure-cosmos.ps1` and `configure-service-principal.ps1`. It must be an existing dedicated Azure Blob URL (no SAS or credentials in Git/chat); the operator needs Blob Data Contributor access and must serialize manual portal/CLI writes separately. The scripts acquire an infinite lease and release it on completion; if a process is forcibly terminated, the operator must inspect and explicitly break the abandoned lease before retrying. The public origin must be the exact canonical HTTPS origin (no trailing slash); the canonical MCP resource is `https://travel.jamula.net/api/mcp`. For preview, explicitly approve the issuer and use a separate copy of the public configuration with that environment's own public origin/audience and `-SiteName travel-web-preview`; do not copy production credentials or assume preview approval. For another owner-approved issuer, pass `-PublicOrigin`, `-Audience`, `-Issuer` and, when needed, `-JwksUri`, `-TokenAudience`, `-Scopes`, `-ScopeGrants` and `-Algorithms` explicitly instead of a configuration file. Do not combine the file and explicit settings.

To verify public metadata without Azure CLI, credentials or a token, run:

```powershell
node infra/azure/verify-mcp-oauth.mjs
node infra/azure/verify-mcp-oauth.mjs --issuer-only`nnode infra/azure/verify-mcp-oauth.mjs --build-id <64 hexadecimal release revision>
```

The verifier uses the checked-in manifest by default (or an explicit configuration-file argument). Use Node 22.18 or later in the 22.x line, or Node 24.2 or later; unsupported runtimes fail explicitly rather than silently skipping verification. By default it requires anonymous `401` with the exact `Bearer resource_metadata` challenge, matching public/managed RFC 9728 resource metadata, exact issuer discovery, matching pinned JWKS and at least one usable approved signing key with a unique key ID/algorithm pair. `--issuer-only` performs only the issuer discovery and JWKS checks, even if Travel still returns bare `Bearer`, omits the challenge header, or is not yet deployed; it makes no request to Travel. It returns `resourceMetadataVerified: false` (the default mode returns `true` after checking it); both modes return `tokenClaimVerified: false` and `chatgptConnectionVerified: false`. Algorithms default to `RS256`, as in the Azure settings script; set explicit algorithms only when approved. It tries the standard RFC 8414 path followed by OIDC discovery for the exact issuer when the first is unavailable or malformed; when the provider exposes a separately approved discovery endpoint on the issuer or pinned JWKS origin, pass `--discovery-url <exact approved HTTPS URL>` (and optionally `--origin`/`--audience` for an approved preview copy). The optional manifest field `discoveryUrl` is verifier-only, is not written to Azure, requires an explicit `jwksUri` pin and fails immediately if unusable; the API itself does not use a custom discovery URL. The checked-in manifest uses the OIDC endpoint on the already-pinned `traveljamula.ciamlogin.com` origin: it returns the exact GUID-host issuer and the exact custom-domain JWKS pin. The issuer-host OIDC endpoint returns the same issuer but advertises GUID-host JWKS instead; the custom-domain endpoint avoids an incorrect pin mismatch without changing the owner-approved pin or introducing an unapproved origin. The verifier does not follow arbitrary redirects, issue tokens, mutate anything or claim a real ChatGPT connection. The manifest's `tokenAudience` is the exact expected JWT `aud`, not the canonical MCP `resource`; this read-only check cannot verify an actual token claim or a separate MCP app registration. Confirm those and the provider's authorization-code/PKCE and ChatGPT client-registration support with the owner before claiming the connector works. For [#66](https://github.com/Jamula/Travel/issues/66), a successful issuer-only check is provider-side evidence only: the owner still needs to apply the settings after the M05 deployment and rerun the default check, then separately confirm registration and actual token claims.

Default public mode also checks the anonymous JSON-RPC `2.0` error `-32001` for the `initialize` request ID. To pin verification to an exact successful production release, pass `--build-id <64 hexadecimal release revision>` (not a short Git SHA): the verifier first requires public `GET /api/live` to return `200`, `status: "alive"` and a matching `buildId`. Without `--build-id`, it does not claim a revision. Do not combine `--build-id` with `--issuer-only`; that mode does not verify the Travel endpoint.`n`nThe Cloudflare Worker release owns the non-secret OAuth wiring in `infra/worker/configure-release.mjs`. Configure the GitHub environment variables `TRAVEL_PRODUCTION_MCP_OAUTH_CONFIG`, `TRAVEL_PRODUCTION_MCP_OAUTH_AUDIENCE` and `TRAVEL_PRODUCTION_MCP_OAUTH_SCOPES` for production, and the corresponding `TRAVEL_PREVIEW_*` names for preview. They are not shared or defaulted to production. No scopes are advertised unless explicitly configured; a configured issuer without an audience advertises discovery but does not enable external token verification. The canonical audience must match that environment's configured public origin and be the origin itself, `/mcp`, or `/api/mcp`.

`MCP_OAUTH_CONFIG` is a JSON array (not an object or a single URL). Each item has a required `issuer` and optional `jwksUri`, `tokenAudience`, `algorithms`, `scopes` and `scopeGrants`. `tokenAudience` is an exact per-issuer token `aud` override (a GUID or suitable absolute URI); it does not replace the canonical MCP resource in discovery or the `MCP_OAUTH_AUDIENCE` setting. `MCP_OAUTH_SCOPES` is a JSON array of distinct OAuth scope tokens (comma/whitespace-separated tokens are also accepted); these are the exact owner-approved names advertised to clients. If this variable is omitted, explicit per-issuer `scopes` are combined; an explicit empty array suppresses them. Optional `scopeGrants` explicitly maps external scope names to `read` or `write` for that issuer; advertised names other than the built-in `read`/`write` and `travel:read`/`travel:write` must be mapped by an issuer and require a canonical audience. Bare `read`/`write` and `travel:read`/`travel:write` remain supported token aliases. Do not place secrets in these variables.

Example for the selected Entra external tenant (public identifiers only):

```json
[{
  "issuer": "https://06b3fa70-2f4e-4e65-87fe-bad522ac2705.ciamlogin.com/06b3fa70-2f4e-4e65-87fe-bad522ac2705/v2.0",
  "jwksUri": "https://traveljamula.ciamlogin.com/06b3fa70-2f4e-4e65-87fe-bad522ac2705/discovery/v2.0/keys",
  "tokenAudience": "49b3e142-2061-4918-8928-4ca4d638957e",
  "algorithms": ["RS256"],
  "scopeGrants": {
    "api://49b3e142-2061-4918-8928-4ca4d638957e/read": "read",
    "api://49b3e142-2061-4918-8928-4ca4d638957e/write": "write"
  }
}]
```

For production, set `TRAVEL_PRODUCTION_MCP_OAUTH_AUDIENCE` to `https://travel.jamula.net/api/mcp` and `TRAVEL_PRODUCTION_MCP_OAUTH_SCOPES` to `["api://49b3e142-2061-4918-8928-4ca4d638957e/read","api://49b3e142-2061-4918-8928-4ca4d638957e/write"]`. Entra tokens use bare `scp` values `read`/`write`; the fully qualified names are advertised to clients, not substituted for the token audience. The same issuer/pin may be approved separately for preview, but its canonical audience must be the preview origin plus `/api/mcp`.

External access tokens are verified for issuer, exact audience, expiry, signing key and scope. They must also have an explicit trip-grant binding: an authenticated Travel member binds the issuer and subject from a signed access-token proof to a live grant for their own trip. The same external subject can have only one live grant binding, so select the trip deliberately. External `travel:read`/`read` can only read; `travel:write`/`write` cannot elevate a read grant or a viewer. Static trip-scoped grants remain supported and are not replaced by OAuth.

Cosmos stores a point-read subject index for new bindings and retains a tombstone when a binding is removed; legacy bindings without an index are still resolved with a strong-consistency grant scan and rechecked against the grant. The subject is hashed, and revoking or unbinding a grant fences that subject without affecting a newer grant bound to it. Synthetic API and Cosmos tests cover expired or mismatched proofs, index-backed resolution without grant scans, and legacy fallback.

An existing grant can be bound using authenticated `PUT /api/v1/mcp/authorizations/{id}/binding` (or the `/api/mcp` and `/mcp` aliases) with the Travel cookie, allowed origin and CSRF header. The request is `{"issuer":"<exact issuer>","subject":"<issuer subject>","proof":"<signed provider access token>"}`; the proof must match that issuer and subject and the configured MCP audience. The same binding fields can be supplied when minting a grant. Use `DELETE` at the same binding path to remove OAuth access without revoking the static token, or revoke the entire grant as described below. Never log or paste the proof token; send it only to Travel over HTTPS.

Without an authorization server configured, anonymous requests return `401` with `WWW-Authenticate: Bearer`; discovery returns `404` rather than inventing a provider. When configured, `/mcp` advertises `/.well-known/oauth-protected-resource/mcp` and `/api/mcp` advertises `/api/mcp/.well-known/oauth-protected-resource` in the challenge. The Azure-prefixed URL is intentionally advertised so it stays under the managed Functions `/api` boundary. Canonical RFC 9728 metadata is also served at `/.well-known/oauth-protected-resource/api/mcp` and `/.well-known/oauth-protected-resource` (root defaults to the `/api/mcp` resource) by the API and a dedicated Azure Functions discovery route. M01 implements same-origin `302` redirects from those two public root paths to the matching `/api/.well-known/oauth-protected-resource/...` Functions routes, preserving the PWA fallback for ordinary routes. The Worker forwards the canonical root and `/api/.well-known/oauth-protected-resource/...` paths directly to the API, as well as `/mcp`; ordinary PWA routes retain their fallback. The same resource-specific metadata is available under `/api/.well-known/oauth-protected-resource/...` for a managed Functions redirect that changes the request path. No forwarded host is trusted to construct metadata.

To test without a client, use PowerShell. The token must come from a protected variable; do not put it in command history:

```powershell
$token = Read-Host "Travel MCP token" -MaskInput
$headers = @{
  Authorization = "Bearer $token"
  Accept = "application/json, text/event-stream"
  "MCP-Protocol-Version" = "2025-11-25"
}
$base = "http://localhost:5080/mcp"
$init = @{
  jsonrpc = "2.0"; id = 1; method = "initialize";
  params = @{
    protocolVersion = "2025-11-25"; capabilities = @{};
    clientInfo = @{ name = "manual-check"; version = "1.0" }
  }
} | ConvertTo-Json -Depth 8
Invoke-RestMethod -Method Post -Uri $base -Headers $headers -ContentType "application/json" -Body $init
$list = '{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}'
Invoke-RestMethod -Method Post -Uri $base -Headers $headers -ContentType "application/json" -Body $list
Remove-Variable token
```

## 4. Use the tools

| Tool | Scope | Notes |
| --- | --- | --- |
| `travel.get_trip` | Read | Returns title, slug, revision, role and dates for the selected trip. |
| `travel.suggest_itinerary` | Read | Returns sourced planning suggestions only; excludes reservation-linked itinerary entries and never confirms or books a reservation. |
| `travel.update_trip` | Write | Changes trip title; requires editor/owner, current revision and an idempotency key. |
| `travel.approve_action` | Write | Approves/rejects one exact action/target; approval expires after ten minutes and is single-use. |
| `travel.external_action` | Write | Simulates `booking`, `payment` or `seat_change` only. Requires exact approval and an idempotency key; never performs a real external action. |
| `travel.send_feedback` | Authenticated, including read grants | Creates a public GitHub issue. Requires `kind`, `title`, `details` and explicit `publish:true`; no `tripId` is accepted or attached. |

Trip tools require `tripId` in `tools/call` arguments. A grant is trip-bound; mint separate grants for separate trips. `read` permits read tools and global feedback; it does not permit trip writes. A cookie session defaults to read-only for trip tools; mint a `write` grant to enable trip writes. A viewer remains read-only for trip data regardless of scope.

`travel.suggest_itinerary` accepts `tripId` plus optional `sourceKey` (a trip-local source key) and `prompt` (up to 500 characters to narrow matching suggestions). It is read-only: viewers can call it, but cannot write even with a `write` grant. It returns sourced planning suggestions only; itinerary entries linked to reservations are excluded. Each suggestion includes `title`, `sourceId`, `sourceReference`, `sourceStatus` and nullable `sourceCheckedAt`: the ID and reference identify the source, while status and the last-checked timestamp describe provenance and freshness. A missing check time is `null`, not proof of freshness; stale or missing provenance never silently books anything. The source's freshness is not a reservation confirmation.

The result and each suggestion have `confirmed=false`; each suggestion has `status="suggested"`. The overall status is `suggested` when suggestions are returned, or `unverified` with an empty `suggestions` array when no matching source or prompt yields suggestions. Even a source with `sourceStatus="confirmed"` does not confirm a reservation: these suggestions are planning only. No suggestion changes trip data or performs a booking, and a viewer cannot write trip data. If itinerary or source freshness changes repeatedly across a paged read, the tool returns `503` with JSON-RPC `-32000` and no partial results; retry the same read.

Feedback is an explicit public side effect, not a trip operation. Call `travel.send_feedback` only after the user approves publication; use `kind` `Bug`, `Feature` or `General`, a 3–120 character title and 10–4,000 character details. Do not include private trip data, names, booking references or access tokens. Authenticated MCP feedback does not require a browser Turnstile challenge; it uses the same GitHub issue capture as the PWA and returns `{issueUrl}`. If GitHub capture is unavailable, the tool returns `503` with the direct issue link. A retry after an unconfirmed GitHub response can duplicate an issue; check GitHub before retrying.

## 5. Revoke and troubleshoot

- Revoke a grant from **Help** > **MCP access** while its ID is still visible, or send authenticated `DELETE /api/v1/mcp/authorizations/{id}` (or `/api/mcp/authorizations/{id}` on Azure, or `/mcp/authorizations/{id}` directly) using the Travel session cookie, allowed origin and CSRF header. Logging out, session expiry and membership removal also invalidate access.
- `401`: token missing, expired, revoked, or its Travel session ended. Mint a new token.
- `403`: wrong trip, insufficient scope, viewer attempting a write, invalid origin/CSRF for cookie auth, or an unapproved consequential action.
- `404`: unknown or inaccessible trip; the response deliberately does not distinguish the two.
- `405`: use `POST` for MCP requests; this server does not implement GET streaming or DELETE sessions.
- `409`: revision conflict or idempotency key reused for different content. Refresh the trip and use a new key for a new operation.
- `503`: data service unavailable; check deployment/gateway health.

Monitoring records discovery as `mcp.discovery` with `ok` or `not_found` when OAuth is unconfigured. Protocol authentication failures record `unauthorized` under fixed operations such as `mcp.initialize`, `mcp.tools.list` and `mcp.tools.call`; unknown methods use `mcp.unknown`.

Never share a grant token, use a production token against a local instance, or put tokens into prompts, public issues or screenshots.

### Owner verification for M05

Historical public checks observed `200` at `https://travel.jamula.net/` and `/api/live`, and `401` at `/api/v1/auth/session` and anonymous `GET /api/mcp`. Anonymous `POST /api/mcp` with `initialize` returned JSON-RPC `401` with code `-32001`. The canonical `/.well-known/oauth-protected-resource/api/mcp` redirected `302` to `/api/.well-known/oauth-protected-resource/api/mcp`, which returned `404` when no OAuth issuer was configured; that deployment did not yet include M05's `WWW-Authenticate` challenge. These are historical observations, not current evidence of an OAuth deployment or a ChatGPT connection.

Use the [#67 synthetic connection and evidence guide](m05-chatgpt-connection.md) for the owner-operated OAuth connector, `initialize`, `tools/list`, and `travel.get_trip` receipt. [#66](https://github.com/Jamula/Travel/issues/66) owns issuer configuration and [#76](https://github.com/Jamula/Travel/issues/76) owns subject binding; [#77](https://github.com/Jamula/Travel/issues/77) separately owns wrong-trip and wrong-subject denials, viewer write denial, revocation, and replay/idempotency. [#92](https://github.com/Jamula/Travel/issues/92) separately owns exact consequential approvals. A successful synthetic read alone does not close those gates or [#24](https://github.com/Jamula/Travel/issues/24).
