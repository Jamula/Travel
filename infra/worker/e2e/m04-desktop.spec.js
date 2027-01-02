import { test, expect as baseExpect } from "@playwright/test";

const expect = baseExpect.configure({ timeout: 30_000 });
test.describe.configure({ timeout: 180_000 });

const tripId = "00000000-0000-0000-0000-000000000164";
const user = "synthetic-desktop-editor";
const tripTitle = "Synthetic desktop collaboration";
const existingMessage = "Synthetic existing desktop message";
const existingSuggestion = "Synthetic existing desktop suggestion";
const itineraryTitle = "Synthetic desktop offline itinerary";
const timestamp = "2027-04-02T12:00:00Z";
const itinerary = [{ title: itineraryTitle, kind: "activity", status: "confirmed", day: "2027-04-02", position: 1 }];

const failure = (code, message) => ({ error: { code, message } });
const messageView = (id, kind, body, revision = 1) => ({
  id, tripId, authorId: user, kind, body, revision, createdAt: timestamp, updatedAt: timestamp,
});

async function fixture(page) {
  const state = {
    network: true, access: 200, session: 200, role: "editor", revision: 1, title: tripTitle,
    messages: [messageView("synthetic-desktop-message", "message", existingMessage),
      messageView("synthetic-desktop-suggestion", "suggestion", existingSuggestion)],
    attempts: [], committed: [], history: [], conflicts: [],
  };
  await page.route("**/appsettings.Development.json", route => route.fulfill({
    json: { Travel: { ApiUrl: new URL(test.info().project.use.baseURL).origin + "/" } },
  }));
  await page.route("**/api/v1/**", async route => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    const method = request.method();
    const prefix = `/api/v1/trips/${tripId}`;
    const json = (value, status = 200) => route.fulfill({ status, json: value });
    const denied = status => json(failure(status === 401 ? "unauthorized" : status === 403 ? "forbidden" : "not_found",
      status === 401 ? "A valid session is required." : status === 403 ? "The operation is not permitted." : "This trip is unavailable."), status);
    const offline = () => route.abort("internetdisconnected");
    const conflict = (operation, resourceId, expected, current) => {
      state.conflicts.push({ id: `synthetic-conflict-${state.conflicts.length + 1}`, resourceId, operation,
        expectedRevision: expected, currentRevision: current, createdAt: timestamp });
      return json(failure("conflict", "The revision changed. Refresh and explicitly retry with the current revision."), 409);
    };
    const trip = () => ({ id: tripId, slug: "synthetic-desktop", title: state.title, revision: state.revision, role: state.role });
    if (path === "/api/v1/auth/session") {
      return state.session === 200
        ? json({ userId: user, sessionId: "synthetic-desktop-session", isOwner: false, csrfToken: "synthetic-desktop-csrf" })
        : denied(state.session);
    }
    if (path === prefix && method === "GET") return state.access === 200 ? json(trip()) : denied(state.access);
    if (path === `${prefix}/itinerary` && method === "GET") {
      if (state.itineraryReadsLeft === 0) return json(failure("unavailable", "Synthetic itinerary outage."), 500);
      if (state.itineraryReadsLeft) state.itineraryReadsLeft--;
      return state.access === 200 ? json({ itinerary }) : denied(state.access);
    }
    if (path === `${prefix}/reservation-editor` && method === "GET") {
      return state.access === 200 ? json({ reservations: [], conflicts: [] }) : denied(state.access);
    }
    if (path === `${prefix}/memories` && method === "GET") {
      return state.access === 200 ? json({ memories: [] }) : denied(state.access);
    }
    if (path === `${prefix}/lessons` && method === "GET") {
      return state.access === 200 ? json({ lessons: [] }) : denied(state.access);
    }
    if (path === `${prefix}/readiness` && method === "GET") {
      return !state.network ? offline() : state.access === 200
        ? json({ tripId, entryStatus: "unverified", entryEligibility: "unverified" }) : denied(state.access);
    }
    if (path === `${prefix}/documents` && method === "GET") {
      return !state.network ? offline() : state.access === 200 ? json({ documents: [] }) : denied(state.access);
    }
    if (path === `${prefix}/messages` && method === "GET") {
      return state.access === 200 ? json({ messages: state.messages, suggestions: [] }) : denied(state.access);
    }
    if (path === `${prefix}/messages` && method === "POST") {
      const body = request.postDataJSON();
      state.attempts.push({ path, method, body });
      if (!state.network) return offline();
      if (state.access !== 200) return denied(state.access);
      if (state.role === "viewer") return denied(403);
      const prior = state.committed.find(item => item.key === body.idempotencyKey);
      if (prior) return json(prior.message);
      const message = messageView(`synthetic-created-${state.committed.length + 1}`, body.kind, body.body);
      state.committed.push({ key: body.idempotencyKey, message });
      state.messages = [...state.messages, message];
      return json(message, 201);
    }
    if (path.startsWith(`${prefix}/messages/`) && method === "PATCH") {
      const body = request.postDataJSON();
      const id = path.split("/").at(-1);
      state.attempts.push({ path, method, body });
      if (!state.network) return offline();
      if (state.access !== 200) return denied(state.access);
      if (state.role === "viewer") return denied(403);
      const current = state.messages.find(item => item.id === id);
      if (body.revision !== current.revision) return conflict("message.edit", id, body.revision, current.revision);
      const message = { ...current, body: body.body, revision: current.revision + 1 };
      state.messages = state.messages.map(item => item.id === id ? message : item);
      return json(message);
    }
    if (path === `${prefix}/collaboration` && method === "PATCH") {
      const body = request.postDataJSON();
      state.attempts.push({ path, method, body });
      if (!state.network) return offline();
      if (state.access !== 200) return denied(state.access);
      if (state.role === "viewer") return denied(403);
      if (body.revision !== state.revision) return conflict("trip.edit", tripId, body.revision, state.revision);
      state.title = body.title;
      state.revision++;
      state.history.push({ id: `synthetic-history-${state.revision}`, actorId: user, action: "trip.edit", revision: state.revision, createdAt: timestamp });
      return json(trip());
    }
    if (path === `${prefix}/history`) return state.access === 200 ? json({ history: state.history }) : denied(state.access);
    if (path === `${prefix}/conflicts`) return state.access === 200 ? json({ conflicts: state.conflicts }) : denied(state.access);
    return denied(404);
  });
  return state;
}

