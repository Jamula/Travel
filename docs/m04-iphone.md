# M04 iPhone PWA evidence

Tracking: [#62 - Verify iPhone PWA install and offline itinerary](https://github.com/Jamula/Travel/issues/62).
Milestone: [M04](https://github.com/Jamula/Travel/milestone/4). This checklist is for a physical iPhone; Playwright's Chromium iPhone emulation is not an iOS device or a substitute for this gate.

## Automated fixture

From the repository root:

```sh
dotnet build src/Travel.Web/Travel.Web.csproj
dotnet build src/Travel.Api/Travel.Api.csproj
dotnet build src/Travel.DevGateway/Travel.DevGateway.csproj
npm --prefix infra/worker ci
npm --prefix infra/worker exec -- playwright install chromium
npm --prefix infra/worker run test:e2e -- m04-iphone.spec.js
```

The spec is discovered by both `infra/worker/playwright.config.js` and `infra/worker/playwright.m04.config.js`. To use the latter explicitly, run `npm --prefix infra/worker exec -- playwright test --config infra/worker/playwright.m04.config.js m04-iphone.spec.js`. The default command above uses ports 5180-5182; the M04 config uses 5280-5282. The tests use a synthetic editor, trip and itinerary; no real account, trip data or credentials are required. The tests enable an actual service worker in Playwright Chromium and explicitly use the iPhone 13 user-agent, viewport and touch emulation; they require only the Chromium browser already installed by CI. The browser is not physical Safari and cannot establish installation, standalone reopening or iOS-specific storage behavior.

| Automated case | What it proves locally |
| --- | --- |
| `iPhone install metadata and the real service worker expose only a public shell` | Manifest, Apple touch icon, viewport, real worker activation and public-only cache boundaries; native API, trip-protected document and `/documents/` fetches are observed by the worker and bypass it. A synthetic positive cache probe proves the assertions detect private data. It cannot test the iOS Add to Home Screen UI. |
| `iPhone offline reopen shows only the explicitly saved itinerary and no shared message` | The fixture is private by default; opt-in stores only approved itinerary fields; closing the tab and reopening the trip offline from the public shell shows the approved itinerary without shared messages or protected-document metadata. Readiness and protected documents return synthetic data; only the document title is exposed online, not its contents. Reservations and archive entries return empty successful responses so unrelated `404` access gates do not hide the trip. |
| `iPhone logout purges the opted-in itinerary and queued private data but keeps the public shell` | The itinerary, queued message and prefixed private cache are present immediately before signout, and absent when the logout request reaches the fixture; anonymous trip access, followed by closing and reopening offline, shows no private data and the public shell remains. The message POST alone is failed so reconnect replay cannot clear data first. |

## Physical iPhone owner checklist

Entry gate: the owner provides an accessible deployed preview or production PWA and an authorized **synthetic** trip with an approved itinerary and a synthetic shared message. Do not use real trip records, invitations, recovery tokens or private screenshots as evidence. Use a fresh browser profile or an expendable test device; if an existing Travel install is present, document whether it was removed before beginning.

Record before testing: date/UTC, environment URL, deployed revision if available, iPhone model, iOS version, Safari/browser version, whether a prior install existed and a synthetic fixture identifier. Record an expected/actual outcome and a sanitized link or text receipt for each row. Do not close #62 without the physical receipt.

| Step | Owner action and expected result | Evidence |
| --- | --- | --- |
| 1 - Install | In Safari on the physical iPhone, open the deployed origin and use Share > Add to Home Screen. Record that installation is offered and succeeds; record the icon/name. | [ ] model/iOS/Safari; [ ] sanitized install receipt |
| 2 - Reopen | Close Safari and launch Travel from the Home Screen icon, not a Safari tab. Reopen after fully closing the PWA; confirm it opens standalone at the intended origin. Record a sanitized Home Screen or launch receipt if available. | [ ] standalone launch/reopen; [ ] origin/revision |
| 3 - Default privacy | Sign in with the synthetic fixture; visit its trip and confirm the shared message is visible online. Before opting in, inspect the site data if available: the approved itinerary and shared message are absent from default caches; no protected document is cached. Do not capture private values. | [ ] private-by-default observation; [ ] synthetic fixture ID only |
| 4 - Opt in and go offline | On the trip, select **Save approved itinerary for offline use** and wait for **Itinerary saved for offline use.** Enable Airplane Mode and disable Wi-Fi; fully close and reopen the installed PWA. Open the same synthetic trip and confirm the approved itinerary is readable, shared messages are absent, and the offline message is explicit. | [ ] offline itinerary readable; [ ] shared messages absent; [ ] sanitized offline receipt |
| 5 - Logout and purge | Reconnect, use **Traveler access > Sign out**, and confirm private data is removed from site storage (including the itinerary and any queued edits). Reopen the trip anonymously, then go offline and reopen it again: no private itinerary, messages or documents should appear. | [ ] logout and anonymous/offline reopen; [ ] cache/storage purge |
| 6 - Optional accessibility | If available, record VoiceOver and iOS versions and whether the trip, offline state and alerts can be reached and announced. This is supplementary; #64 is the separate desktop accessibility/collaboration lane. | [ ] optional VoiceOver outcome |

Safari inspection, when available: enable Web Inspector (iOS **Settings > Apps > Safari > Advanced > Web Inspector**, or **Settings > Safari > Advanced** on older versions), connect to a trusted Mac and open Safari **Develop**. In the site storage inspector, check `travel-shell-*` Cache Storage and IndexedDB `travel-private-v1` stores `state`, `itineraries` and `queue`. The public shell can remain after logout; private data must not. Only report names/counts and pass/fail, never private values or token/cookie headers. If the inspector is unavailable, record that limitation; it does not replace the owner gate for absence of private cached data.

If a step fails, record the step, exact expected/actual behavior, device/iOS/Safari versions, deployed revision and synthetic fixture ID in #62. Attach no sensitive screenshot or data; if necessary, provide a sanitized screenshot of only public UI/labels. Browser automation may help reproduce a defect but cannot close the physical-device gate.
