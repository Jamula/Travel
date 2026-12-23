# M04: Google/Gmail OIDC registration

Tracking: [#59](https://github.com/Jamula/Travel/issues/59), [M04](https://github.com/Jamula/Travel/milestone/4). Status: provider-specific synthetic verification only; no Google project, preview/production registration, protected credentials, publishing/verification approval, deployment or live sign-in is verified here. The implementation is disabled by default. Google/Gmail is not an account-provisioning or trip-authorization source.

## Registration and protected configuration

1. Owner: select/confirm the Travel-owned Google Cloud project and external OAuth consent screen branding (application name, authorized domains and privacy/terms links as applicable). Record the project and OAuth client identifiers in the approved private owner record, never in Git, chat or evidence. No secrets are requested or configured by this work.
2. Owner: register separate **Web application** OAuth clients for preview and production, or confirm that distinct existing registrations belong to Travel. Set each client's exact **Authorized redirect URI** to the deployed API origin plus `/api/v1/auth/oidc/callback/google`. The preview and production origins must differ; register neither a wildcard nor a browser-only origin. The PWA origin is separate (`Travel__Oidc__UiOrigin`) and must be included in `Travel__AllowedOrigins`. Do not reuse the broker redirect in a direct Google registration.
3. Owner: put each registration's client ID and secret into protected runtime configuration for that environment. Use `Travel__Oidc__Providers__google__ClientId` and `Travel__Oidc__Providers__google__ClientSecret`; never expose the secret to the browser, Git, GitHub issues or chat. Configure `Travel__Oidc__Enabled=true` only after approval and a separate environment-specific check.
4. Use stable provider key `google`, authority and issuer `https://accounts.google.com`, and `Travel__Oidc__Providers__google__DisplayName=Google / Gmail`. Use `client_secret_post` (Google's documented server flow; also advertised in discovery). `client_secret_basic` is advertised too, but use it only after verifying that method for the chosen registration. Do not configure explicit endpoint overrides for standard Google discovery.
5. Owner: approve publishing/branding and any scope review that applies to the chosen setup. An external project in Testing is not a public launch; identity-only scopes have a 100-test-user-cap exception but may show a testing warning. Extra Google API scopes can require review and quotas. Google requires `openid` plus `email`, `profile`, or both; `openid` alone is not sufficient. Configure the minimal Google scopes as `Travel__Oidc__Providers__google__Scopes__0=openid` and `Travel__Oidc__Providers__google__Scopes__1=email`. Deploy provider scope support before enabling Google; do not enable Google on an older revision that only requests `openid`. Do not request Gmail API access. If an email claim is supplied, treat it as optional display data, never as a linking key or authorization.

Direct Google settings (replace angle-bracket values in protected environment configuration only):

| Key | Value |
| --- | --- |
| `Travel__Oidc__Providers__google__Authority` | `https://accounts.google.com` |
| `Travel__Oidc__Providers__google__Issuer` | `https://accounts.google.com` |
| `Travel__Oidc__Providers__google__RedirectUri` | `<exact preview or production API origin>/api/v1/auth/oidc/callback/google` |
| `Travel__Oidc__Providers__google__ClientAuthenticationMethod` | `client_secret_post` |
| `Travel__Oidc__Providers__google__Scopes__0` / `__1` | `openid` / `email` |
| `Travel__Oidc__UiOrigin` | `<exact PWA origin for the matching environment>` |

The synthetic test deliberately varies an email claim to prove that Travel does not use it for authorization; Google's normal `email` claim is returned only when the `email` scope is requested.

The configured issuer is exact: Travel accepts `https://accounts.google.com`, not Google's legacy `accounts.google.com` spelling as a second issuer. The public discovery endpoint is `https://accounts.google.com/.well-known/openid-configuration`; authorization uses `https://accounts.google.com/o/oauth2/v2/auth`, token exchange `https://oauth2.googleapis.com/token`, and signing keys `https://www.googleapis.com/oauth2/v3/certs`. The synthetic fixture uses these public addresses but intercepts all HTTP; it never contacts Google and cannot prove registration, publishing or live callbacks.

Travel session and CSRF cookies are `SameSite=Strict`; a cross-site Google `form_post` must not receive them. The Google fixture sends only cookies marked `SameSite=None` at the cross-site callback (OIDC correlation and nonce), and models a separate same-origin continuation for session-bound linking. The callback returns `/login?oidc=continue&provider=google&flow=<opaque>` with a short-lived, protected `SameSite=Strict` continuation cookie named `.Travel.Oidc.Link.google.<flow>`; the PWA completes linking through `POST /api/v1/auth/oidc/complete/google?flow=<opaque>` with that matching cookie, the original Travel session and its CSRF header. The flow is required and separate browser tabs cannot overwrite each other. A different session cannot complete it; an identity already linked to a different Travel account returns HTTP `409` with outcome `conflict`. A direct callback request that forces the Strict Travel cookies would hide a real browser failure and is not evidence of linking.

## Acceptance evidence

| Gate | Required result |
| --- | --- |
| Synthetic regression | `dotnet test tests/Travel.Api.Tests/Travel.Api.Tests.csproj --filter FullyQualifiedName~GoogleOidcTests` verifies Google-shaped discovery, authorization-code/PKCE `S256`, the requested `openid email` scopes, state/nonce, confidential token request, exact issuer/audience and signed subject. The invited viewer stays a viewer; a changed email with the same stable `sub` signs into that account; a different `sub` with the same email does not. Unlinking preserves the invite session and trip role. |
| Preview registration and live sign-in | Owner: record project/client selection and consent status privately; confirm the deployed API actually serves `/api/v1/auth/oidc/*` and callback/UI origins match this environment. With a synthetic Google account, link an existing invited viewer, sign out and sign back in, and confirm the original role; test an unlinked identity, invalid state/nonce, and unlink/revocation. |
| Production registration and live sign-in | Owner: repeat separately with its own OAuth client and protected credential; record deployed revision, sanitized result and UTC time. A public liveness endpoint or local test does not establish this gate. Keep registration and secret rotation separate from preview. |

Google sign-in must not create Travel accounts, merge two accounts based on email, grant trips or change roles. The stable key is the provider namespace `google` plus Google's `sub`; never switch or auto-link on email. Preserve existing invitation/recovery and session revocation. Google documents `sub` as unique to a Google account and unchanged when its email changes; do not silently change the subject key for existing linked accounts when changing registrations. Owner evidence may include synthetic fixture IDs and sanitized outcomes only; never include tokens, codes, cookies, secrets, recovery material or private trip data.

Official references: [Google OpenID Connect](https://developers.google.com/identity/openid-connect/openid-connect), [Google discovery](https://accounts.google.com/.well-known/openid-configuration), [web server flow](https://developers.google.com/identity/protocols/oauth2/web-server), [publishing and verification](https://developers.google.com/identity/protocols/oauth2/production-readiness/overview).