async function openTrip(page) {
  await page.goto(`/trips/${tripId}`, { waitUntil: "domcontentloaded" });
  await expect(page.getByRole("heading", { name: tripTitle })).toBeVisible({ timeout: 60_000 });
  await expect(page.getByText(existingMessage, { exact: false })).toBeVisible({ timeout: 60_000 });
}

async function expectNotice(page, text) {
  await expect(page.getByRole("status").filter({ hasText: text })).toHaveText(text);
}

async function optIn(page) {
  await page.getByRole("button", { name: "Save approved itinerary for offline use" }).click();
  await expectNotice(page, "Itinerary saved for offline use.");
  await expect(page.getByText(itineraryTitle, { exact: false })).toBeVisible();
}

async function queue(page, kind, body) {
  await page.getByLabel("Kind").selectOption(kind);
  await page.getByLabel("Message", { exact: true }).fill(body);
  await page.getByRole("button", { name: "Send", exact: true }).click();
  await expectNotice(page, "Queued while offline; it will replay when connected.");
}

async function queueState(page) {
  return page.evaluate(({ user, trip }) => window.Travel.queue(user, trip), { user, trip: tripId });
}

async function offlineState(page) {
  return page.evaluate(trip => window.Travel.offlineState(trip), tripId);
}

async function itineraryState(page) {
  return page.evaluate(async trip => (await window.Travel.itinerary(trip)) ?? null, tripId);
}

async function visibleFocus(locator) {
  await expect(locator).toBeFocused();
  await expect.poll(() => locator.evaluate(element => {
    const style = getComputedStyle(element);
    return { visible: element.matches(":focus-visible"), style: style.outlineStyle, width: style.outlineWidth };
  })).toEqual({ visible: true, style: "solid", width: "3px" });
}

