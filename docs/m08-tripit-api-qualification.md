# M08: TripIt API access and consent qualification

**Tracking:** [#83: Qualify read-only TripIt API access and consent](https://github.com/Jamula/Travel/issues/83)
in [M08](https://github.com/Jamula/Travel/milestone/8).
**Review:** 2026-12-22 Pacific (2026-12-23 UTC). Public documentation only;
no provider contact, registration, sign-in, credentials, live API calls or real
trip data were used. **Owner update:** 2026-12-23 Pacific: the owner explicitly
authorized live qualification and registration at **$0 only**, including review
of current terms, scopes and credential custody. This does not authorize paid
resources, secrets in chat, or live API verification. **Latest anonymous
recheck:** 2027-01-01 UTC; the official help article and public API documents
were readable, but current API terms and account/registration controls were not.

## Decision

**Public-documentation gate:** a new TripIt application is blocked by official
help, and live API verification stays separately gated.
**Owner decision: pending.** GO for public documentation and independent
synthetic implementation in [#84](https://github.com/Jamula/Travel/issues/84).
The [official TripIt help article](https://help.tripit.com/en/support/solutions/articles/103000391296-tripit-public-api)
says the public API is no longer available for new developer integrations and
that existing connections continue. Travel has no evidenced existing
application or consumer key, so that continuation sentence is not a Travel go
path. This gate is not an owner decision and does not close
[#83](https://github.com/Jamula/Travel/issues/83) or
[#99](https://github.com/Jamula/Travel/issues/99). The 2026-12-23 authorization
to review $0 registration does not authorize bypassing the published
unavailability, a paid path, secrets in chat, or a live call. @cyrusjamula can
confirm this reading in #83. Until that separate decision is recorded, retain
the `.ics`/PDF fallback and do not claim API sync. Fees, current API terms,
an enforceable read-only grant and revocation remain unverified: no new key
can be qualified from public pages, and no existing Travel connection is
evidenced.

| Gate | Evidence and qualification | Status |
| --- | --- | --- |
| Official API and access/key issuance | The [official API repository](https://github.com/tripit/api) points to the [developer portal](https://www.tripit.com/developer). An anonymous visit redirected to TripIt sign-in. A 2016 [TripIt contributor reply](https://github.com/tripit/api/issues/156#issuecomment-192408573) says the developer console shows an application's consumer key/secret; the authorized key/secret is per user. The [TripIt Help Center article "TripIt Public API"](https://help.tripit.com/en/support/solutions/articles/103000391296-tripit-public-api) now states that the public API is no longer available for new developer integrations and that existing connections continue. | Public-documentation blocker for a new integration. Historical console evidence is not current issuance. No active Travel application or key is evidenced, so the existing-connection sentence is not a Travel go path. Owner decision remains **pending**; this row is not that decision. |
| OAuth 1.0 and user consent | The [official authentication section](https://tripit.github.io/api/doc/v1/index.html#authentication_section) prescribes OAuth 1.0, `HMAC-SHA1`, and a user redirect to TripIt's authorization page. The contributor reply above also describes the user's **Allow** action and callback. | Documented; not exercised. No OAuth 2.0, password or Basic-auth integration is approved. |
| Read-only authorization | The [OAuth step 4](https://tripit.github.io/api/doc/v1/index.html#oauth) says an authorized token **may** grant less permission to read, create and modify than Basic authentication; it does not say how to obtain or enforce a read-only grant. The flow lists no read-only scope, permission selector or assurance that a token cannot write. The `get`/`list` methods are GET and do not modify data; this does not make the token read-only. | **Unverified** as an enforceable provider permission. Restrict Travel to `get`/`list`; do not call create, replace or delete. A server-side allowlist is not proof of provider-side scope. |
| Revocation and disconnect | The [OAuth storage guidance](https://tripit.github.io/api/doc/v1/index.html#oauth) says to retain the authorized token/secret until the user asks the consumer to forget them. The [2015 TripIt contributor reply](https://github.com/tripit/api/issues/130#issuecomment-95667701) says there is no API session to log out of; the developer can forget the token and the user can revoke its validity in [TripIt account applications](https://www.tripit.com/account/edit/section/applications). The v1 document's [HTTP errors](https://tripit.github.io/api/doc/v1/index.html#http_status_codes_section) say `401` when the account no longer authorizes the consumer. | **Local deletion is distinct from provider revocation.** No remote programmatic token-revocation endpoint is documented in v1 or described in that official reply; do not guess one. The website revocation route is historical public evidence, not live-verified; an owner can be directed there without sharing credentials. |
| Trip list and trip object | The [get](https://tripit.github.io/api/doc/v1/index.html#method_get) and [list](https://tripit.github.io/api/doc/v1/index.html#method_list) methods document trip IDs, list filters, individual objects and an optional trip-with-associated-objects read. | Documented retrieval; selected-trip access, data shape and account visibility require fixture and, separately, owner-approved live verification. |
| Limits, terms and account requirements | The [status](https://tripit.github.io/api/doc/v1/index.html#http_status_codes_section), [pagination](https://tripit.github.io/api/doc/v1/index.html#pagination) and [Pro](https://tripit.github.io/api/doc/v1/index.html#pro_data_section) sections document account confirmation, page defaults and Pro-only data. The [official API Terms of Use link](https://www.tripit.com/developer/termsOfUse), identified in a [2017 TripIt contributor reply](https://github.com/tripit/api/issues/196#issuecomment-311788960), displayed sign-in to an anonymous visitor. | No public API quota, cost/eligibility policy, approval SLA or complete current API terms were verified. Do not assume unlimited access or that the use is permitted. |

The checklist in open [PR #209](https://github.com/Jamula/Travel/pull/209) is
retained below. The official public blocker was separately merged in
[PR #222](https://github.com/Jamula/Travel/pull/222); it is not an owner
decision. Neither PR establishes access, registration, credentials or a live
run. The latest [issue #83 evidence comment](https://github.com/Jamula/Travel/issues/83#issuecomment-8247867918)
records the earlier recheck, not an owner decision. The
[owner's $0 authorization](https://github.com/Jamula/Travel/issues/83#issuecomment-7996591217)
is limited to qualification/registration; the
[owner's #99 live-verification gate](https://github.com/Jamula/Travel/issues/99#issuecomment-7996591225)
remains separate.

## Owner-authorized $0 qualification recheck

The 2026-12-23 anonymous recheck confirmed the following without signing in,
registering an application, submitting credentials or calling the live API:

| Official URL | Observed result | Next permitted action |
| --- | --- | --- |
| [Developer portal](https://www.tripit.com/developer) | Redirected to [TripIt account sign-in](https://www.tripit.com/account/login); the page displayed email/password and Google sign-in, not developer registration or pricing. | The owner can sign in through their protected browser and inspect application registration, current key issuance and any cost before proceeding. |
| [API Terms of Use](https://www.tripit.com/developer/termsOfUse) | Displayed the same sign-in form; current API terms were not visible. | The owner must review current terms and confirm the intended non-competing use and retention obligations before live access. |
| [Account creation](https://www.tripit.com/account/create) | The anonymous GET returned HTTP `403` in this environment; this does not establish that registration is unavailable to the owner. | No account creation or credentials were submitted. The owner may use the official protected sign-in path; no secrets belong in chat. |
| [Privacy statement](https://www.tripit.com/uhp/privacyPolicy) | Publicly accessible; effective September 12, 2025. It says third-party connected applications have their own privacy practices. | Treat it as separate from API terms; do not infer API permission or credential custody from it. |

The owner authorization is for **qualification and registration only at $0**.
Any paid option remains blocked; do not assume developer registration, API use
or a TripIt Pro subscription is free. No current key, fee, eligibility rule,
read-only scope or API terms were verified behind sign-in. The owner can
record sanitized evidence in [#83](https://github.com/Jamula/Travel/issues/83):
registration availability/price, current terms, key issuance, read-only
permission enforcement and credential custody. Never share passwords, tokens,
consumer secrets or real trip data in GitHub, logs or chat.

### Owner evidence and decision checklist

This is a qualification checklist, not permission to register an application
that TripIt says it no longer offers or to perform a #99 live call.
@cyrusjamula can record sanitized evidence in #83; if a detail requires a
protected channel, share only its safe reference, never credential values,
private account/trip identifiers, booking data or raw responses.

| Evidence | Minimum safe record and disposition |
| --- | --- |
| New developer access and $0 eligibility | Official help currently says new integrations are unavailable. Record whether the owner accepts this public blocker and whether any Travel-owned existing connection is evidenced (non-secret alias only). For an existing connection, record access/eligibility and cost as `not confirmed` unless supported; never assume $0 or issue credentials. Stop if any paid option is required. |
| Current API terms and limits | Record the official link and terms version/effective date if shown; whether the intended per-authorized-user, non-competing import is permitted; retention/deletion obligations; published quota, retry guidance and account/Pro requirements. Public API terms currently require sign-in; record `not confirmed` if unavailable, not an assumed unlimited quota or permission. |
| Enforceable read-only permission | Record provider confirmation or sanitized consent-screen wording for an actual read-only grant and how writes are prohibited for that token. Travel's GET-only allowlist is not proof of provider-side scope; do not try a mutation to prove denial. Without enforceable permission, keep live access blocked. |
| Revocation and credential custody | Record the official provider account route/current UI wording or documentation; whether an official remote programmatic endpoint exists (otherwise `unverified`); and the owner-approved protected custody and revocation plan. Local deletion is distinct from provider revocation; do not guess an endpoint. |
| Owner decision and #99 scope | @cyrusjamula should explicitly record `go` or `no-go` in #83 with a UTC date, sanitized references and remaining blockers. If no acceptable existing $0 path or enforceable permission is evidenced, record `no-go` and preserve `.ics`/PDF. #99 still needs a separate owner decision to mark live verification `not planned` or explicitly approve the live run; #83 registration/qualification approval is not that approval. |

## OAuth 1.0 and permission boundaries

1. `POST https://api.tripit.com/oauth/request_token`: application consumer key,
   nonce, timestamp, signature and `HMAC-SHA1`; the documentation describes a
   request token/secret and reports `401` when the timestamp is more than
   +/-3 hours from the server clock. The consumer key/secret is for the
   application; the authorized token/secret is per user. Keep secrets only in
   a protected server-side store if later approved; never put them in Git,
   fixtures, URLs, logs or chat.
2. Redirect the user to `https://www.tripit.com/oauth/authorize` (or the
   documented `https://m.tripit.com/oauth/authorize` on mobile) with
   `oauth_token` and an explicit `oauth_callback`. The application registration
   callback can supply a default; without either an application URL or a
   callback, authorization fails. The documentation calls for a visible TripIt
   browser address and discourages an embedded mobile WebView. The redirect
   back supplies `oauth_token`, not proof of consent; a user can deny access.
3. `POST https://api.tripit.com/oauth/access_token`: exchange the request
   token/secret and determine whether the user authorized it. The documented
   request parameters include `oauth_token_secret`; no OAuth 2.0 flow or
   password is required. A failed exchange must be surfaced, not treated as
   consent or a successful import.
4. Use the authorized access token and the application consumer credentials
   to sign protected requests with `HMAC-SHA1` in the `Authorization: OAuth`
   header. The documentation's temporary request-token storage can be
   discarded after step 3; authorized token/secret retention ends when the
   user asks the consumer to forget them. Implement local deletion and stop
   further calls; separately direct the owner to revoke provider-side access
   if desired. A local deletion does not prove provider-side invalidation.
5. Basic authentication is **off by default** and explicitly for testing and
   development, not production; it requires a TripIt username/password on
   each request. Travel must not request or store TripIt passwords.

The API overview lists `WeatherObject` as `read-only`; that describes an object
type, not OAuth permission. The `get/trip` example also contains an invitee
`is_read_only` field; that is trip-sharing data, not an OAuth grant. The
official docs do not publish an application read-only scope name or a way to
prove a token cannot mutate TripIt. Do not infer it from either field.

## Retrieval, limits and operational guidance

- `GET https://api.tripit.com/v1/list/trip`: upcoming trips by default;
  `traveler=true|false|all` (default `true`), `past=true|false` (default
  `false`). The past-trip boundary is before today in `America/Los_Angeles`;
  undated trips are future. `include_objects=true` optionally includes
  associated objects in the list. `modified_since` takes an earlier response
  `timestamp` and returns only updated/created trips; deletions are **not**
  reported, so a periodic full list is needed if a future feature tracks
  deletions.
- `GET https://api.tripit.com/v1/get/trip/id/{tripId}` retrieves a trip.
  Add `/include_objects/true` to request associated objects in the same call;
  default is `false`. `GET .../v1/list/object/trip_id/{tripId}` separately
  lists objects in a trip (the `past`/`traveler` filters are ignored when
  `trip_id` is supplied). `GET .../v1/get/{objectType}/id/{objectId}` can
  retrieve individual objects; the docs list air, activity, car, parking,
  cruise, directions, lodging, map, note, profile, rail, restaurant,
  transport, trip and weather, as well as `points_program` (Pro). Do not
  promise data completeness or automatically select every trip.
- `format` is `xml` (default) or `json`; the docs recommend JSON and gzip and
  an application-specific `User-Agent` including name/version. The response
  can contain warnings or errors even at HTTP `200`; do not treat HTTP `200`
  alone as a complete import. The [linked response schema](https://api.tripit.com/xsd/tripit-api-res-v1.xsd)
  is an official resource, not a fixture or live verification.
- Pagination is always active for `list/object`; for `list/trip` it activates
  for `past=true`, `page_num` supplied, or more than 50 upcoming trips.
  Default page sizes are **5 trips** and **25 objects**; `page_num` and
  `page_size` must be positive integers and `page_num` must not exceed the
  response `max_page`. The response also supplies `page_num` and `page_size`.
- The v1 HTTP table documents `400` bad request, `401` invalid credentials,
  deactivated consumer key or account no longer authorizing it, `403` for an
  unconfirmed TripIt account, `404` for an absent object or no permission
  (do not disclose which), `500` and `503` maintenance. The table does not
  document a request quota, `429`, `Retry-After`, or a retry schedule.
  A [2022 public support report](https://github.com/tripit/api/issues/278)
  describes `409` under repeated creation calls and asks about rate limits;
  it has no provider reply and is not evidence of a quota or a read-path
  limit. Surface throttling/denial visibly and use bounded retry only if
  provider guidance or later owner-approved evidence supports it; never
  retry a mutation blindly.
- Pro data is described for authorized users who are TripIt Pro subscribers:
  flight status, alternate-flight URLs and Point Tracker; flight monitoring
  has additional trip/traveler conditions. The docs do not say Pro is required
  for ordinary trip lists/objects, nor establish current account eligibility
  or application registration fees. The v1 [deprecation policy](https://tripit.github.io/api/doc/v1/index.html#deprecation_policy_section)
  says v1 remains supported until v2 is released and has been in production
  for some time; it points to the TripIt API Google group for announcements
  and gives no present v2 deadline. No current availability guarantee is
  inferred from that policy.

## Terms, privacy and fallback

The full current API Terms of Use were not publicly readable: the official
link above displayed a sign-in form, not terms. The [TripIt API support forum](https://github.com/tripit/api/issues)
is linked from the [official API landing page](https://tripit.github.io/api/).
In a [2018 TripIt contributor reply](https://github.com/tripit/api/issues/212#issuecomment-415940483),
TripIt says synchronizing data in each authorized user's own account is
permitted (read and write), putting all users' trips in one TripIt Pro account
would circumvent the application, and services competing with TripIt Pro
violate its API TOS. Treat this as historical public guidance, not the full
current contract or legal approval. The owner must review current applicable
terms and confirm intended non-competing use, permitted data/retention and
privacy obligations before live access. The [official privacy statement](https://www.tripit.com/uhp/privacyPolicy)
is separate from API terms and states that third-party applications have their
own privacy practices. Do not assume its terms cover this integration.

Preserve the no-key, owner-provided TripIt `.ics` fallback. The
[official TripIt export help](https://help.tripit.com/en/support/solutions/articles/103000063293)
describes a website-only, per-trip, **one-time** export; itinerary changes are
not reflected in calendar events after export. Do not call this automatic API
sync or assume all booking details are present. The [calendar adapter](m08-tripit-calendar.md)
needs no TripIt account, API key, token or provider network call.
The [PDF extraction path](m08-pdf-extraction.md) supports local, no-network
synthetic fixture processing; Azure is separate, disabled by default and not
guaranteed $0. [#88](https://github.com/Jamula/Travel/issues/88)
owns parser/fixture implementation; [#89](https://github.com/Jamula/Travel/issues/89)
owns real-export compatibility and its sanitized owner-sample gate. The
normalized import contract is [#87](https://github.com/Jamula/Travel/issues/87).
The original M06 [#14](https://github.com/Jamula/Travel/issues/14) remains
closed/manual-only and does not authorize provider access or credentials.

## 2026-12-31 official help recheck

Only public pages were read on 2026-12-31 UTC. No TripIt sign-in, registration,
provider contact, credential, or call to `api.tripit.com` was made. This
recheck does not replace the owner's confirmation and does not authorize #99.

The [TripIt Help Center article "TripIt Public API"](https://help.tripit.com/en/support/solutions/articles/103000391296-tripit-public-api)
states: "The TripIt public API is no longer available for new developer
integrations. Existing API connections will continue to function normally."
The 2026-12-31 recheck saw "Modified on Fri, Sep 25 at 6:08 PM" without a
displayed year; that observation is retained separately from the 2027-01-01
recheck below. The article does not publish a fee, a read-only scope, current
API terms, a quota, or a revocation procedure.

Same-day anonymous observations, with no credentials submitted:

| Official URL | Observed result |
| --- | --- |
| [Developer portal](https://www.tripit.com/developer) | HTTP 302 to [account sign-in](https://www.tripit.com/account/login). No registration or pricing page was visible. |
| [API Terms of Use](https://www.tripit.com/developer/termsOfUse) | HTTP 200 with title "Sign in to TripIt". The terms text was not visible. |
| [Account creation](https://www.tripit.com/account/create) | HTTP 403 with title "Access Denied". This does not prove the owner cannot create an account. |
| [API landing page](https://tripit.github.io/api/) and [v1 documentation](https://tripit.github.io/api/doc/v1/index.html) | HTTP 200. These remain the historical v1 documents, not a current issuance or terms statement. |

Community reports on the public [TripIt API support forum](https://github.com/tripit/api/issues)
are consistent with a closed registration path. They are not TripIt staff posts
and are not the decision source:

- [#287](https://github.com/tripit/api/issues/287) (2023-11-04): a user reports
  the register-an-app control is gone. No provider reply.
- [#288](https://github.com/tripit/api/issues/288) (opened 2024-05-30; last
  comment 2026-06-22): users report registration links fail. One comment claims
  support confirmed that new client IDs are not being issued. That claim is not
  a TripIt post in the issue, and no TripIt member replied.
- [#289](https://github.com/tripit/api/issues/289) (2024-10-24): a
  commercial-contact question has no reply.

Do not treat those comments, screenshots, or third-party summaries as provider
confirmation. The help-center article is the official public statement.

## 2027-01-01 anonymous recheck (UTC)

Only public documentation was read; no sign-in, registration, credential,
provider contact, real trip data or call to `api.tripit.com` was performed.

| Official URL | Observed result |
| --- | --- |
| [TripIt Public API help](https://help.tripit.com/en/support/solutions/articles/103000391296-tripit-public-api) | HTTP 200. The public page and its HTML now display `Modified on Fri, Sep 25, 2026 at 6:08 PM`; the statement about new developer integrations and continuation of existing connections is unchanged. No timezone for that page timestamp is shown. |
| [API landing page](https://tripit.github.io/api/) and [v1 documentation](https://tripit.github.io/api/doc/v1/index.html) | Publicly readable; v1 documents OAuth 1.0 and GET trip/object access. It does not override the help-center new-integration blocker or establish current key issuance, terms or read-only enforcement. |
| [Developer portal](https://www.tripit.com/developer) and [API Terms of Use](https://www.tripit.com/developer/termsOfUse) | Both displayed the TripIt sign-in form. No registration, price, current API terms or read-only grant was available anonymously. |
| [Account creation](https://www.tripit.com/account/create) and [account applications](https://www.tripit.com/account/edit/section/applications) | HTTP 403 to the anonymous tool. This does not establish owner access or availability; the latter is still only a historical revocation route in TripIt's public contributor reply. |
| [Privacy statement](https://www.tripit.com/uhp/privacyPolicy) and [individual-trip calendar export](https://help.tripit.com/en/support/solutions/articles/103000063293) | Publicly readable; the privacy statement is effective 2025-09-12, and the export article describes a website-only per-trip, one-time `.ics` export without subsequent itinerary synchronization. Neither establishes API permission. |

**Blocker:** a new $0 Travel application is not available on that published
statement. Do not register, contact TripIt, or request an exception from this
issue. If an existing Travel-owned connection is later evidenced, current
terms, an enforceable read-only grant, and revocation still have to be
qualified before #99. No such connection is evidenced. Retain the
owner-provided `.ics` fallback and the PDF path; do not describe either as API
sync.

## Handoff and verification gates

- **#83 (this issue):** public qualification records an official help-center
  blocker for new integrations. The owner authorized a $0 review; that review
  does not evidence a registration, a key, or an owner no-go. Owner
  confirmation of the help-article reading is still required before anyone
  records an owner no-go or closes this issue. No credential or live call is
  authorized. An explicit owner decision is required for closure; it has not
  been recorded in the issue comments.
- **#84:** the independent fixture adapter was merged in
  [PR #143](https://github.com/Jamula/Travel/pull/143), revision
  `10274a6d3bb40b10c0a85c9a5cd2db09cae467c3dd710248fdbccd98c2e2c94a`.
  It covers
  OAuth 1.0 flow/denial, trip selection, object fields, missing data,
  pagination and surfaced throttling/denial using synthetic data. Local token
  deletion is distinct from owner-side revocation; no remote endpoint was
  verified. [PR #218](https://github.com/Jamula/Travel/pull/218) remains open
  for additional selected-trip isolation; it is not merged evidence. The #87
  normalized contract remains separate.
- **#99:** requires #83's owner-approved qualification **and** #84's
  implementation. Official help says a new integration is unavailable, and
  Travel has no evidenced existing connection, so do not start registration or
  a live call from this issue. Before any live verification, the owner must
  still explicitly approve an existing connection's credential custody,
  permitted scope and use, and a synthetic trip/approved account. In a
  protected channel (never chat), that confirmation would still need current
  terms, the actual consent/read-only capability, and the website revocation
  path. No secrets or real trip data belong in GitHub, logs or chat. If no
  acceptable connection is evidenced, retain `.ics`/PDF fallback and have the
  owner explicitly decide whether to close #99 as not planned; never silently
  waive it.
