# Architecture: Jamula Travel

**Status:** Travel is standalone. Azure Static Web Apps Free hosts the deployed API and PWA. Cosmos resources and separate certificate-based production/preview identities are provisioned; public routing and DNS are live, while authenticated Cosmos, OTel, recovery and real owner/provider acceptance remain separate gates. The original Cloudflare implementation remains an opt-in legacy reference.

**Decision owner:** @cyrusjamula

The planning documents were approved on 2026-12-21. The standalone ownership boundary was clarified by @cyrusjamula on 2026-12-21.

**Related:** [Design](design.md) | [Test cases](test-cases.md) | [Azure hosting](azure-hosting.md) | [Project README](../README.md)

## 1. Ownership and scope

Travel owns its application, trip data, access model, notifications, release configuration and Azure resources. It does not depend on another Jamula project for calendars, reminders, delivery, data, or shared infrastructure. Other projects are not prerequisites for a Travel deployment.

Travel supports authorized travelers and trip members. "Member" means a user with explicit access to one trip; it does not imply access to other trips or to another project. External services are optional adapters, not owners of Travel data.

| Boundary | Decision |
| --- | --- |
| Product | Travel planning, itineraries, reservations, documents, collaboration, MCP and archive |
| Access | Travel-owned invite-based access first; optional external identity later without changing trip permissions |
| Notifications | Travel owns scheduling, deduplication, status and delivery policy; a provider adapter may deliver notifications without becoming a project dependency |
| Data | Travel-owned persistence and private document storage; no shared database or cross-project data access |
| Deployment | Travel's own Azure resource group, Static Web App, CI and release gates |
| Integrations | Email, calendar, travel, loyalty and credit-card adapters are optional; unavailable providers use an explicitly labeled import-only fallback |

## 2. Logical architecture

```mermaid
flowchart LR
    Browser[Traveler browser / Blazor PWA] --> API[Travel API]
    Assistant[AI assistant / MCP client] --> API
    API --> Access[Invites, recovery, sessions and trip roles]
    API --> Domain[Trips, itinerary, reservations, sources and documents]
    API --> Collaboration[Messages, suggestions and revision history]
    API --> MCP[MCP scopes and exact-action approvals]
    API --> Feedback[Public feedback with explicit consent]
    API --> Notifications[Travel reminders and notification delivery]
    API --> Data[Travel data gateway]
    Data --> Storage[Travel-owned persistence and private documents]
    API --> OTel[OpenTelemetry logs, metrics and traces]
    API -.-> Providers[Optional external provider adapters]
    Feedback -.-> GitHub[GitHub Issues: public feedback only]
```

The PWA and MCP use the same API and authorization rules. A tool scope cannot elevate a viewer or restore access to a removed trip member. Consequential external actions require explicit approval for the exact action and target. The PWA feedback button is public and uses Turnstile; authenticated MCP feedback uses explicit `publish:true` consent and does not attach trip data.

## 3. Azure target and current state

```mermaid
flowchart LR
    Browser[Browser] --> Prod[Static Web Apps Free: travel-web]
    Preview[Release preview] --> PreviewApp[Static Web Apps Free: travel-web-preview]
    Prod --> Web[Blazor static assets]
    Prod --> ProdFn[Managed Azure Functions]
    PreviewApp --> PreviewFn[Separate managed Azure Functions]
    ProdFn --> Live[GET /api/live: deployed liveness]
    ProdFn --> API[Travel API, auth and MCP: public routing deployed]
    PreviewFn --> API
    API -.-> ProdData[Cosmos: travel / data]
    API -.-> PreviewData[Cosmos: travel / preview-data]
    ProdIdentity[Production Entra certificate identity] --> ProdData
    PreviewIdentity[Separate preview Entra certificate identity] --> PreviewData
    API -.-> GitHub[GitHub Issues: feedback token not configured]
```

| Component | Current state |
| --- | --- |
| Resource group / region | `rg-travel` / `centralus` |
| Static Web Apps | `travel-web` production and `travel-web-preview`, both Free; the legacy preview slot is not used by the new release workflow |
| Managed Functions | The deployed package exposes `GET /api/live` plus the public API and MCP routing; liveness is not application readiness |
| API and auth | ASP.NET Core and the in-process Azure Functions adapter are deployed; anonymous auth/MCP return `401`, while authenticated Cosmos and release-account verification remain open |
| Persistence | Cosmos Free Tier account `travel-bvww5at5dkdf4`, database `travel`, containers `data` and `preview-data`; distinct certificate-based Entra identities have container-scoped RBAC |
| Feedback | PWA button and authenticated MCP capture are implemented; live Azure feedback returns `404` and the protected GitHub token is not configured |
| Private documents | The Cosmos adapter stores private document payloads in data documents; it does not use public object storage |
| DNS | `travel.jamula.net` is configured and Azure reports `Ready`; HTTPS `/`, `/build.json` and `/api/live` return `200` |
| Observability | API instrumentation exists locally; Azure production export and external uptime remain unverified |