test("desktop keyboard follows landmarks and exposes focus and live status", async ({ page }) => {
  await fixture(page);
  await page.setViewportSize({ width: 1280, height: 900 });
  await openTrip(page);
  await expect(page.getByRole("banner")).toBeVisible();
  await expect(page.getByRole("navigation", { name: "Main navigation" })).toBeVisible();
  await expect(page.getByRole("main")).toBeVisible();
  await expect(page.getByRole("contentinfo")).toBeVisible();
  await expect(page.getByRole("heading", { level: 1, name: tripTitle })).toBeVisible();
  await expect(page.getByRole("heading", { level: 2, name: "Offline access" })).toBeVisible();
  await expect(page.getByRole("heading", { level: 2, name: "Trip messages and suggestions" })).toBeVisible();
  await page.getByRole("link", { name: "Jamula Travel home" }).focus();
  await page.keyboard.press("Shift+Tab");
  const skip = page.getByRole("link", { name: "Skip to main content" });
  await visibleFocus(skip);
  await page.keyboard.press("Enter");
  await expect(page.getByRole("main")).toBeFocused();
  await expect(page).toHaveURL(new URL(`/trips/${tripId}`, test.info().project.use.baseURL).href);
  await page.keyboard.press("Tab");
  await visibleFocus(page.locator("summary", { hasText: "Add a reservation" }));
  await page.keyboard.press("Tab");
  await visibleFocus(page.getByRole("button", { name: "Refresh reservations" }));
  await page.keyboard.press("Tab");
  const opt = page.getByRole("button", { name: "Save approved itinerary for offline use" });
  await visibleFocus(opt);
  await page.keyboard.press("Enter");
  await expectNotice(page, "Itinerary saved for offline use.");
  await visibleFocus(page.getByRole("button", { name: "Remove offline data and queued changes" }));
  await page.keyboard.press("Tab");
  await visibleFocus(page.getByRole("button", { name: "Replay queued changes (0)" }));
  await expect(page.getByRole("region", { name: "Offline access" })).toBeVisible();
  await expect(page.getByRole("region", { name: "Trip messages and suggestions" })).toBeVisible();
  const kind = page.getByLabel("Kind");
  const message = page.getByLabel("Message", { exact: true });
  const send = page.getByRole("button", { name: "Send", exact: true });
  const title = page.getByText("Edit trip title with revision protection", { exact: true });
  await kind.focus();
  await visibleFocus(kind);
  await page.keyboard.press("Tab");
  await visibleFocus(message);
  await page.keyboard.press("Tab");
  await visibleFocus(send);
  await page.keyboard.press("Shift+Tab");
  await visibleFocus(message);
  await page.keyboard.press("Tab");
  await page.keyboard.press("Tab");
  await visibleFocus(title);
  await page.keyboard.press("Enter");
  await expect(page.getByLabel("Trip title")).toBeVisible();
  await page.keyboard.press("Tab");
  await visibleFocus(page.getByLabel("Trip title"));
  await page.keyboard.press("Tab");
  await visibleFocus(page.getByRole("button", { name: "Save title" }));
  const history = page.getByText("Change history and conflicts", { exact: true });
  await page.keyboard.press("Tab");
  await visibleFocus(history);
  await page.keyboard.press("Enter");
  await expect(history.locator("..")).toHaveAttribute("open", "");
  await page.keyboard.press("Tab");
  await visibleFocus(page.getByRole("link", { name: "Back to trips" }));
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
});

test("desktop offline opt-out restores keyboard focus to opt-in", async ({ page }) => {
  await fixture(page);
  await openTrip(page);
  await page.getByRole("button", { name: "Save approved itinerary for offline use" }).focus();
  await page.keyboard.press("Enter");
  const remove = page.getByRole("button", { name: "Remove offline data and queued changes" });
  await visibleFocus(remove);
  await page.keyboard.press("Enter");
  await expectNotice(page, "Offline data and queued changes were removed.");
  await visibleFocus(page.getByRole("button", { name: "Save approved itinerary for offline use" }));
  await expect.poll(() => offlineState(page)).toEqual({ enabled: false, pending: 0, conflict: false });
});

