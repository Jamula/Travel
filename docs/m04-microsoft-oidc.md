# M04: Microsoft / Hotmail OIDC registration

Issue: [#58](https://github.com/Jamula/Travel/issues/58). Status: provider-specific synthetic fixtures and public discovery only. No Travel app registration, real account, secret, preview/production enablement, or live sign-in has been verified. The global OIDC option remains disabled by default.

## Direct personal-account registration

| Setting | Microsoft / Hotmail value |
| --- | --- |
| Stable Travel provider ID | `microsoft`; never rename it after accounts link, and do not share it with a broker-issued subject namespace. |
| Account type | **Personal Microsoft accounts only** (Hotmail, Outlook.com and Live); this fixture does not enable organizational accounts. The owner must confirm this policy for Travel. |
| Authority | `https://login.microsoftonline.com/consumers/v2.0` |
| Discovery | `https://login.microsoftonline.com/consumers/v2.0/.well-known/openid-configuration` |
| Issuer | `https://login.microsoftonline.com/9188040d-6c67-4c5b-b112-36a304b66dad/v2.0`; this concrete personal-account issuer is distinct from the authority and is required in Travel configuration. With the `microsoft` provider ID and `consumers` authority, startup rejects a missing, templated or different issuer rather than enabling a broken sign-in. |
| Authorization endpoint | `https://login.microsoftonline.com/consumers/oauth2/v2.0/authorize` |
| Token endpoint | `https://login.microsoftonline.com/consumers/oauth2/v2.0/token` |
| JWKS | `https://login.microsoftonline.com/consumers/discovery/v2.0/keys` |
| Client | Confidential **Web** application, registered separately for preview and production; the owner supplies each client ID through protected configuration. |
| Authentication | `client_secret_post` is advertised and is the existing Travel implementation; `client_secret_basic` is also advertised. No reusable secret is committed. For production Microsoft recommends certificates or federated credentials; those mechanisms are not implemented in this direct confidential-client flow. Do not silently substitute a shared secret for an approved production credential policy. |
| Flow | Authorization `code`, `form_post` response, S256 PKCE, state and nonce; only `openid` is requested by Travel. `profile` and `email` are advertised but not requested; `email` and `preferred_username` are not identity keys. No Microsoft Graph permission is needed for this identity-only request. |
| Callback | `https://<api-origin>/api/v1/auth/oidc/callback/microsoft`, with distinct exact preview/production registrations. Do not register the legacy unqualified callback for this named provider. |
| Browser origin | In production, serve the PWA and route `/api/v1/*` to the API on the **same public origin** (scheme, host and port). Set `Travel__Oidc__UiOrigin` to that exact origin and include it in `Travel__AllowedOrigins`. The API enables credentialed CORS only in development; separate browser/API hosts plus an allowlist entry are not sufficient. |

The public discovery above advertises `code`, `form_post`, `client_secret_post`, `client_secret_basic`, `RS256` and `pairwise` subjects. It publishes the concrete issuer above, not a literal `{tenantid}`. The `common` authority is a different account/tenant policy, and its templated issuer must not be accepted as a wildcard; Travel rejects that template for the `microsoft` provider on the Microsoft login host. Do not switch a linked provider to `common`, to an organizational tenant or to a broker without an explicit subject migration plan. The `consumers` issuer here is not interchangeable with `https://login.live.com` in the distinct Entra External ID broker/custom-MSA configuration.

## Runtime configuration (no credential values)

Configure the following independently in preview and production, using approved protected runtime settings for `ClientId` and `ClientSecret`. The public PWA origin must route `/api/v1/*` to the API and be allowlisted; configure the provider callback on that same origin, for example `https://travel.jamula.net/api/v1/auth/oidc/callback/microsoft`. The production API does not enable credentialed cross-origin calls. A separate API hostname is not sufficient; if a distinct hostname is unavoidable, an approved same-origin reverse proxy or an explicit separately reviewed credentialed CORS/CSRF and cookie deployment is required before enablement. The preview and production registrations, credentials and ASP.NET Data Protection key rings must not be shared.

```text
Travel__AllowedOrigins__0=https://<browser-origin>
Travel__Oidc__Enabled=true
Travel__Oidc__UiOrigin=https://<browser-origin>
Travel__Oidc__Providers__microsoft__DisplayName=Microsoft / Hotmail
Travel__Oidc__Providers__microsoft__Authority=https://login.microsoftonline.com/consumers/v2.0
Travel__Oidc__Providers__microsoft__Issuer=https://login.microsoftonline.com/9188040d-6c67-4c5b-b112-36a304b66dad/v2.0
Travel__Oidc__Providers__microsoft__ClientAuthenticationMethod=client_secret_post
Travel__Oidc__Providers__microsoft__RedirectUri=https://<public-pwa-and-api-origin>/api/v1/auth/oidc/callback/microsoft
Travel__Oidc__Providers__microsoft__ClientId=<protected setting>
Travel__Oidc__Providers__microsoft__ClientSecret=<protected setting>
```

Do not set `Enabled=true` before the owner approves the environment and registration. The generic flow requests `openid` only; do not add an email scope or treat email as a stable key merely to obtain a display name. The API validates issuer, audience/client ID, signature, expiry, state and nonce. It links the stable Microsoft `sub` only to an already invited Travel user and never assigns trip roles from external claims.

## Owner verification gates

1. Confirm the personal-only account policy and exact preview/production API callback and browser origins. Register separate Web clients, or confirm existing registrations for each environment; confirm which owner controls registration and credential rotation.
2. Supply each client ID and protected credential via approved runtime settings, not GitHub or chat. Confirm the production credential policy; if certificate/federated credentials are mandatory, the current direct implementation must not be claimed to implement them. Verify separate, persistent Data Protection key rings.
3. With approved synthetic Microsoft/Hotmail accounts, invite an existing viewer; link `microsoft`; sign out; sign back in. Verify the same Travel user and viewer role, and that another trip remains inaccessible. A distinct unlinked subject with the same synthetic email must not sign in.
4. Verify the linked session is revoked on its next protected request; unlinking must not remove the original invite session or its role. Verify invalid state, nonce, issuer and audience produce a failure without a Travel session.
5. Repeat in preview and production using separate registrations and sanitized evidence: date/UTC, environment, deployed API revision, exact provider ID, expected/actual outcomes and no real account data, tokens, codes, cookies or secrets. If deployment does not route `/api/v1/auth/oidc/*` to the API, record that as an owner dependency, not a local test success.

Local evidence: `dotnet test tests/Travel.Api.Tests/Travel.Api.Tests.csproj --filter FullyQualifiedName~MicrosoftOidcTests`. The suite uses in-memory discovery and an intercepted token endpoint; it does not call Microsoft or prove any registration, credential or live account. It covers startup rejection of missing, templated or different personal-account issuers, the public URL/issuer shape, the `client_secret_post` PKCE exchange, existing-account/role preservation, wrong issuer/audience/nonce/state/signature/expiry, and no auto-linking or reassignment. Public discovery was checked separately; it is not live sign-in evidence.

Official references: [Microsoft registration and account types](https://learn.microsoft.com/en-us/entra/identity-platform/quickstart-register-app), [OIDC](https://learn.microsoft.com/en-us/entra/identity-platform/v2-protocols-oidc), [authorization code and PKCE](https://learn.microsoft.com/en-us/entra/identity-platform/v2-oauth2-auth-code-flow), [ID token and tenant claims](https://learn.microsoft.com/en-us/entra/identity-platform/id-token-claims-reference), [production credentials](https://learn.microsoft.com/en-us/entra/identity-platform/how-to-add-credentials).
