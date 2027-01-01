# M08: TripIt API live verification runbook

Status: **preparation only; owner-blocked; no live access approved or performed
for this runbook**. [#99](https://github.com/Jamula/Travel/issues/99) remains
open. This document does not authorize provider registration, an external API
call, credentials, live data, a no-go decision, or issue closure. The
[#83 qualification](https://github.com/Jamula/Travel/issues/83) and
[#84 adapter](https://github.com/Jamula/Travel/issues/84) are separate gates;
both were open when this runbook was prepared. The adapter has since merged;
that is not live verification. The
[#83 qualification PR](https://github.com/Jamula/Travel/pull/123) historically
recorded **no-go for live access**; the owner subsequently
[authorized $0 qualification and registration](https://github.com/Jamula/Travel/issues/83#issuecomment-7996591217),
only, not live verification. The owner explicitly
[kept #99 live access blocked](https://github.com/Jamula/Travel/issues/99#issuecomment-7995214337)
on 2026-12-23 at 13:55:12 UTC and
[confirmed it remains gated](https://github.com/Jamula/Travel/issues/99#issuecomment-7996591225)
at 14:37:45 UTC that day. That live gate is still current; it does not scope
out #99. A later public help article, recorded in the
qualification document, says new developer integrations are no longer
available. That is not an owner no-go and does not by itself close #99. The
owner must still approve credentials, scopes and a synthetic live account/trip
for #99, and only if an acceptable existing connection is evidenced. No
provider registration, credential or TripIt API request was performed for this
document.

## 1. Gates and owner decisions

| Gate | Required evidence before proceeding | Current state |
| --- | --- | --- |
| #83: qualification | Record the official API and current developer/key access, OAuth 1.0 consumer flow, read-only permission and revocation behavior, trip-list/object access, account requirements, limits and terms. Distinguish owner disconnect/local credential deletion from remote revocation; if remote revocation is required, qualify an official mechanism rather than guessing. Record an explicit **go** decision from @cyrusjamula and a link to sanitized evidence. If access is unavailable, record **no-go** and the blocker; no fixture result substitutes for qualification. | Open; [PR #123](https://github.com/Jamula/Travel/pull/123) records historical no-go for live access. The owner [authorizes $0 qualification and registration](https://github.com/Jamula/Travel/issues/83#issuecomment-7996591217), not live verification. The [TripIt Public API help article](https://help.tripit.com/en/support/solutions/articles/103000391296-tripit-public-api) says new developer integrations are no longer available and existing connections continue. [PR #222](https://github.com/Jamula/Travel/pull/222) merged this public blocker; [PR #209](https://github.com/Jamula/Travel/pull/209) remains open. Travel has no evidenced existing connection, so this is not a live go path or an owner no-go. Fees, current terms, an enforceable read-only grant and revocation remain unverified. |
| #84: implementation | Record a published PR and exact merged or deployed revision containing the fixture-tested adapter, plus sanitized fixture results for OAuth 1.0, token revocation, selected-trip draft import, provenance, denied access, throttling and missing fields. The [#87 contract](https://github.com/Jamula/Travel/issues/87) is a separate dependency of #84; this lane does not implement or redefine it. | [PR #143](https://github.com/Jamula/Travel/pull/143) merged at `10274a6d3bb40b10c0a85c9a5cd2db09cae467c3dd710248fdbccd98c2e2c94a`; the merge proves the adapter revision, not live access. Its fixture suite and [PR #218](https://github.com/Jamula/Travel/pull/218), which is still open for selected-trip isolation, are separate from this runbook. |
| #99: explicit live authorization | @cyrusjamula must approve the exact environment/revision, disposable/synthetic account and trip, permitted scopes and operations, credential handling and retention/revocation plan, and the sanitized evidence to retain. Record the approval reference and UTC date without copying secrets or private account identifiers. Approval for #83 alone or for the documentation is not blanket permission for #99. | **Owner-blocked; not approved**: on 2026-12-23 at 13:55:12 UTC the owner said [keep live access blocked; continue synthetic work](https://github.com/Jamula/Travel/issues/99#issuecomment-7995214337). At 14:37:45 UTC the owner [confirmed #99 remains gated](https://github.com/Jamula/Travel/issues/99#issuecomment-7996591225); $0 qualification/registration alone is not live approval. No live access or verification performed. |
| Owner-directed no-go | If #83 records no-go, obtain an **explicit owner decision** to scope out the live gate as **not planned**; record the decision reference and date. Keep #99 open until the owner separately authorizes any closure and required tracking is satisfied. The documented [TripIt `.ics` fallback (#88)](https://github.com/Jamula/Travel/issues/88) and [PDF path (#80)](https://github.com/Jamula/Travel/issues/80) are alternatives, not API sync or live verification. | No owner `not planned` or closure decision for #99 is recorded. The [2026-12-23 13:55:12 UTC owner decision](https://github.com/Jamula/Travel/issues/99#issuecomment-7995214337) explicitly did not scope out or close #99. The later $0 authorization superseded the prior keep-live-blocked decision for qualification/registration only; it did not supersede #99's live block. No #83 owner no-go is recorded either. |

The official provider reference is [TripIt API v1](https://tripit.github.io/api/doc/v1/index.html).
TripIt's documented flow is **OAuth 1.0**, not OAuth 2.0/OIDC and not a promise
of API access. Use only the access and revocation behavior actually documented
and qualified in #83; do not infer a permission, endpoint or quota from a
fixture. The [official TripIt OAuth 1.0 documentation](https://github.com/tripit/api/blob/e423b211dc177153becd64df1b0343e2fe4eb459/doc/v1/index.html#L427-L433)
says the consumer stores the access token until the user asks it to forget it.
That supports owner disconnect/local credential deletion, not a conclusion
about remote revocation. A [2015 TripIt contributor reply](https://github.com/tripit/api/issues/130#issuecomment-95667701),
as qualified in [#83 / PR #123](https://github.com/Jamula/Travel/pull/123),
distinguishes that from user-side revocation in
[TripIt account applications](https://www.tripit.com/account/edit/section/applications).
It reports no API session to log out of; no remote programmatic token
revocation endpoint is documented in v1 or described in that reply, which is
not proof none exists. The website route is historical public evidence, not
live-verified. #83 must qualify any remote behavior; until it does, mark remote
revocation **unverified**, not unavailable or passed. If #83 supplies an
official mechanism, record its reference and owner approval before use. Never
use a TripIt password or ask for secrets in chat. The owner must perform
protected credential setup and approval; no registration or contact with TripIt
is performed by this lane. No real trip data is needed:
use an owner-approved synthetic trip in a disposable/provider-approved test
account, and a separate synthetic Travel trip. Do not import a real booking,
passenger, email, confirmation number, document, or private trip as a shortcut.

## 2. Protected setup and operator boundaries

1. Confirm #83 and #84 above and capture their evidence links and exact revisions.
   Obtain a separate owner approval for this live run. The operator records
   who approved it, when (UTC), the environment, and the permitted account/trip
   aliases. Stop if any prerequisite is unverified or if a decision is pending.
2. Use the #84 implementation's documented invocation and API routes; those
   routes are not defined here and the current M02 `SG-TEST` import is not a
   TripIt adapter. Record the deployed/checked-out revision and exact adapter
   configuration reference from #84. Check that it is running in the approved
   environment and that no other trip or account is selected. If the deployed
   revision differs from the tested revision, stop and record the mismatch.
3. The owner/operator sets any OAuth consumer key/secret and access credentials
   only through an approved, protected server-side secret store or provider UI.
   Do not paste them into chat, PRs, issues, Git, screenshots, terminal history,
   request examples, logs, telemetry, or shared artifacts. Do not use raw
   request/response captures as evidence. Prefer short-lived access where
   available, explicit revocation, and immediate cleanup; record only the
   credential reference alias and outcome, never its value.
4. Use disposable, synthetic trip aliases such as `M08-TRIPIT-SYNTHETIC` and
   `M08-TRAVEL-SYNTHETIC`; these are labels, not real TripIt IDs. Record only
   approved non-sensitive random opaque aliases. If stable correlation is
   needed, use a keyed HMAC whose randomly generated key remains exclusively
   in the protected operator record; never publish the key or an unsalted
   identifier hash. Use a separate synthetic nonselected trip when needed to
   check selection; never enumerate or import a real trip to demonstrate a
   negative case. Do not send a real booking reference, even if it is
   described as a sample.
5. Record the UTC start, operator (GitHub handle is sufficient), environment,
   PR/issue references, and exact revision for each run. Record a separate
   baseline for any retry; a retry is a new run, not retroactive proof.

## 3. Verification sequence

Run these in order only after all gates pass. `PASS` means an observed result
from that exact revision/environment; `NOT RUN` is not `PASS`. If a gate fails,
stop further external calls unless the failure's bounded retry or revocation is
explicitly approved. Preserve a sanitized failure and any required cleanup.

| ID | Action and expected result | Evidence to retain |
| --- | --- | --- |
| L01 - authorization | Begin OAuth 1.0 using the qualified #83 flow and #84 adapter. The owner/operator approves only the documented read-only scope for the disposable account. Verify temporary/request token handling, owner authorization, verifier exchange and access-token use without exposing tokens, signatures, secrets, query strings or authorization headers. | `PASS/FAIL/NOT RUN`; approved scope and flow reference; safe status/error category; protected credential alias (optional); no raw browser capture. |
| L02 - selection and draft | List/select only the approved synthetic trip if listing is qualified; retrieve that trip's objects through the adapter. Confirm an owner-selected, reviewable **draft**, provenance and mapping of supported reservation types/fields from #87; explicitly retain missing/unknown fields as unverified, not defaults. Confirm nonselected trips are not imported and nothing is committed automatically. | Selected/nonselected synthetic aliases; supported field/type counts or names only; safe provenance shape and draft/commit flags; sanitized mismatch or absence. |
| L03 - read-only | Confirm no TripIt mutation/write is available or attempted by the adapter; verify only authorized read operations were observed (for example, from an approved operation allowlist or sanitized provider audit). No create/update/delete booking action is permitted; denied write permission is not proof that a mutation was attempted. | Safe operation list and outcome; any read-only/permission evidence available from #83; state `not observed` if an independent provider-side read-only audit is unavailable. |
| L04 - denied access | Verify an explicit, sanitized denial for an owner-approved denied OAuth consent or invalid/expired/revoked access; verify a non-owner or cross-trip Travel request is denied without data if the #84 surface supports it. Never use another real account or trip. The failure must be visible to the owner and must not silently produce an empty success. | Denial scenario and safe HTTP/error category (e.g. `401`/`403` as actually observed), data-exposure check and operator-visible message; no raw response. |
| L05 - throttling | If an actual provider `429`/throttle is observed under the owner-approved quota, record the visible failure or bounded recovery and retry timing. If not observed, use only an explicitly permitted, bounded test at #84's transport seam (e.g. a controlled `429`), label it **controlled/fixture**, and leave **live throttle** unverified. Do not deliberately exhaust quotas or loop on failures. Do not claim live throttling from a fixture. | Safe status, retry count and coarse timing, if provided by #83/#84; retry guidance actually surfaced; live vs controlled source; any quota or retry limit. |
| L06 - missing fields | Verify an approved synthetic trip/object missing optional fields (or a separately labeled controlled #84 fixture if the provider cannot create that shape). Missing data stays visibly unverified/unknown without fabricating values or dropping provenance; no private data is included. If provider data cannot represent the case, leave live missing-field behavior unverified. | Field names only; visible status; provenance preserved; live vs controlled source; no field values from real trips. |
| L07 - revocation and cleanup | With owner approval, exercise owner disconnect/local credential deletion in #84 and confirm a subsequent protected request is denied without exposing data. That proves Travel cannot reuse its stored credential, not that TripIt remotely invalidated it. If #83 supplies an official remote revocation endpoint or provider-account mechanism, record and exercise it only if separately authorized; otherwise mark remote revocation unverified and do not call a guessed endpoint. Remove temporary fixture data and credentials per the approved plan. If the owner requires remote revocation and none is qualified, stop and report it to #83/#99; do not silently waive it. | Disconnect/local-deletion action and subsequent safe status; separate remote revocation evidence if qualified; no token; cleanup state and any remaining gate. |

Use #84's recorded commands/routes and exact revision for repeatability. Do not
invent a command or endpoint in this document. A fixture-only or local adapter
test must not be presented as live verification; a public liveness endpoint or
an anonymous response is not proof of OAuth or import. The
[#89 compatibility lane](https://github.com/Jamula/Travel/issues/89) owns
TripIt `.ics` compatibility; the
[#86 E2E lane](https://github.com/Jamula/Travel/issues/86) owns the general
no-credential import path. This runbook covers live API verification only.

## 4. Sanitized evidence and release rules

Keep a separate, owner-protected operational record if it needs identifiers
that cannot be published. GitHub/PR evidence may contain only the fields below
and explicitly sanitized artifacts. Never attach raw provider JSON/XML, HTTP
headers or URLs with query strings, OAuth signatures, verifier or tokens,
consumer/access credentials, cookies, passwords, private account/trip IDs,
booking references, passenger data, passport details, trip documents, raw
payloads or real trip content. Redact before capture where possible; review
screenshots for URL bars, titles, account names and hidden/extracted text
before attaching them. Do not put secrets in command lines, shell history,
environment dumps or chat. If evidence is accidentally exposed, stop, notify
the owner through a protected channel, revoke/rotate affected credentials as
authorized, and retain only a sanitized incident reference; do not copy the
secret into the issue, PR, logs or chat to report it.

OpenTelemetry evidence must contain only allowlisted operation, outcome and
coarse timing data (e.g. a rounded duration bucket); never use private trip
data, provider account identifiers, query strings, credential aliases used as
secrets, tokens or raw errors as metric labels, trace attributes or log fields.
Record only safe, fixed operation/outcome names and observed status; do not
invent telemetry names or label values that #84 does not emit. A missing
telemetry result is a gap, not a pass. The
[#85 privacy lane](https://github.com/Jamula/Travel/issues/85) owns the
broader import retention/deletion boundary; record only #99's relevant cleanup
evidence here.

### Evidence template (copy only after approval)

```text
Issue / milestone: #99 / M08
Run ID (operator-assigned, non-secret):
UTC start / end:
Operator / owner approval reference and UTC date:
Environment (approved preview or production; exact identifier if safe):
Application / deployed revision (full SHA-256 Git revision; not abbreviated):
PR / commit or deployment artifact reference:
#83 qualification link / decision / exact revision:
#84 implementation PR / fixture evidence / exact revision:
Approved synthetic account alias / Travel trip alias / TripIt trip alias:
Approved scope and operations / credential reference alias (value omitted):
Protected operational record link (only if safe to share):
Evidence category for this run: planned | implemented locally | published in PR |
  merged | live-verified | owner-blocked | closed
  (mark which states are actually evidenced; "closed" is never set by this runbook)
Case / revision / environment / live vs controlled vs not run / result / sanitized reference:
L01 OAuth 1.0 authorization:
L02 selected-trip draft / provenance / nonselected exclusion:
L03 read-only operation evidence:
L04 denied access (OAuth and/or Travel authorization; identify each):
L05 throttling (live or controlled; retry count and coarse timing):
L06 missing fields (live or controlled; field names only):
L07 owner disconnect / local deletion / subsequent denial / cleanup:
Remote revocation (official reference if qualified; otherwise unverified):
Telemetry (only allowlisted operation/outcome/coarse timing):
Failures / blockers / remaining gates:
Owner no-go decision reference and UTC date (only if explicitly recorded):
Final claim (only what was observed):
```

For an actual live run, use `live-verified` only when the case's live evidence
exists at the exact revision/environment; a controlled fixture is **not**
live-verified. If a required live case is not observed, report `not run` or
`unverified` and the blocker; do not collapse it into a general pass. Keep
the issue open when a required gate is outstanding. A `no-go` in #83 alone
does not waive #99: the owner already explicitly recorded `owner-blocked`
in [#99 on 2026-12-23 at 13:55:12 UTC](https://github.com/Jamula/Travel/issues/99#issuecomment-7995214337)
and [confirmed it remains gated at 14:37:45 UTC](https://github.com/Jamula/Travel/issues/99#issuecomment-7996591225).
An additional explicit owner decision is required to record `not planned`;
do not close the issue in this lane.

### Evidence recorded for this preparation

| Item | Actual evidence |
| --- | --- |
| GitHub state at preparation | [#99](https://github.com/Jamula/Travel/issues/99), [#83](https://github.com/Jamula/Travel/issues/83) and [#84](https://github.com/Jamula/Travel/issues/84) were open. The current issue/PR recheck found #83, #84 and #99 still open; [#143](https://github.com/Jamula/Travel/pull/143) merged the fixture adapter, [#222](https://github.com/Jamula/Travel/pull/222) merged the public blocker and [#209](https://github.com/Jamula/Travel/pull/209) remains open. No live provider registration, access, credentials or verification was approved or performed for this runbook. |
| Owner authorization update | On 2026-12-23 at 13:55:12 UTC, @cyrusjamula [kept live access blocked and continued synthetic work](https://github.com/Jamula/Travel/issues/99#issuecomment-7995214337); the decision did not scope out or close #99. At 14:37:45 UTC the owner [authorized $0 qualification and registration](https://github.com/Jamula/Travel/issues/83#issuecomment-7996591217), including current terms, scopes and credential custody review, and [confirmed #99 remains gated](https://github.com/Jamula/Travel/issues/99#issuecomment-7996591225). This does not authorize paid options, secrets in chat, or #99 live verification. |
| Local verification | Documentation-only preparation; no adapter or live verification is claimed by this lane. The [fixture adapter](https://github.com/Jamula/Travel/pull/143) is merged, but its synthetic tests do not satisfy L01-L07. [PR #218](https://github.com/Jamula/Travel/pull/218) is open for additional selection-isolation checks, not evidence of live verification. |
| Live verification | `NOT RUN` for L01-L07; no live account, trip, OAuth request, revocation, denied-access response, throttle, missing-field result, telemetry or cleanup is claimed. |
| Owner gate | #99 live access is explicitly owner-blocked; @cyrusjamula must separately approve it after #83 qualification and #84 implementation. If #83 is no-go, an additional explicit owner decision is required to scope out the live gate as `not planned`; no such decision is recorded here. |
