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
create them and is not an owner-specific diagnostic: an existing global owner,
a reserved trip slug or another conflict can produce it. The Cosmos adapter and
the legacy SQLite/Worker gateway return `409` for a reserved slug without
creating an owner or recovery token. Do not send a valid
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
   Scope the query to partition key `travel` as well. The Cosmos adapter stores
   each `data` value as a JSON string; parse it locally and count records with
   numeric `is_owner == 1` across **all** continuation pages, not just the first
   page. Follow continuation tokens until exhausted, including empty pages that
   still have a continuation token. A missing, non-numeric or out-of-range
   `is_owner` value is inconclusive, not a non-owner; do not print the record.
   `1` confirms a global owner; a zero count
   is not proof of absence under the deployed **Session** consistency level
   unless the read is known to include prior bootstrap writes. Verify that the
   account uses `Strong` consistency for the read, or use a proven Cosmos
   session token that includes prior owner writes. Under `Session` consistency
   a separate client can miss a recent write. A completed query against the
   correct container and partition alone does not establish that guarantee; if
   it is not known, record `inconclusive`, not `owner absent`. Any
   read/continuation failure, parsing failure or count other than zero or one
   is also inconclusive and must be investigated. Do not
   print raw rows or IDs, and do not share the query output or credentials.
4. If an owner exists, do not bootstrap again. The operator can privately use
   a valid saved recovery token to recover that owner if needed; recovery
   consumes that token, creates a replacement and revokes previous owner
   sessions. If verification supports absence, coordinate a single designated
   operator and ensure no other operator or release workflow is concurrently
   bootstrapping that environment. Revalidate immediately before the mutation;
   even a read known to include prior writes is not race-free against a later
   independent client. If coordination cannot be assured or verification is
   inconclusive, stop rather than bootstrap to resolve uncertainty. Perform one
   bootstrap only after explicitly authorizing that mutation, and immediately
   save the one-time recovery token privately. Keep bootstrap keys and recovery
   tokens out of Git, GitHub and chat.
5. If an authorized bootstrap times out, loses its response or returns an
   uncertain outcome, **do not resend bootstrap**: the Cosmos batch may already
   have committed and the token may never have reached the operator. Repeat the
   read-only verification above (including all pages and the consistency caveat).
   If an owner is found and there is no usable owner session or recovery token,
   stop for investigation; do not retry bootstrap or attempt an unsafe bypass.
   If a usable owner session is available, it can privately rotate recovery;
   if a valid saved recovery token is available, it can privately recover owner
   access. Do not share secrets while investigating.

## Recovery token lifetime and rotation

Recovery tokens are single-use and expire. The default lifetime is **365 days**;
the exact configuration key is `Travel:RecoveryDays` (`Travel__RecoveryDays`
as an Azure app setting or environment variable), with a valid range of
1-3650 days. Confirm the target environment's configured value if it may
override the default. Each token's expiry is returned as `recoveryExpiresAt`
by bootstrap and recovery, or `expiresAt` by rotation. Expired or already-used
tokens are rejected; an old token cannot be reused after successful recovery
or rotation. Successful recovery revokes previous owner sessions and issues a
replacement token; rotation from an authenticated global-owner session also
invalidates outstanding unused recovery tokens and issues a replacement.

Immediately save each replacement in private protected storage (for example,
an operator password manager), and record its expiry privately. Rotate through
`POST /api/v1/auth/recovery/rotate` from a valid authenticated global-owner
session **before** the current token expires; do not rely on an expired token
or on seeing another token displayed. Never put token values or credentials in
Git, GitHub, chat, URLs, logs or shared evidence.

Record only the environment, checked revision when available, observation time,
method, outcome (`owner verified`, `owner absent`, or `inconclusive`) and
sanitized evidence. `201` proves a bootstrap occurred; it does not prove
recovery. A valid authenticated global-owner session is distinct from
authenticated Cosmos readiness or a release-account gate. An owner-reported
result is not an independently verified result unless that evidence is
available; never copy recovery material to demonstrate it.

| Environment | Current issue evidence | Operator gate |
| --- | --- | --- |
| Preview (`travel-web-preview`, `preview-data`) | Unverified; no independent owner-state evidence was provided in [issue #49](https://github.com/Jamula/Travel/issues/49). | Independently verify owner state; if absence is established and mutation is authorized, perform one bootstrap and retain recovery privately. |
| Production (`travel-web`, `data`) | Owner-reported setup only; independent owner-state evidence was not provided in [issue #49](https://github.com/Jamula/Travel/issues/49). | Independently verify the existing owner without repeating bootstrap; investigate if verification is inconclusive. |

The operator must record each result separately with sanitized evidence. No
live owner state, bootstrap, recovery or Azure setting is verified by this
runbook or by local synthetic tests.
