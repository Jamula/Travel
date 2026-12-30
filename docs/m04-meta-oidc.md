# M04: Meta direct adapter verification

Issue [#60](https://github.com/Jamula/Travel/issues/60) covers Meta traveler sign-in. The direct adapter is opt-in and separate from Entra External ID's built-in Facebook broker. No Meta app registration, credential, approval or live sign-in was configured or verified. The general [provider onboarding guide](m04-provider-onboarding.md) compares both paths; the [OIDC/PWA guide](m04-oidc-pwa.md) describes the shared sign-in and trip-access contract.

## Direct configuration

Keep `Travel__Oidc__Enabled=false` until the owner approves OIDC in that environment. To keep Meta off while another provider is enabled, explicitly set `Travel__Oidc__Providers__meta__Enabled=false`; named provider entries default to enabled. The ID `meta` is a stable namespace; it must not be changed for an already-linked account. Configure `Travel__Oidc__Providers__meta__*` independently for each environment:

| Key (after `Travel__Oidc__Providers__meta__`) | Value |
| --- | --- |
| `Enabled` | `false` until the owner approves a direct Meta registration and callback; `true` only for approved environments |
| `DisplayName` | `Meta / Facebook` |
| `Authority` and `Issuer` | `https://www.facebook.com` (exact issuer; do not substitute `facebook.com` or `graph.facebook.com`) |
| `AuthorizationEndpoint` | `https://www.facebook.com/v27.0/dialog/oauth` |
| `TokenEndpoint` | `https://graph.facebook.com/v27.0/oauth/access_token` |
| `JwksUri` | `https://www.facebook.com/.well-known/oauth/openid/jwks/` |
| `ResponseMode` | `query` (the callback is a browser GET) |
| `TokenEndpointMethod` | `get` |
| `ClientAuthenticationMethod` | `query` if sending a protected app secret; `client_secret_post` if explicitly suppressing it |
| `SendClientSecret` | `true` to send the protected secret as a query parameter; `false` to omit it and rely on PKCE |
| `ClientId` | The Meta app ID, supplied through protected runtime configuration |
| `ClientSecret` | The Meta app secret, supplied through protected runtime configuration when used; never place it in Git, chat, browser configuration or evidence |
| `RedirectUri` | The exact Travel API URL: `https://<api-host>/api/v1/auth/oidc/callback/meta` (use separate exact registrations for preview and production) |

Also configure `Travel__Oidc__UiOrigin` as an exact allowed browser origin and `Travel__AllowedOrigins__0` (or the next available index) with that origin. In production the browser and API must share the same public origin, with `/api/v1/*` routed to the API; credentialed cross-origin CORS is development-only. Separate localhost ports are supported only for same-site development. The Meta redirect is the API callback, not the UI login page. If a different API version is approved, change the authorization and token endpoints together and reverify them; v27.0 is an example, not evidence that Meta's testing OIDC feature supports that version. The explicit protocol is intentional: Meta's public discovery advertises an issuer, authorization and JWKS but omits a token endpoint and `code` response type. Do not replace this adapter with generic discovery-only configuration. The configured JWKS is fetched through the authentication backchannel; it must use HTTPS except for an explicitly configured development loopback. The GET exchange is rewritten only for the exact configured token endpoint, is not followed through redirects, and does not send an Authorization header or a token body. The PKCE verifier is sent on every exchange. With `SendClientSecret=false`, `ClientSecret` may be omitted for the explicit Meta GET exchange; a configured secret is not sent in that mode.

## Synthetic fixture

Run from the repository root:

```powershell
dotnet test tests/Travel.Api.Tests/Travel.Api.Tests.csproj --filter FullyQualifiedName~MetaOidcTests
```

`MetaOidcTests` configures the real ASP.NET middleware, the named `meta` scheme and explicit endpoint handler against a synthetic transport and synthetic RSA signing key. It exercises:

- GET callback with correlation, `state`, `nonce`, authorization code and S256; GET token exchange with code/verifier, exact redirect and optional protected secret; no HTTP body, Basic header or redirect following.
- An invited viewer links the `sub` subject, then signs in as the same Travel user with a changed email and no new trip role; an unrelated subject with the same email remains unlinked, and another account cannot reassign the linked subject. Unlinking preserves the existing invite session and viewer access.
- Invalid nonce, issuer, audience, signature, expiry and missing subject fail closed. An access token without an ID token and token-endpoint errors cannot create a Travel session or link.
- The explicit configuration retriever only fetches the configured JWKS, not Meta discovery; invalid JWKS data fails rather than silently falling back. The real middleware also fetches synthetic development-loopback JWKS through its configured backchannel and uses it to validate the callback. The named Meta provider can be independently disabled while another provider remains available.

These are synthetic fixtures only; they prove neither Meta registration nor live behavior. No real data or credentials are used.

## Owner decision and live gate

1. Choose direct Meta adapter versus Entra External ID built-in Facebook federation; do not assume either is enabled. For direct, register the Meta developer app/Facebook Login, exact Valid OAuth Redirect URIs, and app/site, privacy, terms and user-data deletion URLs as applicable. Approve Go Live/data handling and business or permission review if required. For broker, configure Meta in External ID's built-in Facebook provider and use that provider's broker callback URLs, not Travel's direct callback; a generic broker OIDC configuration is not a substitute for Meta's incomplete public discovery.
2. Store the Meta app ID/secret in protected environment configuration; register preview and production separately. Record the approved Graph API version and endpoints. The manual OIDC guide is marked testing and uses v11.0 examples; the current Login/version guide documents v27.0. The owner must verify that the approved version actually issues a valid ID token and supports the documented GET/PKCE flow.
3. With owner-approved synthetic accounts and a deployed API, verify the callback, token exchange, RS256 signature, exact issuer/audience/nonce/expiry and stable `sub`. Link an existing invited viewer, sign out and sign in again, confirm unchanged trip role and no access to unrelated trips, then unlink and confirm the invite session remains valid. Test invalid state/nonce and a distinct unlinked identity. No live claim is supported by local tests alone.

Official references: [Meta testing OIDC guide](https://developers.facebook.com/documentation/facebook-login/guides/advanced/oidc-token.md/), [Meta discovery](https://www.facebook.com/.well-known/openid-configuration), [JWKS](https://www.facebook.com/.well-known/oauth/openid/jwks/), [manual Login](https://developers.facebook.com/documentation/facebook-login/guides/advanced/manual-flow.md/), [ID token validation](https://developers.facebook.com/documentation/facebook-login/ios/limited-login/token/validating.md/), [Graph versions](https://developers.facebook.com/docs/graph-api/guides/versioning), [External ID Facebook federation](https://learn.microsoft.com/en-us/entra/external-id/customers/how-to-facebook-federation-customers).
