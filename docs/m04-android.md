# M04: Android PWA install and offline privacy

Issue: [#63](https://github.com/Jamula/Travel/issues/63). This is a physical Android receipt, separate from the browser fixture. The fixture uses only synthetic identities, a trip, itinerary, messages and protected-document metadata; do not use real trip records, booking references, passenger data or credentials.

## Automated fixture

From the repository root, with the pinned dependencies and a Chromium browser installed:

```text
dotnet build src/Travel.Web/Travel.Web.csproj
dotnet build src/Travel.Api/Travel.Api.csproj
dotnet build src/Travel.DevGateway/Travel.DevGateway.csproj
npm --prefix infra/worker ci
npm --prefix infra/worker exec -- playwright install chromium
npm --prefix infra/worker exec -- playwright test --config infra/worker/playwright.m04.config.js m04-android.spec.js
```

The M04 Playwright config uses ports 5280–5282 and discovers `infra/worker/e2e/m04-android.spec.js` through its inherited `testDir`. The spec enables service workers and uses Playwright's Pixel 7/Chromium profile. It points API requests at the shell origin and checks install metadata and icon dimensions, real service-worker activation, default public-only caches (every cached response body, including a non-API probe for message and readiness sentinels), and cold offline reopens in a new page after closing the original: without opt-in, with an explicitly approved itinerary, and after logout. It checks that unapproved itineraries, shared messages and protected-document metadata are absent; it also checks private IndexedDB/Cache Storage cleanup before logout reaches the API and again on an offline reopen. It does not prove an Android installation, launcher, physical network transition or physical data clearance.

## Owner physical-device receipt

Run against an approved deployed preview or production origin with a disposable synthetic trip and a synthetic member. Record the date/time in UTC, environment and origin, deployed revision, Android device/model, Android version, Chrome/browser version, and whether this is the initial install or an update. Use a synthetic trip ID and harmless labels only. No tokens, cookies, invitation/recovery material, real trip data, or private screenshots belong in GitHub; omit screenshots unless they show only synthetic/public content.

| Gate | Required owner action and evidence | Result |
| --- | --- | --- |
| Install and reopen | In Chrome, open the deployed origin and use the browser's **Install app** / **Add to Home screen** flow when available. Launch from the Android home screen; record the exact menu and whether it opens standalone without Chrome's address bar. Close and reopen from the launcher, then confirm the synthetic trip is accessible when signed in and online. | [ ] Not recorded |
| Default privacy | Before opting in, open the synthetic trip while online; confirm shared messages are visible online but not saved in Cache Storage or IndexedDB. Use Chrome DevTools via USB debugging/`chrome://inspect` if available. Record only cache names/URL paths and synthetic booleans; private API URLs, documents and data must not enter default public caches. Close the PWA, go offline and reopen the same trip: the unapproved itinerary and shared messages must remain unavailable; record the offline prompt. Reconnect before opting in. | [ ] Not recorded |
| Opt-in and cold offline reopen | Select **Save approved itinerary for offline use** and record that it confirms saving. Force-stop/close the installed app, enable airplane mode and turn Wi-Fi off, then launch it again from the home screen. Navigate to the same synthetic trip from within the app or restore its last route if supported. Confirm the explicitly saved itinerary is readable and shared messages/protected documents are absent; note which route was used and any offline recovery prompt. | [ ] Not recorded |
| Logout and private cleanup | While online and signed in, re-enable offline access for the synthetic trip; use an editor or owner role. Enable airplane mode and turn Wi-Fi off, then submit a synthetic edit. Confirm **Queued while offline; it will replay when connected.** and **Replay queued changes (1)**. While still offline, use **Traveler access** to leave the trip view before reconnecting (the trip view automatically replays on reconnect). Reconnect on **Traveler access**, not on the trip, and reload that page online if needed to show **Sign out**. Immediately before sign-out, confirm `await Travel.offlineState("SYNTHETIC_TRIP_ID")` reports `pending: 1` (use the actual synthetic ID; record only the count). If it is zero, repeat from offline edit submission; an empty queue does not pass. Use **Sign out** while online. Confirm signed-out access, `pending: 0`, and that the previously opted-in itinerary and queued private data are gone from IndexedDB/Cache Storage. Fully close the PWA, go offline and reopen the same trip from the launcher: the itinerary, queued edit, shared messages and protected documents must not appear; an unavailable/retry prompt is acceptable while offline. Keep public shell caches if present; they must not contain private trip data. | [ ] Not recorded |

If a gate fails, record its exact step, expected/actual result, reproducibility, and sanitized browser/OS versions; include a public/synthetic-only screenshot only if useful. A passing automated run is not a physical receipt and does not close #63.
