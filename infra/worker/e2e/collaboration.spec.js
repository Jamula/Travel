import { test, expect as baseExpect } from "@playwright/test";

const expect = baseExpect.configure({ timeout: 30_000 });
test.describe.configure({ timeout: 120_000 });

const tripId = "00000000-0000-0000-0000-000000000104";
const user = "synthetic-collaboration-user";
const itineraryTitle = "Synthetic itinerary sentinel";
const sharedMessage = "Synthetic shared message sentinel";
const offlineMessage = "Synthetic offline message sentinel";
const itinerary = [{ title: itineraryTitle, kind: "activity", status: "confirmed", day: "2027-04-02", position: 1 }];
const timestamp = "2027-04-02T12:00:00Z";

const failure = (code, message) => ({ error: { code, message } });
const messageView = (id, body, revision = 1) => ({
  id, tripId, authorId: user, kind: "message", body, revision, createdAt: timestamp, updatedAt: timestamp,
});

async function collaboration(page) {
  const state = {
    network: true, tripUnavailable: false, access: 200, session: 200, revision: 1, archiveAccess: 200,
    messages: [messageView("synthetic-existing-message", sharedMessage)], attempts: [], committed: [], conflict: false, readinessReads: 0, documentReads: 0,
  };
  await page.route("**/appsettings.Development.json", route => route.fulfill({
    json: { Travel: { ApiUrl: new URL("/", route.request().url()).href } },
  }));
  await page.route("**/api/v1/**", async route => {
    const request = route.request();
    const url = new URL(request.url());
    const path = url.pathname;
    const method = request.method();
    const json = (value, status = 200) => route.fulfill({ status, json: value });
    const denied = status => json(failure(status === 401 ? "unauthorized" : status === 403 ? "forbidden" : "not_found",
      status === 401 ? "A valid session is required." : status === 403 ? "The operation is not permitted." : "This trip is unavailable."), status);
    const offline = () => route.abort("internetdisconnected");
    if (path === "/api/v1/auth/session") {
      return state.session === 200
        ? json({ userId: user, sessionId: "synthetic-session", isOwner: false, csrfToken: "synthetic-csrf" })
        : denied(state.session);
    }
    if (path === `/api/v1/trips/${tripId}` && method === "GET") {
      if (state.tripUnavailable) return offline();
      if (state.access !== 200) return denied(state.access);
      return json({ id: tripId, slug: "synthetic-collaboration", title: "Synthetic collaboration trip", revision: state.revision, role: "editor" });
    }
    if (path === `/api/v1/trips/${tripId}/itinerary`) {
      if (state.tripUnavailable) return offline();
      if (state.access !== 200) return denied(state.access);
      return json({ itinerary });
    }
    if (path === `/api/v1/trips/${tripId}/readiness`) {
      state.readinessReads++;
      return !state.network ? offline() : state.access === 200
        ? json({ tripId, entryStatus: "unverified", entryEligibility: "unverified" }) : denied(state.access);
    }
    if (path === `/api/v1/trips/${tripId}/documents`) {
      state.documentReads++;
      return !state.network ? offline() : state.access === 200 ? json({ documents: [] }) : denied(state.access);
    }
    if (path === `/api/v1/trips/${tripId}/memories` || path === `/api/v1/trips/${tripId}/lessons`) {
      if (state.tripUnavailable) return offline();
      if (state.archiveAccess !== 200) return denied(state.archiveAccess);
      if (state.access !== 200) return denied(state.access);
      return path.endsWith("/memories") ? json({ memories: [] }) : json({ lessons: [] });
    }
    if (path === `/api/v1/trips/${tripId}/messages` && method === "GET") {
      if (state.tripUnavailable) return offline();
      if (state.access !== 200) return denied(state.access);
      return json({ messages: state.messages, suggestions: [] });
    }
    if (path === `/api/v1/trips/${tripId}/messages` && method === "POST") {
      const body = request.postDataJSON();
      state.attempts.push({ path, body });
      if (!state.network) return offline();
      if (state.access !== 200) return denied(state.access);
      const prior = state.committed.find(item => item.key === body.idempotencyKey);
      if (prior) return json(prior.message);
      const message = messageView(`synthetic-created-${state.committed.length + 1}`, body.body);
      state.committed.push({ key: body.idempotencyKey, message });
      state.messages = [...state.messages, message];
      return json(message, 201);
    }
    if (path === `/api/v1/trips/${tripId}/collaboration` && method === "PATCH") {
      const body = request.postDataJSON();
      state.attempts.push({ path, body });
      if (!state.network) return offline();
      if (state.access !== 200) return denied(state.access);
      if (state.conflict && body.revision !== state.revision) return json(failure("conflict", "The revision changed. Refresh and explicitly retry with the current revision."), 409);
      state.revision++;
      return json({ id: tripId, slug: "synthetic-collaboration", title: body.title, revision: state.revision, role: "editor" });
    }
    if (path === `/api/v1/trips/${tripId}/history`) return state.access === 200 ? json({ history: [] }) : denied(state.access);
    if (path === `/api/v1/trips/${tripId}/conflicts`) return state.access === 200 ? json({ conflicts: [] }) : denied(state.access);
    return denied(404);
  });
  return state;
}

