# M04 desktop accessibility and collaboration evidence

Tracking: [#64: Verify desktop accessibility and collaboration](https://github.com/Jamula/Travel/issues/64).
This checklist is for a physical desktop/browser and an actual screen reader. Automated
Chromium checks are supplementary; they do not close the issue or establish physical
keyboard, screen-reader, browser, or deployment behavior.

## Owner prerequisites

- Obtain an accessible deployed preview or production URL and record its exact revision
  (full commit SHA or deployed artifact revision), environment and UTC date. If a deployed
  URL is unavailable, record it as a blocker; do not use a local URL as live evidence.
- Use only disposable synthetic data. Prepare a trip with an owner and two editors
  (separate sessions/devices), plus a viewer or a third editor that can be revoked.
  Record fixture labels only, never real participant IDs, trip data or access tokens.
- Record desktop OS and version, browser and version, assistive technology and version
  (for example NVDA + Firefox, NVDA + Chrome, or VoiceOver + Safari), and input mode
  (physical keyboard or configured keyboard navigation). Record zoom, browser settings
  and whether the screen reader is running independently of browser automation.
- If the browser supports PWA installation, record whether it is installed or used as a
  tab. Use the same browser profile for offline/reopen checks, and separate profiles or
  devices for different synthetic members. Keep any evidence with private content in
  protected owner storage; do not attach it to GitHub. No real screenshots, tokens,
  cookies, recovery material, booking references, or participant details.

## Physical evidence checklist

Mark each row `PASS`, `FAIL` or `BLOCKED`; add the exact fixture, steps, expected/actual
outcome and sanitized evidence reference. Do not mark an unperformed action as pass.

| Check | Owner action and expected evidence |
| --- | --- |
| Keyboard entry and landmarks | Start from the trip page without a mouse. Tab to **Skip to main content**; Enter focuses main. Verify a visible focus indicator, a single trip heading, named navigation/main regions and a logical tab order. Continue through **Add a reservation** and **Refresh reservations**, then collaboration controls, and back to **Back to trips**. Record focus order and any hidden, lost or trapped focus. |
| Offline opt-in and status | With no prior opt-in, confirm no private trip data is shown from a previous session. Keyboard-activate **Save approved itinerary for offline use**; verify focus moves to **Remove offline data and queued changes** and the status is announced. Keyboard-activate removal and verify focus returns to opt-in. While still online, save the itinerary for offline use again. Then reopen offline and verify only the opted-in itinerary is shown, not shared messages or protected documents. Record whether the screen reader announces the saved/offline status and whether focus is visible. |
| Messages and suggestions | Keyboard-open **Kind**, select **Message** and **Suggestion** in separate submissions, enter synthetic text and activate **Send**. Verify both appear once with their kinds and the saved status is announced. From a listed message, keyboard-activate its named **Edit** button; verify focus moves to the populated message field. Change text, cancel, then edit and save; verify focus returns to the originating button and that **Save edit**/**Cancel edit** are available only while editing. Record whether existing messages/suggestions and any error are understandable with the screen reader. |
| Revision conflict | In two separate editor sessions, load the same trip revision. Editor A saves a title; Editor B saves a different title against the stale revision. Verify B gets explicit conflict feedback and A's title is preserved. Reload B, open **Change history and conflicts**, verify the winner and conflict record, then explicitly submit B's new edit against the latest revision. Repeat for a message edit if supported; confirm no silent overwrite. Record the revision values and status/alert announcement. |
| Reconnect without duplicates | Opt in; disconnect the browser, submit one message and one suggestion, and confirm queued status. Reconnect, then trigger another reconnect or manual replay. Verify each item appears once, the queue is empty and repeated replay does not add another item. On a second editor, verify both entries and history converge without duplication. Record sanitized operation/queue counts, not private text. |
| Revoked member cannot replay | Using an opted-in editor, queue a mutation offline; from the owner session remove that member (not just downgrade), then reconnect the editor. Verify an inaccessible-trip response, no queued replay, no private itinerary or shared messages, and that reload still denies access. Optionally downgrade a separate editor to viewer and confirm queued writes clear and editor controls disappear. If this is a 401/session revocation instead, record sign-in recovery separately; it is not a substitute for membership removal. Record the access outcome and absence of replay, not tokens. |
| PWA install/reopen and layout | Where supported, install or launch the installed PWA, reopen with the same synthetic profile and compare with a browser tab. Verify offline opt-in behavior, no horizontal overflow at a normal desktop width and 200% zoom (or record the actual supported zoom), and that focus is never clipped. If the browser does not support installation, record that fact; it does not replace the keyboard/screen-reader check. |

## Result record

Copy and fill for each tested environment. Use links to sanitized evidence only; do not
put private screenshots or secrets in GitHub.

```text
Issue: #64
UTC date/time:
Environment/URL (non-secret):
Full deployed revision:
Desktop OS/version:
Browser/version and install mode:
Screen reader/version and keyboard mode:
Zoom and relevant settings:
Synthetic fixture labels (trip/owner/editor A/editor B/viewer):
Check / PASS-FAIL-BLOCKED:
Steps and expected vs actual result:
Sanitized evidence reference (if any):
Remaining blocker / exact next owner action:
```

## Automated fixture coverage

Run from the repository root after installing dependencies and building the three E2E
web-server projects (`Travel.Web`, `Travel.Api`, `Travel.DevGateway`):

```powershell
npm --prefix infra/worker ci
npm --prefix infra/worker run test:e2e -- --list e2e/m04-desktop.spec.js
npm --prefix infra/worker run test:e2e -- e2e/m04-desktop.spec.js
```

The default config starts ports 5180-5182; coordinate with other worktrees before
running browser tests. The `playwright.m04.config.js` config uses ports 5280-5282
instead; pass `--config playwright.m04.config.js` after `test:e2e --` for an
isolated run. Set `TRAVEL_M04_E2E_PORT` to another available base port (for
example `5480` for 5480-5482) if another worktree already uses 5280-5282.
The spec owns its synthetic API fixture, including the reservation editor,
archive memories and lessons, readiness and documents. That fixture is isolated
from the shared browser config and API/backend. An accessible synthetic trip
returns those collections; 401, 403, and 404 still deny the trip. It covers
desktop keyboard focus and landmarks, including reservation controls, message/suggestion
submission, trip and message revision conflicts, reconnect idempotency, and
401/403/404 queue denial. It does not provide physical screen-reader evidence or
verify live production routes. Browser automation cannot substitute for the owner
performing the physical checklist above.