test("desktop opt-in keeps keyboard focus when the follow-up itinerary read fails", async ({ page }) => {
  const state = await fixture(page);
  await openTrip(page);
  state.itineraryReadsLeft = 1;
  await page.getByRole("button", { name: "Save approved itinerary for offline use" }).focus();
  await page.keyboard.press("Enter");
  await expectNotice(page, "Offline storage is unavailable or the itinerary could not be loaded.");
  await visibleFocus(page.getByRole("button", { name: "Remove offline data and queued changes" }));
});

test("desktop messages and suggestions are named and submit from the keyboard", async ({ page }) => {
  const state = await fixture(page);
  state.messages.push(messageView("synthetic-long-desktop-message", "message", "A".repeat(80)));
  await openTrip(page);
  const region = page.getByRole("region", { name: "Trip messages and suggestions" });
  await expect(region.getByRole("listitem").filter({ hasText: existingMessage })).toContainText("message:");
  await expect(region.getByRole("listitem").filter({ hasText: existingSuggestion })).toContainText("suggestion:");
  await expect(region.getByRole("listitem").filter({ hasText: "A".repeat(80) })
    .getByRole("button", { name: `Edit message: ${"A".repeat(60)}…`, exact: true })).toBeVisible();
  for (const [kind, body] of [["message", "Synthetic new desktop message"], ["suggestion", "Synthetic new desktop suggestion"]]) {
    await page.getByLabel("Kind").selectOption(kind);
    await page.getByLabel("Message", { exact: true }).fill(body);
    await page.getByRole("button", { name: "Send", exact: true }).focus();
    await page.keyboard.press("Enter");
    await expect(region.getByRole("listitem").filter({ hasText: body })).toContainText(`${kind}: ${body}`);
    await visibleFocus(page.getByLabel("Message", { exact: true }));
    await expect(page.getByLabel("Message", { exact: true })).toHaveValue("");
  }
  await expectNotice(page, "Shared change saved.");
  expect(state.committed.map(item => [item.message.kind, item.message.body])).toEqual([
    ["message", "Synthetic new desktop message"], ["suggestion", "Synthetic new desktop suggestion"],
  ]);
});

