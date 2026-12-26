# M01: Verify the global owner before bootstrap

The global owner is separate from a trip owner and from the synthetic release
account. Preview and production have separate Cosmos containers and separate
protected bootstrap keys. Verify each environment independently; a result in
one does not establish the other. This runbook covers [issue #49](https://github.com/Jamula/Travel/issues/49).

## Public checks cannot determine owner state

There is no public, read-only global-owner status endpoint. The following are
safe observations, not evidence that an owner exists or is absent:

| Observation | What it establishes |
| --- | --- |
| `GET /api/v1/auth/session` returns `401` without a session | The request is anonymous or the supplied session is not accepted. It returns the same response whether or not a global owner exists. |
| `GET /api/v1/auth/bootstrap` returns `404` | There is no read operation at that path. The mutation is `POST` only; this does not report owner state. |
| `GET /api/live` returns `200` | The Functions host is alive. The build identifier, when present, identifies the deployed revision only. |
| `GET /api/healthz` returns `200` | The gateway can read Cosmos container metadata; it does not query for a global owner. |
| `POST /api/v1/auth/bootstrap` without a valid protected key returns `403` | The key is checked before owner lookup. The same result is possible with or without an owner. An invalid display name also returns `403` before lookup, even with a valid key. |

The deployed revision observed for this gate returned `404` for `/api/healthz`
on preview and production; that is not an owner-state result either.

`POST /api/v1/auth/bootstrap` is a mutation, not a probe. With a valid key and
valid input it attempts to create the global owner, starter trip, session and
one-time recovery token. `201` means it created them; `409` means it did not
create them and is not an owner-specific diagnostic: the Cosmos adapter can
also return no row for a reserved slug or another conflict. Do not send a valid
bootstrap request merely to discover the state; if absent, it will create it.
Do not use `initial_bootstrap=true` as an owner-state check either: it is a
release workflow option, not an owner lookup or a substitute for this gate.

## Operator-only verification

1. Select the target: preview uses `travel-web-preview` and the `preview-data`
   Cosmos container; production uses `travel-web` and `data`. Confirm the
   account and database with the [Azure persistence documentation](azure-persistence.md)
   if using custom names. Do not use another environment's credentials.
2. If the operator already has a known, unexpired global-owner session, use it
   privately with `GET /api/v1/auth/session` on that environment. `200` with
   `isOwner: true` verifies that a global owner exists. `isOwner: false` only
   verifies that the supplied account is not global owner; it does not rule out
   another global owner. `401` is inconclusive, including when the session has
   expired or was revoked. Do not use a release-account session to infer
   global-owner absence.
3. If no owner session is available, an operator with Cosmos data-plane read
   access can inspect the target container without writing: query
   `SELECT VALUE c.data FROM c WHERE c.type = 'user' AND c.partitionKey = 'travel'`.
   The Cosmos adapter stores each `data` value as a JSON string; parse it
   locally and count records with numeric `is_owner == 1`. `1` confirms a
   global owner; `0` confirms absence only when the query completed against
   the correct container and partition and the operator established that prior
   owner writes are visible. Verify that the account uses `Strong` consistency
   for the read, or use a proven Cosmos session token that includes prior owner
   writes. Under `Session` consistency a separate client can miss a recent
   write; a zero result without this proof is inconclusive. Any read failure or different result
   is inconclusive and must be investigated, not treated as absence. Do not
   print raw rows or IDs, and do not share the query output or credentials.
4. If an owner exists, do not bootstrap again. The operator can privately use
   the saved recovery token to recover that owner if needed; recovery creates
   a replacement token and revokes previous owner sessions. If the owner is
   absent, the operator may perform one bootstrap only after explicitly
   authorizing that mutation and store the one-time recovery token privately.
   Keep bootstrap keys and recovery tokens out of Git, GitHub and chat.

Record only the environment, checked revision when available, observation time,
method, outcome (`owner verified`, `owner absent`, or `inconclusive`) and
sanitized evidence. `201` proves a bootstrap occurred; it does not prove
recovery. A valid authenticated global-owner session is distinct from
authenticated Cosmos readiness or a release-account gate. An owner-reported
result is not an independently verified result unless that evidence is
available; never copy recovery material to demonstrate it.