async function openTrip(page) {
  await page.goto(`/trips/${tripId}`, { waitUntil: "domcontentloaded" });
  await expect(page.getByRole("heading", { name: "Synthetic collaboration trip" })).toBeVisible();
  await expect(page.getByText(sharedMessage, { exact: false })).toBeVisible();
}

async function optIn(page) {
  await page.getByRole("button", { name: "Save approved itinerary for offline use" }).click();
  await expect(page.getByText("Itinerary saved for offline use.")).toBeVisible();
  await expect(page.getByText(itineraryTitle, { exact: false })).toBeVisible();
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: true, pending: 0, conflict: false });
}

async function queueMessage(page) {
  await page.getByLabel("Message", { exact: true }).fill(offlineMessage);
  await page.getByRole("button", { name: "Send", exact: true }).click();
  await expect(page.getByText("Queued while offline; it will replay when connected.")).toBeVisible();
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: true, pending: 1, conflict: false });
}

async function privateContents(page) {
  return page.evaluate(() => new Promise((resolve, reject) => {
    const open = indexedDB.open("travel-private-v1", 1);
    open.onerror = () => reject(open.error);
    open.onsuccess = () => {
      const db = open.result;
      const tx = db.transaction(["state", "itineraries", "queue"], "readonly");
      const stores = {};
      for (const name of ["state", "itineraries", "queue"]) {
        const request = tx.objectStore(name).getAll();
        request.onsuccess = () => { stores[name] = request.result; };
      }
      tx.oncomplete = () => { db.close(); resolve(stores); };
      tx.onerror = () => reject(tx.error);
    };
  }));
}

test("opt-in itinerary and queued messages replay on reconnect without duplicates", async ({ page, context }) => {
  const state = await collaboration(page);
  await openTrip(page);
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: false, pending: 0, conflict: false });
  expect(JSON.stringify(await privateContents(page))).not.toContain(sharedMessage);
  await optIn(page);
  await expect.poll(() => [state.readinessReads, state.documentReads]).toEqual([1, 1]);
  const stored = await page.evaluate(trip => window.Travel.itinerary(trip), tripId);
  expect(stored).toEqual({ user, trip: tripId, entries: itinerary });
  expect(JSON.stringify(await privateContents(page))).not.toContain(sharedMessage);

  state.network = false;
  await context.setOffline(true);
  await queueMessage(page);
  expect([state.readinessReads, state.documentReads]).toEqual([1, 1]);
  const queued = await page.evaluate(({ user, trip }) => window.Travel.queue(user, trip), { user, trip: tripId });
  expect(queued).toHaveLength(1);
  expect(queued[0]).toMatchObject({ key: expect.any(String), operation: "message", payload: { kind: "message", body: offlineMessage }, conflict: false });
  expect(state.committed).toHaveLength(0);
  expect(JSON.stringify(await privateContents(page))).not.toContain(sharedMessage);

  state.network = true;
  await context.setOffline(false);
  await expect(page.getByText(offlineMessage, { exact: false })).toHaveCount(1);
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: true, pending: 0, conflict: false });
  expect(state.committed).toHaveLength(1);
  expect(state.committed[0].key).toBe(queued[0].key);
  expect(state.attempts.filter(item => item.body.body === offlineMessage).map(item => item.body.idempotencyKey)).toEqual([queued[0].key, queued[0].key]);
  expect(JSON.stringify(await privateContents(page))).not.toContain(sharedMessage);
  expect(JSON.stringify(await privateContents(page))).not.toContain(offlineMessage);

  await page.evaluate(() => window.dispatchEvent(new Event("online")));
  await page.getByRole("button", { name: "Replay queued changes (0)" }).click();
  await expect(page.getByText("No changes were replayed; reconnect and try again.")).toBeVisible();
  await expect(page.getByText(offlineMessage, { exact: false })).toHaveCount(1);
  expect(state.attempts.filter(item => item.body.body === offlineMessage)).toHaveLength(2);
  expect(state.committed).toHaveLength(1);
});

