# MCP security-gate evidence

[Issue #77](https://github.com/Jamula/Travel/issues/77) independently verifies access denials, revocation, and replay/idempotency against the deployed service. [Issue #92](https://github.com/Jamula/Travel/issues/92) separately owns exact consequential approvals. This document records reproducible **local** evidence; it does not assert a live verification, a connector connection or milestone closure. The existing [MCP setup](mcp-setup.md) covers endpoint configuration and tokens.

## Reproduce locally

Run from the repository root:

```powershell
git rev-parse HEAD
dotnet test tests/Travel.Api.Tests/Travel.Api.Tests.csproj --filter "FullyQualifiedName~Security_gate_" --logger "trx;LogFileName=mcp-security-gates.trx" --results-directory TestResults/mcp-security-gates
```

The tests run in-process against the real API and MCP routing at `/api/mcp`, with disposable SQLite and a local signing-key fake. They use synthetic trips and identities and do not call Azure, a real issuer, ChatGPT or an external action provider. The `travel.external_action` hook is a fake: it records a single call and simulates a timeout; durable action state is still recorded by the API. The TRX file is generated outside version control (`TestResults/` is ignored). Do not attach a raw TRX if it includes sensitive data; these tests generate no real data or credentials.

| Gate | Exact test | Expected sanitized evidence |
| --- | --- | --- |
| Wrong trip and wrong subject | `Security_gate_wrong_trip_and_wrong_subject_denials_do_not_disclose_trip_data` | Owner has a live bound subject and can read the granted trip (`200`). Both static and external tokens get `403` / `-32003` for read and write on a known other trip; a nonmember and unknown trip get the same `404` / `-32004`. A validly signed, unbound subject gets `401` / `-32001` for read and write, without a result or token/subject/trip disclosure. A different bound subject can read only its own trip (`200`); it gets `403` / `-32003` for the first trip. No command is persisted. |
| Viewer write denial | `Security_gate_viewer_cannot_write_even_with_static_or_external_write_grants` | Viewer can read its trip (`200`, `role=viewer`). Both static and external write grants get `403` / `-32003` for trip update, approval and external action. Revision remains `1`; no command, approval or effect exists and the action fake receives zero calls. |
| Revocation on the next request | `Security_gate_grant_revocation_denies_the_next_protected_request_for_static_and_external_tokens` | Unbinding denies the external token's next trip read (`401` / `-32001`) while the static token remains usable. Rebinding restores access. Revoking the grant then denies the next read and the next write for both token types (`401` / `-32001`); revision stays `1`, with no command or edit audit. A fresh grant can still write using the previously denied key. |
| Replay and idempotency | `Security_gate_replay_preserves_results_and_never_duplicates_writes_or_effects` | Identical trip update and approval replays return their original results (`200`); a changed key payload or stale revision gets `409` / `-32009`. An external action's fake timeout yields `503` / `-32000`; the same key retry returns `200` and the same durable effect ID, with no second fake call. Reusing the consumed approval under a different key yields `403` / `-32003`. Exactly one edit audit, external audit, approval consumption and effect are present; revision is `2`. Revoking after the effect makes replay with either credential return `401` / `-32001`, without another effect or audit. |

The HTTP status and JSON-RPC `error.code` above are the stable evidence fields. The API returns a fixed error message and no `result` for denials; use these codes, not raw request or response dumps. The tests also assert that denied requests do not mutate persisted state.

## Live verification: separately gated

Live verification has **not** been performed here. It requires an owner-approved issuer and audience (see [#66](https://github.com/Jamula/Travel/issues/66)), subject binding (see [#76](https://github.com/Jamula/Travel/issues/76)), and protected release credentials (see [#50](https://github.com/Jamula/Travel/issues/50)). Do not request or paste credentials into chat, Git, logs or screenshots. Do not bootstrap a real owner or use real trip data. This check is independent from ChatGPT UI connection (see [#67](https://github.com/Jamula/Travel/issues/67)); a connector screenshot or public `401` is not evidence for these gates.

When an authorized operator runs the live check from a protected environment:

1. Record the exact deployed 64-character hexadecimal SHA-256 revision and UTC date, environment/origin, MCP path and revision of the probe. Verify that public `GET /api/live` returns `200` with `buildId` matching that full revision; a 40-character SHA is not accepted. Do not infer a revision from the branch name or a `200` alone. If the probe and deployed revision differ, record both full revisions.
2. Use a dedicated disposable trip and a second distinct trip, plus a separate synthetic viewer. For the unbound-subject `401`, obtain a valid signed issuer token for a distinct subject with no Travel grant binding; binding requires a live grant. For the wrong-trip `403`, use a valid subject bound only to the second trip to request the first trip; verify it can read its own trip first. Authenticate and confirm a permitted read before testing denials. Record only `200`/`401`/`403`/`404`/`409`/`503` and the JSON-RPC error codes above, plus the gate result; do not record trip titles, IDs, subject values, cookies, headers, tokens or response bodies.
3. Deny wrong-trip reads and writes and wrong-subject reads/writes; deny viewer updates, approvals and external actions even with write scope. Verify state before and after using authorized access.
4. Revoke a disposable grant and immediately send the next protected read and write with the same credential; independently check the bound external token and the static grant token, and check unbinding if applicable. Record the next-request statuses and confirm no mutation.
5. With a disposable write grant, replay an identical update and approval, retry a changed key payload, and check that a retry of the same external-action key returns the same effect ID without another durable effect or audit. The external action remains simulated. Do not collect raw effect IDs; record whether the IDs matched and the counts. If an operator cannot induce a timeout safely, record that boundary as not exercised rather than claiming it passed.
6. Attach only the sanitized gate matrix, exact revision, UTC time and tool names to [#77](https://github.com/Jamula/Travel/issues/77) or its evidence PR. Mark absent prerequisites or unperformed gates explicitly; never claim live verification from these local tests alone.
