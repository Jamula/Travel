# Connect an assistant to Travel MCP

Travel exposes a stateless MCP Streamable HTTP endpoint. It is **not** an stdio server or a public, unauthenticated tool registry. The same trip membership and roles as the PWA apply.

## 1. Choose the endpoint

| Environment | Endpoint |
| --- | --- |
| Local Aspire | `http://localhost:5080/mcp` |
| Azure (when deployed) | `https://travel.jamula.net/api/mcp` (or `<azure-generated-origin>/api/mcp`) |

Azure Static Web Apps forwards managed Functions under `/api`; `/mcp` remains a direct Functions/local alias, and `/api/v1/mcp` remains a cookie/CSRF compatibility alias for the PWA. The transport supports JSON-RPC `POST`, not SSE subscriptions or session creation: `GET` and `DELETE` at the MCP root return `405` for an authenticated caller. An assistant must support remote HTTP MCP and static bearer headers; no OAuth discovery is implemented.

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

To test without a client, use PowerShell. The token must come from a protected variable; do not put it in command history:

```powershell
$token = Read-Host "Travel MCP token" -MaskInput
$headers = @{
  Authorization = "Bearer $token"
  Accept = "application/json"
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
| `travel.suggest_itinerary` | Read | Returns sourced suggestions; never confirms or books a reservation. |
| `travel.update_trip` | Write | Changes trip title; requires editor/owner, current revision and an idempotency key. |
| `travel.approve_action` | Write | Approves/rejects one exact action/target; approval expires after ten minutes and is single-use. |
| `travel.external_action` | Write | Simulates `booking`, `payment` or `seat_change` only. Requires exact approval and an idempotency key; never performs a real external action. |
| `travel.send_feedback` | Authenticated, including read grants | Creates a public GitHub issue. Requires `kind`, `title`, `details` and explicit `publish:true`; no `tripId` is accepted or attached. |

Trip tools require `tripId` in `tools/call` arguments. A grant is trip-bound; mint separate grants for separate trips. `read` permits read tools and global feedback; it does not permit trip writes. A cookie session defaults to read-only for trip tools; mint a `write` grant to enable trip writes. A viewer remains read-only for trip data regardless of scope.

Feedback is an explicit public side effect, not a trip operation. Call `travel.send_feedback` only after the user approves publication; use `kind` `Bug`, `Feature` or `General`, a 3–120 character title and 10–4,000 character details. Do not include private trip data, names, booking references or access tokens. Authenticated MCP feedback does not require a browser Turnstile challenge; it uses the same GitHub issue capture as the PWA and returns `{issueUrl}`. If GitHub capture is unavailable, the tool returns `503` with the direct issue link. A retry after an unconfirmed GitHub response can duplicate an issue; check GitHub before retrying.

## 5. Revoke and troubleshoot

- Revoke a grant from **Help** > **MCP access** while its ID is still visible, or send authenticated `DELETE /api/v1/mcp/authorizations/{id}` (or `/api/mcp/authorizations/{id}` on Azure, or `/mcp/authorizations/{id}` directly) using the Travel session cookie, allowed origin and CSRF header. Logging out, session expiry and membership removal also invalidate access.
- `401`: token missing, expired, revoked, or its Travel session ended. Mint a new token.
- `403`: wrong trip, insufficient scope, viewer attempting a write, invalid origin/CSRF for cookie auth, or an unapproved consequential action.
- `404`: unknown or inaccessible trip; the response deliberately does not distinguish the two.
- `405`: use `POST` for MCP requests; this server does not implement GET streaming or DELETE sessions.
- `409`: revision conflict or idempotency key reused for different content. Refresh the trip and use a new key for a new operation.
- `503`: data service unavailable; check deployment/gateway health.

Never share a grant token, use a production token against a local instance, or put tokens into prompts, public issues or screenshots.