test("only an opted-in itinerary is shown when trip data is offline", async ({ page }) => {
  const state = await collaboration(page);
  await openTrip(page);
  await optIn(page);
  state.tripUnavailable = true;
  await page.reload();
  await expect(page.getByText("You are offline. Only your opted-in itinerary is shown; shared messages and protected documents are not cached.")).toBeVisible();
  await expect(page.getByText(itineraryTitle, { exact: false })).toBeVisible();
  await expect(page.getByText(sharedMessage, { exact: false })).toHaveCount(0);
  await expect(page.getByRole("heading", { name: "Trip messages and suggestions" })).toHaveCount(0);
  expect(JSON.stringify(await privateContents(page))).not.toContain(sharedMessage);
});

test("missing archive entries do not clear opted-in itinerary or queued changes", async ({ page, context }) => {
  const state = await collaboration(page);
  await openTrip(page);
  await optIn(page);
  state.archiveAccess = 404;
  await page.reload();
  await expect(page.getByText("Memories and lessons are unavailable for this trip.")).toBeVisible();
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: true, pending: 0, conflict: false });
  state.network = false;
  await context.setOffline(true);
  await queueMessage(page);
  state.network = true;
  await context.setOffline(false);
  await expect(page.getByText(offlineMessage, { exact: false })).toHaveCount(1);
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: true, pending: 0, conflict: false });
  expect(state.committed).toHaveLength(1);
});

test("a queued revision conflict stays explicit and can be discarded without a new edit", async ({ page, context }) => {
  const state = await collaboration(page);
  await openTrip(page);
  await optIn(page);
  state.network = false;
  await context.setOffline(true);
  await page.getByText("Edit trip title with revision protection", { exact: true }).click();
  await page.getByLabel("Trip title").fill("Synthetic conflicting title");
  await page.getByRole("button", { name: "Save title" }).click();
  await expect(page.getByText("Queued while offline; it will replay when connected.")).toBeVisible();
  const queued = await page.evaluate(({ user, trip }) => window.Travel.queue(user, trip), { user, trip: tripId });
  expect(queued).toHaveLength(1);
  expect(queued[0]).toMatchObject({ operation: "trip.edit", payload: { title: "Synthetic conflicting title", revision: 1 }, conflict: false });
  state.network = true;
  state.revision = 2;
  state.conflict = true;
  await context.setOffline(false);
  await expect(page.getByText("A queued edit conflicts. Refresh, discard the queued change and submit a new edit with the latest revision.")).toBeVisible();
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: true, pending: 1, conflict: true });
  expect(state.attempts.filter(item => item.path.endsWith("/collaboration"))).toHaveLength(2);
  expect(state.attempts.filter(item => item.path.endsWith("/collaboration")).map(item => item.body.idempotencyKey)).toEqual([queued[0].key, queued[0].key]);
  await page.getByRole("button", { name: "Discard conflicting queue" }).click();
  await expect(page.getByText("Conflicting changes discarded. Refresh before submitting a new edit.")).toBeVisible();
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: true, pending: 0, conflict: false });
  await page.getByRole("button", { name: "Replay queued changes (0)" }).click();
  expect(state.attempts.filter(item => item.path.endsWith("/collaboration"))).toHaveLength(2);
});

