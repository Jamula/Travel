# M05: Connect ChatGPT to a synthetic Travel trip

This is the owner-operated evidence guide for [issue #67](https://github.com/Jamula/Travel/issues/67), under [M05 / #24](https://github.com/Jamula/Travel/issues/24). It does not assert that a connector is live. The production entry gates are [#66: issuer configuration](https://github.com/Jamula/Travel/issues/66), then [#76: subject binding](https://github.com/Jamula/Travel/issues/76); [#50: protected credentials](https://github.com/Jamula/Travel/issues/50) remains an external gate. [#77](https://github.com/Jamula/Travel/issues/77) owns wrong-trip, viewer and revocation security tests; do not report them as covered by this guide. [MCP setup](mcp-setup.md) has transport, token and configuration details.

## 1. Confirm readiness before connecting

| Check | Required evidence |
| --- | --- |
| Owner approval | The owner approves the exact production endpoint, issuer, audience, scopes and use of their ChatGPT account for a disposable synthetic trip. No provider secret belongs in this guide or Git. |
| Deployment | Obtain the full 64-character deployed SHA from the successful production release; public `GET https://travel.jamula.net/api/live` must return `200` with `status: "alive"` and matching `buildId`. Liveness alone is not application readiness. Recheck the revision after any redeploy or rollback; if it changes, repeat the connector checks. |
| OAuth discovery | Anonymous `GET https://travel.jamula.net/api/mcp/.well-known/oauth-protected-resource` must return `200` with `resource` exactly `https://travel.jamula.net/api/mcp`, the approved issuer in `authorization_servers`, `bearer_methods_supported` containing `header`, and the explicitly approved `scopes_supported` if configured. The anonymous `POST /api/mcp` JSON-RPC `initialize` should return `401` / `-32001` and advertise the same discovery URL in `WWW-Authenticate`. A bare `Bearer` challenge or a discovery `404` is not ready. The canonical `/.well-known/oauth-protected-resource/api/mcp` route is a `302` redirect to the API route; capture the final route, not just the redirect. |
| Client compatibility | The approved issuer must support authorization code + PKCE, MCP `resource` audience propagation, and ChatGPT client registration (CIMD or DCR as supported by that issuer). Confirm which method was actually used; do not assume provider support from documentation or a green local test. |
| Travel access | A dedicated disposable synthetic trip, such as slug `m05-synthetic-chatgpt`, must exist. Obtain its trip UUID privately from the operator's protected fixture record; `travel.get_trip` takes that UUID as `tripId` and has no slug lookup. The account used for the connector must have an active Travel membership and a live, trip-scoped `read` grant bound to the proven external issuer/subject. A bound grant is tied to its originating Travel session; it must still be live. Record only a binding confirmation, never the subject or proof token. The grant's static token is not a substitute for OAuth from ChatGPT. |

If a gate is missing, record it as **blocked** with the owning issue and the next measurable action; do not submit a connector or claim that it works. The operator or owner must perform any deployment, issuer/subject configuration and credential handling through their approved path. This guide does not request credentials.

## 2. Connect in the owner's ChatGPT account

1. Use the owner-approved ChatGPT account. The UI previously offered **Plugins > Add > Add custom MCP server**; menu labels may differ. Use a recognizable connector name such as `travel`, endpoint `https://travel.jamula.net/api/mcp`, and **OAuth**. The inspected UI did not offer a static bearer-header field. Do not choose **No authentication** or **OAuth or no authentication** to bypass the protected endpoint.
2. Complete OAuth in the owner-approved account and record the observed registration method and permission/consent mode, if exposed. Do not paste a token, code, client secret, cookie, proof, recovery material, or raw OAuth URL into ChatGPT chat, Git, logs, screenshots or an issue. Do not record account email, account ID or external subject.
3. Trigger tool discovery in ChatGPT and capture a sanitized connector receipt showing it actually obtained the MCP tools. The protocol sequence is `initialize`, `notifications/initialized` (if the client sends it), `tools/list`, then `tools/call` for `travel.get_trip`. The supported versions are `2025-03-26`, `2025-06-18`, and `2025-11-25`; the server returns `2025-11-25` when it does not support the requested version. For `initialize`, record the negotiated version and server `Travel` / `1.0.0` if exposed. Do not claim protocol observations hidden by the UI; if only a connector/tool list is visible, identify that explicitly and capture the missing observation separately.
4. Before the read, the operator must provide the synthetic trip UUID privately to ChatGPT in its prompt (for example, **"Use Travel MCP to read only the dedicated synthetic trip with tripId `<synthetic trip UUID>` and slug `m05-synthetic-chatgpt`. Return its slug and role; do not write or publish anything."**). Replace the placeholder privately; the slug is only a fixture label, not a substitute for `tripId`. Do not include the UUID in published evidence, screenshots or Git; if a transcript or tool log exposes it, redact it before publication. If the UI does not expose a call log, capture the observable connector/tool call or sanitized transcript and compare the response to the known synthetic fixture; a manual REST call or a local test is supporting evidence, not a substitute for the ChatGPT receipt.
5. Record the observed `travel.get_trip` call: confirm privately that `tripId` identifies the dedicated synthetic trip without publishing the UUID; the result must match the synthetic slug and title known to the operator, return the expected role (for example `owner`), and have `isError: false`. The server returns `structuredContent` and a text block containing the same result; record only selected, non-sensitive fields. Do not invoke `travel.update_trip`, `travel.approve_action`, `travel.external_action` or `travel.send_feedback` for #67. A static bearer call, public anonymous `401`, connected-badge screenshot or local test cannot establish #67 by itself.

If a step fails, capture only the sanitized HTTP status / JSON-RPC error code, affected step and a next action. `401` / `-32001` on an authenticated call can indicate a missing/expired token, binding or Travel session; `403` / `-32003` for a different trip is not evidence of this trip's read access; `404` / `-32004` is deliberately generic for an unknown/inaccessible trip; `503` / `-32000` means data unavailable. Do not expose raw requests/responses to debug them. Recheck the revision if failures follow a deploy.

## 3. Copy this evidence template into #67 or its evidence PR

Use this template only for observed results. Keep `not run` / `not observed` explicit; do not fill unknown fields with guesses. The synthetic fixture alias and slug are safe to publish only if they contain no private data. Never include a trip UUID, subject, raw JWT, OAuth authorization URL or full response; publish only independently reviewed, selected fields. No private data, credentials, recovery material or account identifiers belong in Git or public issues.

```text
Issue: #67
Evidence state: blocked | partial | verified (ChatGPT synthetic read)
Observed UTC date/time (start-end):
Operator/owner approval: approved / not observed (do not identify the ChatGPT account)
Production release run URL:
Full deployed revision (64 hex):
GET /api/live: HTTP / status / buildId (matches revision: yes/no/not observed)
Public origin / connector URL:
OAuth discovery URL / HTTP / resource / approved issuer / bearer_methods_supported / scopes:
Configured token audience override (if different; public identifier only) / JWKS URL (if public and approved):
OAuth client ID / registration URL (only if public and owner-approved; never a secret):
External scope -> Travel grant mapping (if customized):
Anonymous initialize: HTTP / JSON-RPC code / advertised resource_metadata URL:
ChatGPT connector name / auth mode / consent or permission observed:
OAuth registration method observed (CIMD / DCR / not exposed):
Synthetic fixture alias / slug (no private values):
Synthetic trip UUID supplied privately before the ChatGPT read (yes/no/not observed; no identifier):
Travel grant: read / live / bound to approved issuer+subject (yes/no/not observed; no identifiers)
ChatGPT initialize: observed / not exposed; HTTP / JSON-RPC code (if exposed); protocol / server name / version:
ChatGPT notifications/initialized (if sent): HTTP / not observed / not exposed:
ChatGPT tools/list: observed / not exposed; HTTP / tool names (or sanitized tool-list receipt reference):
ChatGPT travel.get_trip: observed / not observed; tripId matched the synthetic UUID privately (yes/no/not observed); HTTP / JSON-RPC result or error / isError:
Read result: synthetic slug / title-match (yes/no) / role / revision (if exposed; no raw response):
Sanitized connector receipt / transcript or screenshot reference (no credentials or private trip data):
Remaining blockers / owning issue / next measurable action:
```

For #67, **verified** requires an actual owner-operated ChatGPT connector receipt and a successful synthetic `travel.get_trip` read on the exact revision, with sanitized discovery/tool-list evidence. A local test, public discovery, a manual bearer request or a connected badge is supporting evidence only. Keep any #77 security evidence separate and leave #67 open if its own exit criteria are not satisfied.