test("desktop message editing focuses the field and restores the specific edit button", async ({ page }) => {
  const state = await fixture(page);
  await openTrip(page);
  const region = page.getByRole("region", { name: "Trip messages and suggestions" });
  const message = region.getByRole("listitem").filter({ hasText: existingMessage });
  const suggestion = region.getByRole("listitem").filter({ hasText: existingSuggestion });
  const input = page.getByLabel("Message", { exact: true });
  const editMessage = message.getByRole("button", { name: "Edit message: Synthetic existing desktop message", exact: true });
  const editSuggestion = suggestion.getByRole("button", { name: "Edit suggestion: Synthetic existing desktop suggestion", exact: true });
  await editSuggestion.focus();
  await page.keyboard.press("Enter");
  await visibleFocus(input);
  await expect(input).toHaveValue(existingSuggestion);
  await input.fill("Synthetic canceled suggestion edit");
  await page.keyboard.press("Tab");
  await visibleFocus(page.getByRole("button", { name: "Save edit" }));
  await page.keyboard.press("Tab");
  await visibleFocus(page.getByRole("button", { name: "Cancel edit" }));
  await page.keyboard.press("Enter");
  await visibleFocus(editSuggestion);
  await expect(input).toHaveValue("");
  await expect(page.getByRole("button", { name: "Save edit" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Cancel edit" })).toHaveCount(0);
  await editMessage.focus();
  await page.keyboard.press("Enter");
  await visibleFocus(input);
  await expect(input).toHaveValue(existingMessage);
  await input.fill("Synthetic saved desktop message edit");
  await page.keyboard.press("Tab");
  await page.keyboard.press("Enter");
  await expectNotice(page, "Shared change saved.");
  const saved = region.getByRole("listitem").filter({ hasText: "Synthetic saved desktop message edit" });
  await visibleFocus(saved.getByRole("button", { name: "Edit message: Synthetic saved desktop message edit", exact: true }));
  await expect(input).toHaveValue("");
  await expect(page.getByRole("button", { name: "Save edit" })).toHaveCount(0);
  expect(state.attempts.filter(item => item.method === "PATCH")).toEqual([{
    path: `/api/v1/trips/${tripId}/messages/synthetic-desktop-message`,
    method: "PATCH",
    body: { body: "Synthetic saved desktop message edit", revision: 1, idempotencyKey: expect.any(String) },
  }]);
});

test("desktop trip revision conflict keeps the winner and accepts an explicit fresh revision", async ({ page }) => {
  const state = await fixture(page);
  await openTrip(page);
  state.revision = 2;
  state.title = "Synthetic winner from another editor";
  await page.getByText("Edit trip title with revision protection", { exact: true }).click();
  await page.getByLabel("Trip title").fill("Synthetic stale desktop title");
  await page.getByRole("button", { name: "Save title" }).click();
  await expectNotice(page, "Conflict: refresh to see the latest revision. No change was overwritten.");
  await expect(page.getByRole("heading", { name: tripTitle })).toBeVisible();
  expect(state.title).toBe("Synthetic winner from another editor");
  expect(state.revision).toBe(2);
  await page.reload();
  await expect(page.getByRole("heading", { name: state.title })).toBeVisible();
  const conflicts = page.getByText("Change history and conflicts", { exact: true });
  await conflicts.click();
  await expect(page.getByText("Conflict: trip.edit, expected 1, current 2")).toBeVisible();
  await page.getByText("Edit trip title with revision protection", { exact: true }).click();
  await expect(page.getByLabel("Trip title")).toHaveValue(state.title);
  await page.getByLabel("Trip title").fill("Synthetic explicit fresh title");
  await page.getByRole("button", { name: "Save title" }).click();
  await expectNotice(page, "Trip title saved.");
  await expect(page.getByRole("heading", { name: "Synthetic explicit fresh title" })).toBeVisible();
  await expect(page.getByText("trip.edit (revision 3)", { exact: false })).toBeVisible();
  expect(state.attempts.filter(item => item.path.endsWith("/collaboration")).map(item => item.body.revision)).toEqual([1, 2]);
  expect(state.revision).toBe(3);
});

test("desktop message revision conflict cannot overwrite and keyboard cancel restores focus flow", async ({ page }) => {
  const state = await fixture(page);
  await openTrip(page);
  const item = page.getByRole("listitem").filter({ hasText: existingMessage });
  await item.getByRole("button", { name: "Edit" }).click();
  await expect(page.getByLabel("Message", { exact: true })).toHaveValue(existingMessage);
  state.messages[0] = { ...state.messages[0], body: "Synthetic message winner", revision: 2 };
  await page.getByLabel("Message", { exact: true }).fill("Synthetic stale message edit");
  await page.getByRole("button", { name: "Save edit" }).click();
  await expectNotice(page, "Conflict: refresh to see the latest revision. No change was overwritten.");
  expect(state.messages[0]).toMatchObject({ body: "Synthetic message winner", revision: 2 });
  const cancel = page.getByRole("button", { name: "Cancel edit" });
  await page.getByRole("button", { name: "Save edit" }).focus();
  await page.keyboard.press("Tab");
  await visibleFocus(cancel);
  await page.keyboard.press("Enter");
  await expect(page.getByRole("button", { name: "Save edit" })).toHaveCount(0);
  await expect(page.getByLabel("Message", { exact: true })).toHaveValue("");
  await page.reload();
  await expect(page.getByText("Synthetic message winner", { exact: false })).toBeVisible();
  await expect(page.getByText("Synthetic stale message edit", { exact: false })).toHaveCount(0);
  expect(state.attempts.filter(item => item.method === "PATCH").map(item => item.body.revision)).toEqual([1]);
});

test("desktop reconnect replays queued messages and suggestions once with the same keys", async ({ page, context }) => {
  const state = await fixture(page);
  await openTrip(page);
  await optIn(page);
  state.network = false;
  await context.setOffline(true);
  const first = "Synthetic queued desktop message";
  const second = "Synthetic queued desktop suggestion";
  await queue(page, "message", first);
  await queue(page, "suggestion", second);
  await expect.poll(() => offlineState(page)).toEqual({ enabled: true, pending: 2, conflict: false });
  const queued = await queueState(page);
  expect(queued.map(item => [item.operation, item.payload.kind, item.payload.body])).toEqual([
    ["message", "message", first], ["message", "suggestion", second],
  ]);
  expect(new Set(queued.map(item => item.key)).size).toBe(2);
  expect(state.committed).toHaveLength(0);
  state.network = true;
  await context.setOffline(false);
  await expect(page.getByText(first, { exact: false })).toHaveCount(1);
  await expect(page.getByText(second, { exact: false })).toHaveCount(1);
  await expect.poll(() => offlineState(page)).toEqual({ enabled: true, pending: 0, conflict: false });
  await page.evaluate(() => window.dispatchEvent(new Event("online")));
  await page.getByRole("button", { name: "Replay queued changes (0)" }).click();
  await expectNotice(page, "No changes were replayed; reconnect and try again.");
  await expect(page.getByText(first, { exact: false })).toHaveCount(1);
  await expect(page.getByText(second, { exact: false })).toHaveCount(1);
  expect(state.committed.map(item => [item.key, item.message.kind, item.message.body])).toEqual(
    queued.map(item => [item.key, item.payload.kind, item.payload.body]),
  );
  for (const mutation of queued) {
    const attempts = state.attempts.filter(item => item.body.body === mutation.payload.body);
    expect(attempts.length).toBeGreaterThanOrEqual(1);
    expect(attempts.every(item => item.body.idempotencyKey === mutation.key)).toBe(true);
  }
  expect(await itineraryState(page)).toEqual({ user, trip: tripId, entries: itinerary });
});

for (const status of [401, 403, 404]) {
  test(`desktop reconnect rejects queued replay after access becomes ${status}`, async ({ page, context }) => {
    const state = await fixture(page);
    await openTrip(page);
    await optIn(page);
    state.network = false;
    await context.setOffline(true);
    const body = "Synthetic queued desktop revoked mutation";
    await queue(page, "message", body);
    const queued = await queueState(page);
    expect(queued).toHaveLength(1);
    expect(queued[0]).toMatchObject({ operation: "message", payload: { kind: "message", body }, conflict: false });
    state.network = true;
    if (status === 403) state.role = "viewer";
    else {
      state.access = status;
      if (status === 401) state.session = 401;
    }
    await context.setOffline(false);
    if (status === 401) {
      await expect(page.getByText("You need to sign in to view this trip.")).toBeVisible();
      await expect(page.getByRole("link", { name: "Sign in with an invitation" })).toBeVisible();
    } else if (status === 404) {
      await expect(page.getByText("This trip is unavailable or could not be found.")).toBeVisible();
    } else {
      await expect(page.getByText("Your trip role: viewer")).toBeVisible();
      await expect(page.getByRole("button", { name: "Send", exact: true })).toHaveCount(0);
    }
    await expect.poll(() => offlineState(page)).toEqual({ enabled: status === 403, pending: 0, conflict: false });
    expect(await queueState(page)).toEqual([]);
    if (status === 403) expect(await itineraryState(page)).toEqual({ user, trip: tripId, entries: itinerary });
    else {
      expect(await itineraryState(page)).toBeNull();
      await expect(page.getByText(itineraryTitle, { exact: false })).toHaveCount(0);
    }
    await expect(page.getByText(body, { exact: false })).toHaveCount(0);
    await expect(page.getByText(existingMessage, { exact: false })).toHaveCount(status === 403 ? 1 : 0);
    expect(state.committed).toHaveLength(0);
    const attempts = state.attempts.filter(item => item.body.body === body);
    expect(attempts.length).toBeGreaterThanOrEqual(1);
    expect(attempts.every(item => item.body.idempotencyKey === queued[0].key)).toBe(true);
    await page.reload();
    if (status === 401) await expect(page.getByText("You need to sign in to view this trip.")).toBeVisible();
    else if (status === 404) await expect(page.getByText("This trip is unavailable or could not be found.")).toBeVisible();
    else await expect(page.getByText("Your trip role: viewer")).toBeVisible();
    expect(state.committed).toHaveLength(0);
    expect(await queueState(page)).toEqual([]);
    expect(state.attempts.filter(item => item.body.body === body)).toHaveLength(attempts.length);
  });
}