test("a removed member cannot replay or expose cached data on reconnect", async ({ page, context }) => {
  const state = await collaboration(page);
  await openTrip(page);
  await optIn(page);
  state.network = false;
  await context.setOffline(true);
  await queueMessage(page);
  expect(JSON.stringify(await privateContents(page))).toContain(itineraryTitle);
  state.network = true;
  state.access = 404;
  await context.setOffline(false);
  await expect(page.getByText("This trip is unavailable or could not be found.")).toBeVisible();
  await expect(page.getByRole("link", { name: "Back to trips" })).toBeVisible();
  await expect(page.getByText(itineraryTitle, { exact: false })).toHaveCount(0);
  await expect(page.getByText(sharedMessage, { exact: false })).toHaveCount(0);
  await expect(page.getByText(offlineMessage, { exact: false })).toHaveCount(0);
  await expect.poll(() => page.evaluate(async trip => (await window.Travel.itinerary(trip)) ?? null, tripId)).toBeNull();
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: false, pending: 0, conflict: false });
  expect(state.committed).toHaveLength(0);
  expect(state.attempts.filter(item => item.body.body === offlineMessage)).toHaveLength(2);
  expect(state.attempts[0].body.idempotencyKey).toBe(state.attempts[1].body.idempotencyKey);
  expect(JSON.stringify(await privateContents(page))).not.toContain(itineraryTitle);
  expect(JSON.stringify(await privateContents(page))).not.toContain(offlineMessage);
  await page.reload();
  await expect(page.getByText("This trip is unavailable or could not be found.")).toBeVisible();
  await expect(page.getByText(itineraryTitle, { exact: false })).toHaveCount(0);
});

test("revoked session clears queued and cached private data and offers sign-in recovery", async ({ page, context }) => {
  const state = await collaboration(page);
  await openTrip(page);
  await optIn(page);
  state.network = false;
  await context.setOffline(true);
  await queueMessage(page);
  state.network = true;
  state.access = 401;
  state.session = 401;
  await context.setOffline(false);
  await expect(page.getByText("You need to sign in to view this trip.")).toBeVisible();
  await expect(page.getByRole("link", { name: "Sign in with an invitation" })).toBeVisible();
  await expect(page.getByText(itineraryTitle, { exact: false })).toHaveCount(0);
  await expect(page.getByText(sharedMessage, { exact: false })).toHaveCount(0);
  await expect(page.getByText(offlineMessage, { exact: false })).toHaveCount(0);
  await expect.poll(() => privateContents(page)).toEqual({ state: [], itineraries: [], queue: [] });
  expect(state.committed).toHaveLength(0);
  expect(state.attempts.filter(item => item.body.body === offlineMessage)).toHaveLength(2);
});

test("collaboration controls are named, keyboard reachable and fit a mobile viewport", async ({ page }) => {
  await collaboration(page);
  await page.setViewportSize({ width: 375, height: 812 });
  await openTrip(page);
  await optIn(page);
  await expect(page.getByRole("region", { name: "Offline access" })).toBeVisible();
  await expect(page.getByRole("region", { name: "Trip messages and suggestions" })).toBeVisible();
  const kind = page.getByLabel("Kind");
  const message = page.getByLabel("Message", { exact: true });
  const send = page.getByRole("button", { name: "Send", exact: true });
  const title = page.getByText("Edit trip title with revision protection", { exact: true });
  await kind.focus();
  await expect(kind).toBeFocused();
  await page.keyboard.press("Tab");
  await expect(message).toBeFocused();
  await page.keyboard.press("Tab");
  await expect(send).toBeFocused();
  await expect.poll(() => send.evaluate(element => getComputedStyle(element).outlineStyle)).not.toBe("none");
  await page.keyboard.press("Tab");
  await expect(title).toBeFocused();
  await page.keyboard.press("Enter");
  await expect(page.getByLabel("Trip title")).toBeVisible();
  await page.keyboard.press("Tab");
  await expect(page.getByLabel("Trip title")).toBeFocused();
  await page.keyboard.press("Tab");
  await expect(page.getByRole("button", { name: "Save title" })).toBeFocused();
  for (const width of [375, 320]) {
    await page.setViewportSize({ width, height: 812 });
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
    for (const control of [kind, message, send, page.getByLabel("Trip title"), page.getByRole("button", { name: "Save title" })]) {
      const box = await control.boundingBox();
      expect(box.x).toBeGreaterThanOrEqual(0);
      expect(box.x + box.width).toBeLessThanOrEqual(width);
    }
  }
});