Azure resources belong to Travel. No other project is required to deploy, authenticate, store data, or deliver reminders. Cosmos uses Free Tier with a 1,000 RU/s hard throughput cap; storage above the Free Tier allowance can still incur cost. The current Static Web Apps are on Free and do not support managed identity. Separate Microsoft Entra service principals use certificate credentials (the tenant policy rejects passwords); their protected private keys stay in Azure app settings and their Cosmos roles are scoped to their respective containers. Public routing is deployed; authenticated data access, feedback capture and recovery still require separate evidence.

## 4. Local Aspire topology

```mermaid
flowchart LR
    Web[Blazor PWA: localhost:5173] --> API[ASP.NET API: localhost:5080]
    API --> Cosmos[Cosmos emulator: travel / data]
    Cosmos --> Volume[Named volume: travel-cosmos]
    AppHost[Aspire AppHost] --> Web
    AppHost --> API
    AppHost --> Cosmos
    AppHost --> Dashboard[Local logs, traces and metrics]
```

| Resource | Purpose |
| --- | --- |
| `web` | Blazor PWA at `http://localhost:5173` |
| `api` | ASP.NET Core API at `http://localhost:5080` |
| `cosmos` | Cosmos emulator with named volume `travel-cosmos`; `travel` database and `data` container |
| `bootstrap-secret` | Aspire secret parameter for local owner setup |
| Aspire dashboard | Local logs, traces and metrics |

The API uses the Cosmos emulator by default and waits for it before starting. The legacy SQLite gateway is opt-in only; its existing data is not copied to Cosmos automatically.

## 5. Data and authorization

| Area | Contract |
| --- | --- |
| Identity | Users, revocable sessions, single-use invites and recovery tokens; no ChatGPT account required |
| Trip access | Explicit owner/editor/viewer roles per trip; inaccessible trips return the same `404` as unknown trips |
| Trip content | Itineraries, reservations, transportation, document metadata, sources and conflicts; timed events use UTC plus an IANA zone |
| Collaboration | Trip-scoped messages and suggestions, revision/conflict handling and audited changes |
| Templates | Independent trip IDs and copied safe fields only; no private documents or booking references |
| MCP | Same trip authorization and scopes; exact approval for consequential actions; replay-safe mutations; authenticated public feedback requires explicit consent |
| Notifications | Travel schedules, deduplicates and tracks reminders; delivery is behind a Travel-owned interface with stable idempotency keys |
| Archive | Owner-safe export/restore and authorized memories/lessons; secrets and unrelated trip data are excluded |

Azure persistence must preserve the existing authorization and atomicity guarantees. Cosmos cannot execute SQLite SQL or triggers; supported operations must be explicitly implemented and tested, not silently translated.

## 6. Milestone gates

| Milestone | Remaining gate |
| --- | --- |
| M01 | Deploy the full API/auth/data path on Azure; prove atomic operations, restore and telemetry before real data |
| M02 | Synthetic Singapore import is implemented; real source inventory and owner reconciliation remain |
| M03 | Multi-trip, templates, lifecycle and membership are implemented locally; live verification remains |
| M04 | PWA/collaboration is implemented locally; physical-device E2E and real OIDC provider selection/verification remain |
| M05 | Authenticated MCP is implemented locally; Azure-hosted compatibility and a real ChatGPT connection remain |
| M06 | Closed/manual-only; live provider credentials and scopes remain separate owner decisions |
| M07 | Reminder/archive foundations exist; Travel-owned delivery and live retry/idempotency remain |
| M08 | Import/preview/commit and PDF/calendar fixture foundations are merged; owner-provided real sources and live TripIt API qualification remain separate gates |

M01-M08 are [GitHub milestones](https://github.com/Jamula/Travel/milestones); see the README for linked open issues. ASF onboarding is tracked separately with [Jamula/SoftwareFactory](https://github.com/Jamula/SoftwareFactory/issues/316); it does not transfer ownership of Travel data, access, notifications or Azure resources.

## 7. Operational and security boundaries

- Never commit real trip records, booking references, passenger data, passport details, tokens or private messages.
- Keep private documents and protected trip pages out of public caches and anonymous access.
- Use explicit origin/CSRF checks for cookie-authenticated mutations; revoke access on the next protected request.
- Keep telemetry privacy-safe: allowlist operation names, outcomes and coarse timings; never collect names, booking references, document URLs or tokens.
- Verify Azure cost controls before enabling paid features or metered telemetry. Cosmos Free Tier has a throughput cap but no hard cap on storage cost; a budget alert is not a hard spending cap.
- Keep external provider credentials server-side and opt-in; a missing provider must surface explicitly rather than claim automatic sync.
