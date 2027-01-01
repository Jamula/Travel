import { test, expect as baseExpect } from "@playwright/test";

const expect = baseExpect.configure({ timeout: 30_000 });
test.describe.configure({ timeout: 120_000 });

const tripId = "00000000-0000-0000-0000-000000000104";
const secondTripId = "00000000-0000-0000-0000-000000000105";
const user = "synthetic-collaboration-user";
const renewedUser = "synthetic-renewed-collaboration-user";
const itineraryTitle = "Synthetic itinerary sentinel";
const secondItineraryTitle = "Synthetic second itinerary";
const secondReadiness = "Synthetic second trip readiness sentinel";
const secondDocument = "Synthetic second trip document sentinel";
const sharedMessage = "Synthetic shared message sentinel";
const offlineMessage = "Synthetic offline message sentinel";
const itinerary = [{ title: itineraryTitle, kind: "activity", status: "confirmed", day: "2027-04-02", position: 1 }];
const secondItinerary = [{ title: secondItineraryTitle, kind: "activity", status: "confirmed", day: "2027-04-02", position: 1 }];
const timestamp = "2027-04-02T12:00:00Z";
const memory = { id: "synthetic-memory", kind: "memory", title: "Synthetic archived memory", body: "Synthetic archived memory body" };
const lesson = { id: "synthetic-lesson", kind: "lesson", title: "Synthetic archived lesson", body: "Synthetic archived lesson body" };

const failure = (code, message) => ({ error: { code, message } });
const messageView = (id, body, revision = 1) => ({
  id, tripId, authorId: user, kind: "message", body, revision, createdAt: timestamp, updatedAt: timestamp,
});

async function collaboration(page) {
  const state = {
    network: true, tripUnavailable: false, access: 200, session: 200, sessionUser: user, revision: 1, archiveAccess: 200,
    archived: false, title: "Synthetic collaboration trip", memories: [], lessons: [], archiveRequests: [], tripRequests: 0, sessionRequests: 0,
    messagesAccess: 200, mutationAccess: 200, messages: [messageView("synthetic-existing-message", sharedMessage)], attempts: [], committed: [], conflict: false, readinessReads: 0, documentReads: 0, sessionAtReplay: 0,
    readinessStatus: 200, documentStatus: 200, readinessEvidence: null, documentEvidence: null, expiryMs: null, expiryAt: null,
    secondAccess: 200, secondTripRequests: 0, secondEditStatus: 200, secondMessages: [], editRequests: [], secondReadinessReads: 0, secondDocumentReads: 0, secondRole: "editor",
    holdMutation: false, mutationStarted: false, mutationReleased: false, releaseMutation: null, pendingMutationStatus: 200,
    itineraryReads: 0, denyItineraryOn: 0, denyItineraryStatus: 200,
    holdSecondTrip: false, secondTripStarted: false, releaseSecondTrip: null,
    holdArchiveKind: null, archiveStarted: false, archiveReleased: false, releaseArchive: null,
    holdArchiveOnce: false, holdRead: null, readStarted: false, readReleased: false, releaseRead: null,
    holdSecondItinerary: false, secondItineraryStarted: false, releaseSecondItinerary: null,
    holdReadStatus: 401, holdSession: false, holdSessionStatus: 401, sessionStarted: false, sessionReleased: false, releaseSession: null,
    holdReplay: false, replayStarted: false, releaseReplay: null, replayStatus: 401,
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
      state.sessionRequests++;
      if (state.holdSession) {
        state.holdSession = false;
        state.sessionStarted = true;
        await new Promise(resolve => { state.releaseSession = resolve; });
        state.sessionReleased = true;
        return state.holdSessionStatus === 200 ? json({ userId: user, sessionId: "synthetic-session", isOwner: false, csrfToken: "synthetic-csrf" }) : denied(state.holdSessionStatus);
      }
      return state.session === 200
        ? json({ userId: state.sessionUser, sessionId: "synthetic-session", isOwner: false, csrfToken: "synthetic-csrf" })
        : denied(state.session);
    }
    if (state.holdRead && (state.holdRead === "parent" ? path === `/api/v1/trips/${tripId}` : path === `/api/v1/trips/${tripId}/${state.holdRead}`) && method === "GET") {
      state.holdRead = null;
      state.readStarted = true;
      await new Promise(resolve => { state.releaseRead = resolve; });
      state.readReleased = true;
      if (state.holdReadStatus === 200) return path.endsWith("/itinerary") ? json({ itinerary })
        : path === `/api/v1/trips/${tripId}` ? json({ id: tripId, slug: "synthetic-collaboration", title: state.title, revision: state.revision, role: "editor" }) : denied(404);
      return denied(state.holdReadStatus);
    }
    if (path.endsWith("/reservation-editor")) return json({ reservations: [], conflicts: [] });
    if (path === "/api/v1/trips/dashboard") return json({ trips: [], upcoming: [], active: [], archived: [], unscheduled: [], past: [] });
    if (path.startsWith(`/api/v1/trips/${secondTripId}`)) {
      if (path === `/api/v1/trips/${secondTripId}` && method === "GET") {
        state.secondTripRequests++;
        if (state.holdSecondTrip) {
          state.secondTripStarted = true;
          await new Promise(resolve => { state.releaseSecondTrip = resolve; });
        }
        if (state.secondAccess !== 200) return denied(state.secondAccess);
        return json({ id: secondTripId, slug: "synthetic-second", title: "Synthetic second trip", revision: 1, role: state.secondRole, archivedAt: timestamp });
      }
      if (path.endsWith("/messages") && method === "POST") {
        const body = request.postDataJSON();
        state.attempts.push({ path, body });
        const message = { ...messageView(`synthetic-second-created`, body.body), tripId: secondTripId };
        state.committed.push({ key: body.idempotencyKey, message });
        return json(message, 201);
      }
      if (path.includes("/messages/") && method === "PATCH") {
        const body = request.postDataJSON();
        state.editRequests.push({ path, body });
        if (state.secondEditStatus !== 200) return denied(state.secondEditStatus);
        return json({ ...messageView(path.split("/").at(-1), body.body, body.revision), tripId: secondTripId });
      }
      if (path.endsWith("/itinerary")) {
        if (state.holdSecondItinerary) {
          state.holdSecondItinerary = false;
          state.secondItineraryStarted = true;
          await new Promise(resolve => { state.releaseSecondItinerary = resolve; });
        }
        return json({ itinerary: secondItinerary });
      }
      if (path.endsWith("/readiness")) {
        state.secondReadinessReads++;
        return json({ tripId: secondTripId, entryRequirement: secondReadiness, entryStatus: "unverified", entryEligibility: "unverified" });
      }
      if (path.endsWith("/documents")) {
        state.secondDocumentReads++;
        return json({ documents: [{ id: "synthetic-second-document", key: "synthetic-second-document", title: secondDocument, status: "unverified" }] });
      }
      if (path.endsWith("/archive/memories")) return json({ memories: [{ ...memory, title: "Second trip memory", body: "Second trip memory body" }] });
      if (path.endsWith("/archive/lessons")) return json({ lessons: [{ ...lesson, title: "Second trip lesson", body: "Second trip lesson body" }] });
      if (path.endsWith("/messages")) return json({ messages: state.secondMessages, suggestions: [] });
      if (path.endsWith("/history")) return json({ history: [] });
      if (path.endsWith("/conflicts")) return json({ conflicts: [] });
      return denied(404);
    }
    if (path === `/api/v1/trips/${tripId}` && method === "GET") {
      state.tripRequests++;
      if (state.tripUnavailable) return offline();
      if (state.access !== 200) return denied(state.access);
      return json({ id: tripId, slug: "synthetic-collaboration", title: state.title, revision: state.revision, role: "editor", archivedAt: state.archived ? timestamp : null });
    }
    if (path === `/api/v1/trips/${tripId}/itinerary`) {
      state.itineraryReads++;
      if (state.tripUnavailable) return offline();
      if (state.access !== 200) return denied(state.access);
      if (state.denyItineraryOn === state.itineraryReads) return denied(state.denyItineraryStatus);
      return json({ itinerary });
    }
    if (path === `/api/v1/trips/${tripId}/readiness`) {
      state.readinessReads++;
      if (!state.network) return offline();
      if (state.access !== 200) return denied(state.access);
      if (state.readinessStatus !== 200) return json(failure("unavailable", "Synthetic readiness unavailable."), state.readinessStatus);
      if (state.expiryMs && !state.expiryAt) state.expiryAt = new Date(Date.now() + state.expiryMs).toISOString();
      return json(state.readinessEvidence ? { ...state.readinessEvidence, sourceExpiresAt: state.expiryAt }
        : { tripId, entryStatus: "unverified", entryEligibility: "unverified" });
    }
    if (path === `/api/v1/trips/${tripId}/documents`) {
      state.documentReads++;
      if (!state.network) return offline();
      if (state.access !== 200) return denied(state.access);
      if (state.documentStatus !== 200) return json(failure("unavailable", "Synthetic documents unavailable."), state.documentStatus);
      if (state.expiryMs && !state.expiryAt) state.expiryAt = new Date(Date.now() + state.expiryMs).toISOString();
      return json({ documents: state.documentEvidence?.map(document => ({ ...document, sourceExpiresAt: state.expiryAt })) ?? [] });
    }
    if ([`/api/v1/trips/${tripId}/memories`, `/api/v1/trips/${tripId}/lessons`,
      `/api/v1/trips/${tripId}/archive/memories`, `/api/v1/trips/${tripId}/archive/lessons`].includes(path)) {
      state.archiveRequests.push(path);
      if (state.holdArchiveKind && path.endsWith("/" + state.holdArchiveKind)) {
        if (state.holdArchiveOnce) state.holdArchiveKind = null;
        state.archiveStarted = true;
        await new Promise(resolve => { state.releaseArchive = resolve; });
        state.archiveReleased = true;
        return denied(401);
      }
      if (state.tripUnavailable) return offline();
      if (state.archiveAccess !== 200) return denied(state.archiveAccess);
      if (state.access !== 200) return denied(state.access);
      if (path.includes("/archive/") && !state.archived) return json(failure("conflict", "This trip is not archived."), 409);
      return path.endsWith("/memories") ? json({ memories: state.memories }) : json({ lessons: state.lessons });
    }
    if (path === `/api/v1/trips/${tripId}/messages` && method === "GET") {
      if (state.tripUnavailable) return offline();
      if (state.access !== 200) return denied(state.access);
      if (state.messagesAccess !== 200) return denied(state.messagesAccess);
      return json({ messages: state.messages, suggestions: [] });
    }
    if (path === `/api/v1/trips/${tripId}/messages` && method === "POST") {
      const body = request.postDataJSON();
      state.attempts.push({ path, body });
      if (state.holdReplay && body.idempotencyKey === (state.holdReplay === true ? "synthetic-replay-key" : state.holdReplay)) {
        state.replayStarted = true;
        await new Promise(resolve => { state.releaseReplay = resolve; });
        return denied(state.replayStatus);
      }
      if (state.holdMutation) {
        state.mutationStarted = true;
        await new Promise(resolve => { state.releaseMutation = resolve; });
        state.mutationReleased = true;
        if (state.pendingMutationStatus === 0) return offline();
        if (state.pendingMutationStatus !== 200) return denied(state.pendingMutationStatus);
      }
      if (!state.network) return offline();
      if (body.body === offlineMessage && !state.sessionAtReplay) state.sessionAtReplay = state.sessionRequests;
      if (state.access !== 200) return denied(state.access);
      if (state.mutationAccess !== 200) return denied(state.mutationAccess);
      const prior = state.committed.find(item => item.key === body.idempotencyKey);
      if (prior) return json(prior.message);
      const message = messageView(`synthetic-created-${state.committed.length + 1}`, body.body);
      state.committed.push({ key: body.idempotencyKey, message });
      state.messages = [...state.messages, message];
      return json(message, 201);
    }
    if (path.startsWith(`/api/v1/trips/${tripId}/messages/`) && method === "PATCH") {
      const body = request.postDataJSON();
      state.editRequests.push({ path, body });
      if (state.mutationAccess !== 200) return denied(state.mutationAccess);
      return denied(404);
    }
    if (path === `/api/v1/trips/${tripId}/collaboration` && method === "PATCH") {
      const body = request.postDataJSON();
      state.attempts.push({ path, body });
      if (state.holdMutation) {
        state.mutationStarted = true;
        await new Promise(resolve => { state.releaseMutation = resolve; });
        state.mutationReleased = true;
        if (state.pendingMutationStatus === 0) return offline();
        if (state.pendingMutationStatus !== 200) return denied(state.pendingMutationStatus);
      }
      if (!state.network) return offline();
      if (state.access !== 200) return denied(state.access);
      if (state.mutationAccess !== 200) return denied(state.mutationAccess);
      if (state.conflict && body.revision !== state.revision) return json(failure("conflict", "The revision changed. Refresh and explicitly retry with the current revision."), 409);
      state.revision++;
      state.title = body.title;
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

async function openArchive(page, state) {
  state.archived = true;
  state.memories = [memory];
  state.lessons = [lesson];
  await openTrip(page);
  await expect(page.getByText(memory.body, { exact: true })).toBeVisible();
  await expect(page.getByText(lesson.body, { exact: true })).toBeVisible();
}

async function sendMessage(page, body) {
  await page.getByLabel("Message", { exact: true }).fill(body);
  await page.getByRole("button", { name: "Send", exact: true }).click();
}

async function navigateTrip(page) {
  await page.evaluate(id => {
    window.syntheticSameDocument = true;
    Blazor.navigateTo(`/trips/${id}`);
  }, secondTripId);
  await expect(page.getByRole("heading", { name: "Synthetic second trip" })).toBeVisible();
  await expect(page.getByText("Second trip memory body", { exact: true })).toBeVisible();
  expect(await page.evaluate(() => window.syntheticSameDocument)).toBe(true);
}

async function navigateList(page) {
  await page.evaluate(() => Blazor.navigateTo("/trips"));
  await expect(page.getByRole("heading", { name: "Your trips" })).toBeVisible();
  await expect(page.getByText("No trips are shared with you yet.")).toBeVisible();
}

async function startMutation(page, action) {
  if (action === "message") await sendMessage(page, "Synthetic pending first trip message");
  else {
    await page.getByText("Edit trip title with revision protection", { exact: true }).click();
    await page.getByLabel("Trip title").fill("Synthetic pending first trip title");
    await page.getByRole("button", { name: "Save title" }).click();
  }
}

async function seedSecondTrip(page, currentUser = user) {
  await page.getByRole("button", { name: "Save approved itinerary for offline use" }).click();
  await expect(page.getByText(secondItineraryTitle, { exact: false })).toBeVisible();
  await page.evaluate(({ user, trip }) => window.Travel.enqueue(user, trip, "second-trip-queued", "message", { kind: "message", body: "Second trip queued" }), { user: currentUser, trip: secondTripId });
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), secondTripId)).toEqual({ enabled: true, pending: 1, conflict: false });
}

async function assertSecondTrip(page, currentUser = user) {
  await expect(page.getByRole("heading", { name: "Synthetic second trip" })).toBeVisible();
  await expect(page.getByText("Second trip memory body", { exact: true })).toBeVisible();
  await expect(page.getByText("Second trip lesson body", { exact: true })).toBeVisible();
  await expect(page.getByText(secondItineraryTitle, { exact: false })).toBeVisible();
  await expect(page.getByText(secondReadiness, { exact: true })).toBeVisible();
  await expect(page.getByText(secondDocument, { exact: true })).toBeVisible();
  await expect(page.getByText("Shared change saved.")).toHaveCount(0);
  await expect(page.getByText("Trip title saved.")).toHaveCount(0);
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), secondTripId)).toEqual({ enabled: true, pending: 1, conflict: false });
  expect(await page.evaluate(({ user, trip }) => window.Travel.queue(user, trip), { user: currentUser, trip: secondTripId })).toHaveLength(1);
  expect(await page.evaluate(trip => window.Travel.itinerary(trip), secondTripId)).toEqual({ user: currentUser, trip: secondTripId, entries: secondItinerary });
}

test("selecting an edit in one trip and navigating to another starts a new message without carrying over the old edit", async ({ page }) => {
  const state = await collaboration(page);
  await openArchive(page, state);
  await page.getByRole("button", { name: "Edit", exact: true }).click();
  await expect(page.getByLabel("Message", { exact: true })).toHaveValue(sharedMessage);
  await navigateTrip(page);
  await seedSecondTrip(page);
  await expect(page.getByLabel("Message", { exact: true })).toHaveValue("");
  await expect(page.getByRole("button", { name: "Send", exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Save edit" })).toHaveCount(0);
  await sendMessage(page, "Synthetic second trip new message");
  await expect(page.getByText("Shared change saved.")).toBeVisible();
  expect(state.editRequests).toHaveLength(0);
  expect(state.attempts.some(item => item.path === `/api/v1/trips/${secondTripId}/messages` && item.body.body === "Synthetic second trip new message")).toBe(true);
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), secondTripId)).toEqual({ enabled: true, pending: 1, conflict: false });
  expect(await page.evaluate(trip => window.Travel.itinerary(trip), secondTripId)).toEqual({ user, trip: secondTripId, entries: secondItinerary });
});

test("a missing message edit preserves the trip and offline data after successful parent revalidation", async ({ page }) => {
  const state = await collaboration(page);
  await openArchive(page, state);
  await optIn(page);
  await page.getByRole("button", { name: "Edit", exact: true }).click();
  const previousTripReads = state.tripRequests;
  await page.getByRole("button", { name: "Save edit" }).click();
  await expect(page.getByText("This message is no longer available. Refresh before editing.")).toBeVisible();
  await expect.poll(() => state.tripRequests).toBe(previousTripReads + 1);
  await expect(page.getByRole("heading", { name: "Synthetic collaboration trip" })).toBeVisible();
  await expect(page.getByText(memory.body, { exact: true })).toBeVisible();
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: true, pending: 0, conflict: false });
  expect(await page.evaluate(trip => window.Travel.itinerary(trip), tripId)).toEqual({ user, trip: tripId, entries: itinerary });
  await expect(page.getByRole("button", { name: "Send", exact: true })).toBeVisible();
  await expect(page.getByLabel("Message", { exact: true })).toHaveValue("");
});

test("a missing message edit in the current trip revalidates that trip without clearing its offline data", async ({ page }) => {
  const state = await collaboration(page);
  state.secondMessages = [{ ...messageView("synthetic-second-message", "Synthetic second trip message"), tripId: secondTripId }];
  state.secondEditStatus = 404;
  await openArchive(page, state);
  await navigateTrip(page);
  await seedSecondTrip(page);
  await page.getByRole("button", { name: "Edit", exact: true }).click();
  const previousTripReads = state.secondTripRequests;
  await page.getByRole("button", { name: "Save edit" }).click();
  await expect(page.getByText("This message is no longer available. Refresh before editing.")).toBeVisible();
  await expect.poll(() => state.secondTripRequests).toBe(previousTripReads + 1);
  expect(state.editRequests[0].path).toBe(`/api/v1/trips/${secondTripId}/messages/synthetic-second-message`);
  await assertSecondTrip(page);
});

test("a message-edit 404 clears the page and offline data when parent revalidation is denied", async ({ page }) => {
  const state = await collaboration(page);
  await openArchive(page, state);
  await optIn(page);
  await page.getByRole("button", { name: "Edit", exact: true }).click();
  state.mutationAccess = 404;
  state.access = 404;
  const previousTripReads = state.tripRequests;
  await page.getByRole("button", { name: "Save edit" }).click();
  await expect(page.getByText("This trip is unavailable or could not be found.")).toBeVisible();
  await expect.poll(() => state.tripRequests).toBe(previousTripReads + 1);
  await expect(page.getByText(memory.body, { exact: true })).toHaveCount(0);
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: false, pending: 0, conflict: false });
  expect(await page.evaluate(async trip => (await window.Travel.itinerary(trip)) ?? null, tripId)).toBeNull();
});

for (const status of [401, 404]) {
  for (const phase of ["initial opt-in", "subsequent itinerary reread"]) {
    test(`loaded archive entries clear when ${phase} returns ${status}`, async ({ page }) => {
      const state = await collaboration(page);
      await openArchive(page, state);
      state.denyItineraryOn = state.itineraryReads + (phase === "initial opt-in" ? 1 : 2);
      state.denyItineraryStatus = status;
      if (status === 401) state.session = 401;
      await page.getByRole("button", { name: "Save approved itinerary for offline use" }).click();
      await expect(page.getByText(status === 401 ? "You need to sign in to view this trip." : "This trip is unavailable or could not be found.")).toBeVisible();
      await expect.poll(() => state.itineraryReads).toBe(state.denyItineraryOn);
      await expect(page.getByText(memory.body, { exact: true })).toHaveCount(0);
      await expect(page.getByText(lesson.body, { exact: true })).toHaveCount(0);
      await expect(page.getByRole("heading", { name: "Memories and lessons" })).toHaveCount(0);
      await expect(page.getByText("Offline storage is unavailable or the itinerary could not be loaded.")).toHaveCount(0);
      expect(await page.evaluate(async trip => (await window.Travel.itinerary(trip)) ?? null, tripId)).toBeNull();
      await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: false, pending: 0, conflict: false });
      if (status === 401) expect(await privateContents(page)).toEqual({ state: [], itineraries: [], queue: [] });
    });
  }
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
  const sessionsBeforeReconnect = state.sessionRequests;
  await context.setOffline(false);
  await expect(page.getByText(offlineMessage, { exact: false })).toHaveCount(1);
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: true, pending: 0, conflict: false });
  expect(state.sessionAtReplay).toBeGreaterThan(sessionsBeforeReconnect);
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

for (const action of ["message", "title"]) {
  for (const status of [404, 200]) {
    test(`a pending ${action} ${status} from the previous trip cannot change the next trip`, async ({ page }) => {
      const state = await collaboration(page);
      await openArchive(page, state);
      await optIn(page);
      await page.evaluate(({ user, trip }) => window.Travel.enqueue(user, trip, "first-trip-queued", "message", { kind: "message", body: "First trip queued" }), { user, trip: tripId });
      state.holdMutation = true;
      state.pendingMutationStatus = status;
      await startMutation(page, action);
      await expect.poll(() => state.mutationStarted).toBe(true);
      await navigateTrip(page);
      await seedSecondTrip(page);
      const response = page.waitForResponse(item => item.url().endsWith(action === "message" ? "/messages" : "/collaboration") &&
        item.request().method() === (action === "message" ? "POST" : "PATCH"));
      state.releaseMutation();
      await response;
      await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
      await expect.poll(() => state.mutationReleased).toBe(true);
      if (status === 404) {
        await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: false, pending: 0, conflict: false });
        expect(await page.evaluate(async trip => (await window.Travel.itinerary(trip)) ?? null, tripId)).toBeNull();
      }
      else {
        await expect.poll(() => state.committed.length + (state.title === "Synthetic pending first trip title" ? 1 : 0)).toBe(1);
        await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: true, pending: 1, conflict: false });
      }
      await assertSecondTrip(page);
    });
  }
  for (const currentSession of [401, 200, 503]) {
    test(`a delayed ${action} 401 revalidates the current session (${currentSession}) after navigation`, async ({ page }) => {
      const state = await collaboration(page);
      await openArchive(page, state);
      await optIn(page);
      state.holdMutation = true;
      state.pendingMutationStatus = 401;
      await startMutation(page, action);
      await expect.poll(() => state.mutationStarted).toBe(true);
      if (currentSession === 200) state.sessionUser = renewedUser;
      await navigateTrip(page);
      const currentUser = currentSession === 200 ? renewedUser : user;
      await seedSecondTrip(page, currentUser);
      const previousSessions = state.sessionRequests;
      state.session = currentSession;
      state.releaseMutation();
      await expect.poll(() => state.sessionRequests).toBeGreaterThan(previousSessions);
      if (currentSession === 401) {
        await expect(page.getByText("You need to sign in to view this trip.")).toBeVisible();
        await expect(page.getByText("Second trip memory body", { exact: true })).toHaveCount(0);
        await expect(page.getByText("Second trip lesson body", { exact: true })).toHaveCount(0);
        expect(await privateContents(page)).toEqual({ state: [], itineraries: [], queue: [] });
        await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), secondTripId)).toEqual({ enabled: false, pending: 0, conflict: false });
      } else {
        await assertSecondTrip(page, currentUser);
        await expect(page.getByText("You need to sign in to view this trip.")).toHaveCount(0);
      }
    });
  }
  test(`a delayed ${action} 401 after leaving for the trip list preserves a renewed session in B`, async ({ page }) => {
    const state = await collaboration(page);
    await openArchive(page, state);
    await optIn(page);
    state.holdMutation = true;
    state.pendingMutationStatus = 401;
    await startMutation(page, action);
    await expect.poll(() => state.mutationStarted).toBe(true);
    await navigateList(page);
    state.sessionUser = renewedUser;
    await navigateTrip(page);
    await seedSecondTrip(page, renewedUser);
    const previousSessions = state.sessionRequests;
    state.releaseMutation();
    await expect.poll(() => state.sessionRequests).toBeGreaterThan(previousSessions);
    await assertSecondTrip(page, renewedUser);
    await sendMessage(page, "Synthetic B message after disposed A");
    await expect(page.getByText("Shared change saved.")).toBeVisible();
    expect(state.sessionRequests).toBe(previousSessions + 1);
  });
}

test("a disposed trip's delayed 401 clears B when the current session is still unauthorized", async ({ page }) => {
  const state = await collaboration(page);
  await openArchive(page, state);
  await optIn(page);
  state.holdMutation = true;
  state.pendingMutationStatus = 401;
  await startMutation(page, "message");
  await expect.poll(() => state.mutationStarted).toBe(true);
  await navigateList(page);
  await navigateTrip(page);
  await seedSecondTrip(page);
  state.session = 401;
  state.releaseMutation();
  await expect(page.getByText("You need to sign in to view this trip.")).toBeVisible();
  await expect(page.getByText("Second trip memory body", { exact: true })).toHaveCount(0);
  expect(await privateContents(page)).toEqual({ state: [], itineraries: [], queue: [] });
});

for (const kind of ["memories", "lessons"]) {
  test(`a delayed archive ${kind} 401 preserves a renewed B session and CSRF token`, async ({ page }) => {
    const state = await collaboration(page);
    await openArchive(page, state);
    state.holdArchiveKind = kind;
    await sendMessage(page, "Synthetic refresh for delayed archive");
    await expect.poll(() => state.archiveStarted).toBe(true);
    state.sessionUser = renewedUser;
    await navigateTrip(page);
    await seedSecondTrip(page, renewedUser);
    const previousSessions = state.sessionRequests;
    state.releaseArchive();
    await expect.poll(() => state.archiveReleased).toBe(true);
    await expect.poll(() => state.sessionRequests).toBeGreaterThan(previousSessions);
    await assertSecondTrip(page, renewedUser);
    await sendMessage(page, "Synthetic B message after stale archive");
    await expect(page.getByText("Shared change saved.")).toBeVisible();
    expect(state.sessionRequests).toBe(previousSessions + 1);
  });
}

test("a stale 401 while B's parent trip request is pending ends loading and shows sign-in recovery", async ({ page }) => {
  const state = await collaboration(page);
  await openArchive(page, state);
  state.holdMutation = true;
  state.pendingMutationStatus = 401;
  await startMutation(page, "message");
  await expect.poll(() => state.mutationStarted).toBe(true);
  state.holdSecondTrip = true;
  await page.evaluate(id => Blazor.navigateTo(`/trips/${id}`), secondTripId);
  await expect.poll(() => state.secondTripStarted).toBe(true);
  await expect(page.getByText("Loading trip…", { exact: true })).toBeVisible();
  state.session = 401;
  state.releaseMutation();
  await expect(page.getByText("You need to sign in to view this trip.")).toBeVisible();
  await expect(page.getByText("Loading trip…", { exact: true })).toHaveCount(0);
  state.releaseSecondTrip();
  await expect(page.getByRole("link", { name: "Sign in with an invitation" })).toBeVisible();
  await expect(page.getByText("Loading trip…", { exact: true })).toHaveCount(0);
});

for (const read of ["messages", "itinerary", "history", "conflicts", "parent"]) {
  test(`a stale A ${read} 401 preserves B's renewed session and private data`, async ({ page }) => {
    const state = await collaboration(page);
    await openArchive(page, state);
    if (read === "parent") state.archiveAccess = 404;
    state.holdRead = read;
    await sendMessage(page, "Synthetic refresh for stale read");
    await expect.poll(() => state.readStarted).toBe(true);
    state.sessionUser = renewedUser;
    await navigateTrip(page);
    await seedSecondTrip(page, renewedUser);
    const previousSessions = state.sessionRequests;
    state.releaseRead();
    await expect.poll(() => state.readReleased).toBe(true);
    await expect.poll(() => state.sessionRequests).toBeGreaterThan(previousSessions);
    await assertSecondTrip(page, renewedUser);
    await sendMessage(page, "Synthetic B message after stale read");
    await expect(page.getByText("Shared change saved.")).toBeVisible();
  });
}

for (const read of ["history", "conflicts"]) {
  test(`a stale A ${read} 401 clears B's private data when B's session is revoked`, async ({ page }) => {
    const state = await collaboration(page);
    await openArchive(page, state);
    await optIn(page);
    state.holdRead = read;
    await sendMessage(page, "Synthetic refresh for revoked stale read");
    await expect.poll(() => state.readStarted).toBe(true);
    await navigateTrip(page);
    await seedSecondTrip(page);
    await assertSecondTrip(page);
    expect(state.secondReadinessReads).toBeGreaterThan(0);
    expect(state.secondDocumentReads).toBeGreaterThan(0);
    const previousSessions = state.sessionRequests;
    state.session = 401;
    state.releaseRead();
    await expect.poll(() => state.readReleased).toBe(true);
    await expect.poll(() => state.sessionRequests).toBeGreaterThan(previousSessions);
    await expect(page.getByText("You need to sign in to view this trip.")).toBeVisible();
    await expect(page.getByRole("link", { name: "Sign in with an invitation" })).toBeVisible();
    await expect(page.getByText("Second trip memory body", { exact: true })).toHaveCount(0);
    await expect(page.getByText("Second trip lesson body", { exact: true })).toHaveCount(0);
    await expect(page.getByText(secondItineraryTitle, { exact: false })).toHaveCount(0);
    await expect(page.getByText(secondReadiness, { exact: true })).toHaveCount(0);
    await expect(page.getByText(secondDocument, { exact: true })).toHaveCount(0);
    await expect.poll(() => privateContents(page)).toEqual({ state: [], itineraries: [], queue: [] });
    await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), secondTripId)).toEqual({ enabled: false, pending: 0, conflict: false });
    expect(await page.evaluate(async trip => (await window.Travel.itinerary(trip)) ?? null, secondTripId)).toBeNull();
    expect(await page.evaluate(({ user, trip }) => window.Travel.queue(user, trip), { user, trip: secondTripId })).toEqual([]);
  });
}

test("a disposed A 401 invalidates B's pending opt-in write across component lifetimes", async ({ page }) => {
  const state = await collaboration(page);
  await openArchive(page, state);
  state.holdMutation = true;
  state.pendingMutationStatus = 401;
  await startMutation(page, "message");
  await expect.poll(() => state.mutationStarted).toBe(true);
  await navigateList(page);
  await navigateTrip(page);
  state.holdSecondItinerary = true;
  await page.getByRole("button", { name: "Save approved itinerary for offline use" }).click();
  await expect.poll(() => state.secondItineraryStarted).toBe(true);
  state.session = 401;
  state.releaseMutation();
  await expect(page.getByText("You need to sign in to view this trip.")).toBeVisible();
  state.releaseSecondItinerary();
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), secondTripId)).toEqual({ enabled: false, pending: 0, conflict: false });
  expect(await page.evaluate(async trip => (await window.Travel.itinerary(trip)) ?? null, secondTripId)).toBeNull();
  expect(await privateContents(page)).toEqual({ state: [], itineraries: [], queue: [] });
});

for (const currentSession of [200, 401]) {
  test(`an older archive 401 on the same route ${currentSession === 200 ? "revalidates the session without clearing a newer refresh" : "clears newer entries and private data when the session is revoked"} (${currentSession})`, async ({ page }) => {
    const state = await collaboration(page);
    await openArchive(page, state);
    await optIn(page);
    state.holdArchiveKind = "memories";
    state.holdArchiveOnce = true;
    await sendMessage(page, "Synthetic first refresh");
    await expect.poll(() => state.archiveStarted).toBe(true);
    state.memories = [{ ...memory, title: "Newer memory", body: "Newer memory body" }];
    state.lessons = [{ ...lesson, title: "Newer lesson", body: "Newer lesson body" }];
    await page.evaluate(() => window.dispatchEvent(new Event("online")));
    await expect(page.getByText("Newer memory body", { exact: true })).toBeVisible();
    await expect(page.getByText("Newer lesson body", { exact: true })).toBeVisible();
    if (currentSession === 401) {
      await page.evaluate(({ user, trip }) => window.Travel.enqueue(user, trip, "newer-refresh-queued", "message", { kind: "message", body: "Newer refresh queued" }), { user, trip: tripId });
      await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: true, pending: 1, conflict: false });
    }
    const previousSessions = state.sessionRequests;
    state.session = currentSession;
    state.releaseArchive();
    await expect.poll(() => state.archiveReleased).toBe(true);
    await expect.poll(() => state.sessionRequests).toBeGreaterThan(previousSessions);
    if (currentSession === 401) {
      await expect(page.getByText("You need to sign in to view this trip.")).toBeVisible();
      await expect(page.getByRole("link", { name: "Sign in with an invitation" })).toBeVisible();
      await expect(page.getByText("Newer memory body", { exact: true })).toHaveCount(0);
      await expect(page.getByText("Newer lesson body", { exact: true })).toHaveCount(0);
      await expect(page.getByText(itineraryTitle, { exact: false })).toHaveCount(0);
      await expect.poll(() => privateContents(page)).toEqual({ state: [], itineraries: [], queue: [] });
      await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: false, pending: 0, conflict: false });
      expect(await page.evaluate(async trip => (await window.Travel.itinerary(trip)) ?? null, tripId)).toBeNull();
    } else {
      await expect(page.getByText("Newer memory body", { exact: true })).toBeVisible();
      await expect(page.getByText("Newer lesson body", { exact: true })).toBeVisible();
      await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: true, pending: 0, conflict: false });
      expect(await page.evaluate(trip => window.Travel.itinerary(trip), tripId)).toEqual({ user, trip: tripId, entries: itinerary });
    }
  });
}

test("an account switch during stale A 401 invalidates B private state and revalidates B access", async ({ page }) => {
  const state = await collaboration(page);
  await openArchive(page, state);
  state.holdMutation = true;
  state.pendingMutationStatus = 401;
  await startMutation(page, "message");
  await expect.poll(() => state.mutationStarted).toBe(true);
  await navigateTrip(page);
  await seedSecondTrip(page);
  state.sessionUser = renewedUser;
  state.secondAccess = 404;
  const previousTripReads = state.secondTripRequests;
  state.releaseMutation();
  await expect.poll(() => state.secondTripRequests).toBeGreaterThan(previousTripReads);
  await expect(page.getByText("This trip is unavailable or could not be found.")).toBeVisible();
  await expect(page.getByText("Second trip memory body", { exact: true })).toHaveCount(0);
  await expect(page.getByText("Second trip lesson body", { exact: true })).toHaveCount(0);
  expect(await page.evaluate(async trip => (await window.Travel.itinerary(trip)) ?? null, secondTripId)).toBeNull();
});

for (const phase of ["session", "parent", "opt-in"]) {
  test(`a stale ${phase} 401 revalidates the current session before hiding A's private state`, async ({ page }) => {
    const state = await collaboration(page);
    await openArchive(page, state);
    if (phase === "session") {
      state.holdSession = true;
      await page.evaluate(() => window.dispatchEvent(new Event("online")));
      await expect.poll(() => state.sessionStarted).toBe(true);
    } else if (phase === "parent") {
      state.holdRead = "parent";
      await page.evaluate(() => window.dispatchEvent(new Event("online")));
      await expect.poll(() => state.readStarted).toBe(true);
    } else {
      state.holdRead = "itinerary";
      await page.getByRole("button", { name: "Save approved itinerary for offline use" }).click();
      await expect.poll(() => state.readStarted).toBe(true);
    }
    state.sessionUser = renewedUser;
    await navigateTrip(page);
    await seedSecondTrip(page, renewedUser);
    const previousSessions = state.sessionRequests;
    if (phase === "session") state.releaseSession(); else state.releaseRead();
    await expect.poll(() => state.sessionRequests).toBeGreaterThan(previousSessions);
    await assertSecondTrip(page, renewedUser);
  });
}

for (const read of ["history", "itinerary"]) {
  test(`a stale ${read} 404 from an older same-route refresh preserves newer offline data`, async ({ page }) => {
    const state = await collaboration(page);
    await openArchive(page, state);
    await optIn(page);
    state.holdRead = read;
    state.holdReadStatus = 404;
    await sendMessage(page, "Synthetic older refresh");
    await expect.poll(() => state.readStarted).toBe(true);
    await page.evaluate(() => window.dispatchEvent(new Event("online")));
    await expect(page.getByText(memory.body, { exact: true })).toBeVisible();
    const previousReads = state.tripRequests;
    state.releaseRead();
    await expect.poll(() => state.readReleased).toBe(true);
    await expect.poll(() => state.tripRequests).toBeGreaterThan(previousReads);
    await expect(page.getByText(memory.body, { exact: true })).toBeVisible();
    await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: true, pending: 0, conflict: false });
    expect(await page.evaluate(trip => window.Travel.itinerary(trip), tripId)).toEqual({ user, trip: tripId, entries: itinerary });
  });
}

test("an account transition rejects A's pending opt-in before storage switches to B", async ({ page }) => {
  const state = await collaboration(page);
  await openArchive(page, state);
  state.holdRead = "itinerary";
  state.holdReadStatus = 200;
  await page.getByRole("button", { name: "Save approved itinerary for offline use" }).click();
  await expect.poll(() => state.readStarted).toBe(true);
  state.sessionUser = renewedUser;
  await page.evaluate(() => window.dispatchEvent(new Event("online")));
  await expect.poll(() => state.sessionRequests).toBeGreaterThan(1);
  state.releaseRead();
  await expect.poll(() => state.readReleased).toBe(true);
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: false, pending: 0, conflict: false });
  expect(await page.evaluate(async trip => (await window.Travel.itinerary(trip)) ?? null, tripId)).toBeNull();
  expect(await page.evaluate(() => window.Travel.offlineState("synthetic"))).toEqual({ enabled: false, pending: 0, conflict: false });
});

test("a newer unauthorized session fences an older successful session response", async ({ page }) => {
  const state = await collaboration(page);
  await openArchive(page, state);
  await optIn(page);
  state.holdSession = true;
  state.holdSessionStatus = 200;
  await page.evaluate(() => window.dispatchEvent(new Event("online")));
  await expect.poll(() => state.sessionStarted).toBe(true);
  state.session = 401;
  await page.evaluate(() => window.dispatchEvent(new Event("online")));
  await expect.poll(() => state.sessionRequests).toBeGreaterThan(2);
  state.releaseSession();
  await expect(page.getByText("You need to sign in to view this trip.")).toBeVisible();
  expect(await privateContents(page)).toEqual({ state: [], itineraries: [], queue: [] });
});

test("a stale A parent 404 cleans A offline data without clearing B", async ({ page }) => {
  const state = await collaboration(page);
  await openArchive(page, state);
  await optIn(page);
  state.holdRead = "parent";
  state.holdReadStatus = 404;
  await page.evaluate(() => window.dispatchEvent(new Event("online")));
  await expect.poll(() => state.readStarted).toBe(true);
  await navigateTrip(page);
  await seedSecondTrip(page);
  state.releaseRead();
  await expect.poll(() => state.readReleased).toBe(true);
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: false, pending: 0, conflict: false });
  await assertSecondTrip(page);
});

test("an older parent probe 404 cannot clear a newer same-route refresh", async ({ page }) => {
  const state = await collaboration(page);
  await openArchive(page, state);
  await optIn(page);
  state.archiveAccess = 404;
  state.holdRead = "parent";
  state.holdReadStatus = 404;
  await sendMessage(page, "Synthetic older parent probe");
  await expect.poll(() => state.readStarted).toBe(true);
  state.archiveAccess = 200;
  const sessionsBeforeRefresh = state.sessionRequests;
  await page.evaluate(() => window.dispatchEvent(new Event("online")));
  await expect(page.getByText(memory.body, { exact: true })).toBeVisible();
  await expect.poll(() => state.sessionRequests).toBeGreaterThan(sessionsBeforeRefresh);
  state.releaseRead();
  await expect.poll(() => state.readReleased).toBe(true);
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: true, pending: 0, conflict: false });
  await expect(page.getByText(memory.body, { exact: true })).toBeVisible();
});

test("a pending replay 401 after navigation preserves B's renewed session and CSRF", async ({ page }) => {
  const state = await collaboration(page);
  await openArchive(page, state);
  await optIn(page);
  await page.evaluate(({ user, trip }) => window.Travel.enqueue(user, trip, "synthetic-replay-key", "message", { kind: "message", body: "Synthetic replay" }), { user, trip: tripId });
  await page.reload();
  await expect(page.getByRole("button", { name: "Replay queued changes (1)" })).toBeVisible();
  state.holdReplay = true;
  await page.getByRole("button", { name: "Replay queued changes (1)" }).click();
  await expect.poll(() => state.replayStarted).toBe(true);
  state.sessionUser = renewedUser;
  await navigateTrip(page);
  await seedSecondTrip(page, renewedUser);
  const previousSessions = state.sessionRequests;
  state.releaseReplay();
  await expect.poll(() => state.sessionRequests).toBeGreaterThan(previousSessions);
  await assertSecondTrip(page, renewedUser);
  await sendMessage(page, "Synthetic B after replay denial");
  await expect(page.getByText("Shared change saved.")).toBeVisible();
});

test("navigation during an asynchronous denied cleanup cannot clear the next trip", async ({ page }) => {
  const state = await collaboration(page);
  await openArchive(page, state);
  await optIn(page);
  await page.evaluate(trip => {
    const original = window.Travel.forgetTrip;
    window.Travel.forgetTrip = async id => {
      if (id === trip) {
        window.syntheticCleanupStarted = true;
        await new Promise(resolve => { window.syntheticReleaseCleanup = resolve; });
      }
      return original.call(window.Travel, id);
    };
  }, tripId);
  state.mutationAccess = 404;
  await sendMessage(page, "Synthetic first trip denial");
  await expect.poll(() => page.evaluate(() => window.syntheticCleanupStarted)).toBe(true);
  await page.evaluate(id => Blazor.navigateTo(`/trips/${id}`), secondTripId);
  await expect(page.getByText("Loading trip…", { exact: true })).toBeVisible();
  await page.evaluate(() => window.syntheticReleaseCleanup());
  await expect(page.getByRole("heading", { name: "Synthetic second trip" })).toBeVisible();
  await expect(page.getByText("Second trip memory body", { exact: true })).toBeVisible();
  await seedSecondTrip(page);
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: false, pending: 0, conflict: false });
  await assertSecondTrip(page);
});

test("navigation while an opt-in offline-state lookup is pending cannot apply the previous trip state", async ({ page }) => {
  const state = await collaboration(page);
  await openArchive(page, state);
  await page.evaluate(trip => {
    const original = window.Travel.queue;
    window.Travel.queue = async (user, id) => {
      if (id === trip && window.Travel.offlineState) {
        window.syntheticOfflineStarted = true;
        await new Promise(resolve => { window.syntheticReleaseOffline = resolve; });
      }
      return original.call(window.Travel, user, id);
    };
  }, tripId);
  await page.getByRole("button", { name: "Save approved itinerary for offline use" }).click();
  await expect.poll(() => page.evaluate(() => window.syntheticOfflineStarted)).toBe(true);
  await navigateTrip(page);
  await page.evaluate(() => window.syntheticReleaseOffline());
  await expect(page.getByRole("button", { name: "Save approved itinerary for offline use" })).toBeVisible();
  await expect(page.getByText("Itinerary saved for offline use.")).toHaveCount(0);
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), secondTripId)).toEqual({ enabled: false, pending: 0, conflict: false });
  await expect(page.getByText("Second trip memory body", { exact: true })).toBeVisible();
});

for (const action of ["message", "title"]) {
  test(`opting out while a ${action} request is pending prevents a later network failure from re-enqueueing`, async ({ page }) => {
    const state = await collaboration(page);
    await openArchive(page, state);
    await optIn(page);
    await page.evaluate(({ user, trip }) => window.Travel.enqueue(user, trip, "first-trip-queued", "message", { kind: "message", body: "First trip queued" }), { user, trip: tripId });
    state.holdMutation = true;
    state.pendingMutationStatus = 0;
    await startMutation(page, action);
    await expect.poll(() => state.mutationStarted).toBe(true);
    await page.getByRole("button", { name: "Remove offline data and queued changes" }).click();
    await expect(page.getByText("Offline data and queued changes were removed.")).toBeVisible();
    await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: false, pending: 0, conflict: false });
    const failure = page.waitForEvent("requestfailed", request => request.url().endsWith(action === "message" ? "/messages" : "/collaboration") &&
      request.method() === (action === "message" ? "POST" : "PATCH"));
    state.releaseMutation();
    await failure;
    await expect(page.getByText("Offline data was removed; this change was not queued.")).toBeVisible();
    await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: false, pending: 0, conflict: false });
    expect(await page.evaluate(({ user, trip }) => window.Travel.queue(user, trip), { user, trip: tripId })).toHaveLength(0);
    expect(await page.evaluate(async trip => (await window.Travel.itinerary(trip)) ?? null, tripId)).toBeNull();
    await page.evaluate(() => window.dispatchEvent(new Event("online")));
    await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: false, pending: 0, conflict: false });
    expect(state.attempts).toHaveLength(1);
  });
}

for (const status of [401, 404]) {
  test(`loaded archive state clears when a later collaboration read returns ${status}`, async ({ page }) => {
    const state = await collaboration(page);
    await openArchive(page, state);
    state.messagesAccess = status;
    if (status === 401) state.session = status;
    await sendMessage(page, "Synthetic refresh after revocation");
    await expect(page.getByText(status === 401 ? "You need to sign in to view this trip." : "This trip is unavailable or could not be found.")).toBeVisible();
    await expect(page.getByText(memory.body, { exact: true })).toHaveCount(0);
    await expect(page.getByText(lesson.body, { exact: true })).toHaveCount(0);
    await expect(page.getByRole("heading", { name: "Memories and lessons" })).toHaveCount(0);
  });

  test(`loaded archive state clears when a later collaboration mutation returns ${status}`, async ({ page }) => {
    const state = await collaboration(page);
    await openArchive(page, state);
    state.mutationAccess = status;
    if (status === 401) state.session = status;
    await sendMessage(page, "Synthetic denied mutation");
    await expect(page.getByText(status === 401 ? "You need to sign in to view this trip." : "This trip is unavailable or could not be found.")).toBeVisible();
    await expect(page.getByText(memory.body, { exact: true })).toHaveCount(0);
    await expect(page.getByText(lesson.body, { exact: true })).toHaveCount(0);
    await expect(page.getByRole("heading", { name: "Memories and lessons" })).toHaveCount(0);
  });

  test(`populated archive clears when replay returns ${status} and revalidates the parent`, async ({ page }) => {
    const state = await collaboration(page);
    await openArchive(page, state);
    await optIn(page);
    await page.evaluate(({ user, trip, body }) => window.Travel.enqueue(user, trip, "synthetic-replay-key", "message", { kind: "message", body }), { user, trip: tripId, body: offlineMessage });
    await page.reload();
    await expect(page.getByText(memory.body, { exact: true })).toBeVisible();
    await expect(page.getByRole("button", { name: "Replay queued changes (1)" })).toBeVisible();
    const previousTripReads = state.tripRequests;
    const previousSessionReads = state.sessionRequests;
    state.access = status;
    if (status === 401) state.session = status;
    await page.getByRole("button", { name: "Replay queued changes (1)" }).click();
    await expect(page.getByText(status === 401 ? "You need to sign in to view this trip." : "This trip is unavailable or could not be found.")).toBeVisible();
    await expect(page.getByText(memory.body, { exact: true })).toHaveCount(0);
    await expect(page.getByText(lesson.body, { exact: true })).toHaveCount(0);
    if (status === 401) await expect.poll(() => state.sessionRequests).toBeGreaterThan(previousSessionReads);
    else await expect.poll(() => state.tripRequests).toBeGreaterThan(previousTripReads);
    await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: false, pending: 0, conflict: false });
  });
}

test("editing an archived title preserves the archive and its member entry routes", async ({ page }) => {
  const state = await collaboration(page);
  await openArchive(page, state);
  await page.getByText("Edit trip title with revision protection", { exact: true }).click();
  await page.getByLabel("Trip title").fill("Synthetic renamed archived trip");
  await page.getByRole("button", { name: "Save title" }).click();
  await expect(page.getByRole("heading", { name: "Synthetic renamed archived trip" })).toBeVisible();
  await expect(page.getByText("This trip is archived. Its memories and lessons remain available to trip members.")).toBeVisible();
  await expect(page.getByText(memory.body, { exact: true })).toBeVisible();
  await expect(page.getByText(lesson.body, { exact: true })).toBeVisible();
  await expect.poll(() => state.archiveRequests).toEqual([
    `/api/v1/trips/${tripId}/archive/memories`, `/api/v1/trips/${tripId}/archive/lessons`,
    `/api/v1/trips/${tripId}/archive/memories`, `/api/v1/trips/${tripId}/archive/lessons`,
  ]);
});

test("restored archive conflict re-fetches the trip and retries active entries only once", async ({ page }) => {
  const state = await collaboration(page);
  await openArchive(page, state);
  const previousTripReads = state.tripRequests;
  state.archived = false;
  await sendMessage(page, "Synthetic refresh after restore");
  await expect(page.getByText(memory.body, { exact: true })).toBeVisible();
  await expect(page.getByText(lesson.body, { exact: true })).toBeVisible();
  await expect(page.getByText("This trip is archived. Its memories and lessons remain available to trip members.")).toHaveCount(0);
  await expect.poll(() => state.tripRequests).toBe(previousTripReads + 1);
  await expect.poll(() => state.archiveRequests).toEqual([
    `/api/v1/trips/${tripId}/archive/memories`, `/api/v1/trips/${tripId}/archive/lessons`,
    `/api/v1/trips/${tripId}/archive/memories`, `/api/v1/trips/${tripId}/archive/lessons`,
    `/api/v1/trips/${tripId}/memories`, `/api/v1/trips/${tripId}/lessons`,
  ]);
  await sendMessage(page, "Synthetic second refresh after restore");
  await expect(page.getByText("Synthetic second refresh after restore", { exact: false })).toBeVisible();
  expect(state.archiveRequests.slice(-2)).toEqual([`/api/v1/trips/${tripId}/memories`, `/api/v1/trips/${tripId}/lessons`]);
});

test("long unbroken archive titles and bodies wrap without mobile overflow", async ({ page }) => {
  const state = await collaboration(page);
  state.archived = true;
  state.memories = [{ ...memory, title: "M".repeat(110), body: "B".repeat(1900) }];
  state.lessons = [{ ...lesson, title: "L".repeat(110), body: "D".repeat(1900) }];
  await page.setViewportSize({ width: 320, height: 812 });
  await openTrip(page);
  const section = page.getByRole("region", { name: "Memories and lessons" });
  await expect(section.getByText("M".repeat(110))).toBeVisible();
  await expect(section.getByText("D".repeat(1900))).toBeVisible();
  expect(await section.evaluate(element => getComputedStyle(element).overflowWrap)).toBe("anywhere");
  expect(await section.locator("strong").first().evaluate(element => getComputedStyle(element).overflowWrap)).toBe("anywhere");
  expect(await section.locator("p").last().evaluate(element => getComputedStyle(element).overflowWrap)).toBe("anywhere");
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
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
  const queued = await page.evaluate(({ user, trip }) => window.Travel.queue(user, trip), { user, trip: tripId });
  expect(queued).toHaveLength(1);
  const sessionsBeforeReconnect = state.sessionRequests;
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
  expect(state.sessionAtReplay).toBeGreaterThan(sessionsBeforeReconnect);
  expect(state.committed).toHaveLength(0);
  expect(state.attempts.filter(item => item.body.body === offlineMessage).map(item => item.body.idempotencyKey)).toEqual([queued[0].key, queued[0].key]);
  expect(JSON.stringify(await privateContents(page))).not.toContain(itineraryTitle);
  expect(JSON.stringify(await privateContents(page))).not.toContain(offlineMessage);
  await page.reload();
  await expect(page.getByText("This trip is unavailable or could not be found.")).toBeVisible();
  await expect(page.getByText(itineraryTitle, { exact: false })).toHaveCount(0);
});

test("reconnect gates readiness through session preflight and dispatches replay before waiting for its response", async ({ page, context }) => {
  const state = await collaboration(page);
  await openTrip(page);
  await optIn(page);
  state.network = false;
  await context.setOffline(true);
  await queueMessage(page);
  const queued = await page.evaluate(({ user, trip }) => window.Travel.queue(user, trip), { user, trip: tripId });
  expect(queued).toHaveLength(1);
  state.holdSession = true;
  state.holdSessionStatus = 200;
  state.holdReplay = queued[0].key;
  state.replayStatus = 404;
  state.network = true;
  state.access = 404;
  await context.setOffline(false);
  try {
    await expect.poll(() => state.sessionStarted).toBe(true);
    await page.evaluate(() => {
      window.dispatchEvent(new Event("focus"));
      document.dispatchEvent(new Event("visibilitychange"));
    });
    await page.waitForTimeout(400);
    expect([state.readinessReads, state.documentReads]).toEqual([1, 1]);
    expect(state.attempts.filter(item => item.body.body === offlineMessage).map(item => item.body.idempotencyKey)).toEqual([queued[0].key]);
    expect(await page.evaluate(({ user, trip }) => window.Travel.queue(user, trip), { user, trip: tripId })).toHaveLength(1);
    state.releaseSession();
    await expect.poll(() => state.replayStarted).toBe(true);
    expect(state.attempts.filter(item => item.body.body === offlineMessage).map(item => item.body.idempotencyKey)).toEqual([queued[0].key, queued[0].key]);
    await expect.poll(() => [state.readinessReads, state.documentReads]).toEqual([2, 2]);
    await expect(page.getByText("This trip is unavailable or could not be found.")).toBeVisible();
    await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: false, pending: 0, conflict: false });
    expect(state.committed).toHaveLength(0);
    expect(JSON.stringify(await privateContents(page))).not.toContain(itineraryTitle);
    expect(JSON.stringify(await privateContents(page))).not.toContain(offlineMessage);
  } finally {
    state.releaseSession?.();
    state.releaseReplay?.();
  }
});

test("an outstanding document denial waits for reconnect replay before purging the queue", async ({ page }) => {
  const state = await collaboration(page);
  await openTrip(page);
  await optIn(page);
  state.holdRead = "documents";
  state.holdReadStatus = 404;
  await page.evaluate(() => window.dispatchEvent(new Event("focus")));
  await expect.poll(() => state.readStarted).toBe(true);
  state.network = false;
  await queueMessage(page);
  const queued = await page.evaluate(({ user, trip }) => window.Travel.queue(user, trip), { user, trip: tripId });
  state.network = true;
  state.access = 404;
  state.holdSession = true;
  state.holdSessionStatus = 200;
  await page.evaluate(() => window.dispatchEvent(new Event("online")));
  try {
    await expect.poll(() => state.sessionStarted).toBe(true);
    state.releaseRead();
    await expect.poll(() => state.readReleased).toBe(true);
    await expect(page.getByText("This trip is unavailable or could not be found.")).toBeVisible();
    await expect(page.getByText(sharedMessage, { exact: false })).toHaveCount(0);
    expect(await page.evaluate(({ user, trip }) => window.Travel.queue(user, trip), { user, trip: tripId })).toHaveLength(1);
    expect(state.attempts.filter(item => item.body.body === offlineMessage).map(item => item.body.idempotencyKey)).toEqual([queued[0].key]);
    state.releaseSession();
    await expect.poll(() => state.attempts.filter(item => item.body.body === offlineMessage).length).toBe(2);
    expect(state.attempts.filter(item => item.body.body === offlineMessage).map(item => item.body.idempotencyKey)).toEqual([queued[0].key, queued[0].key]);
    await expect(page.getByText("This trip is unavailable or could not be found.")).toBeVisible();
    await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: false, pending: 0, conflict: false });
    expect(state.committed).toHaveLength(0);
  } finally {
    state.releaseRead?.();
    state.releaseSession?.();
  }
});

test("an offline-reopened removed trip purges while its replay POST remains held without a checklist", async ({ page, context }) => {
  const state = await collaboration(page);
  await openTrip(page);
  await optIn(page);
  state.tripUnavailable = true;
  await page.reload();
  await expect(page.getByText("You are offline. Only your opted-in itinerary is shown; shared messages and protected documents are not cached.")).toBeVisible();
  await expect(page.getByRole("region", { name: "Travel readiness checklist" })).toHaveCount(0);
  state.tripUnavailable = false;
  state.network = false;
  await context.setOffline(true);
  await page.evaluate(({ user, trip }) => window.Travel.enqueue(user, trip, "synthetic-offline-reopened", "message", { kind: "message", body: "Synthetic offline reopened" }), { user, trip: tripId });
  state.holdReplay = "synthetic-offline-reopened";
  state.replayStatus = 404;
  state.network = true;
  state.access = 404;
  await context.setOffline(false);
  try {
    await expect.poll(() => state.replayStarted).toBe(true);
    await expect(page.getByText("This trip is unavailable or could not be found.")).toBeVisible();
    await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: false, pending: 0, conflict: false });
    expect(state.committed).toHaveLength(0);
    expect(state.attempts.filter(item => item.body.body === "Synthetic offline reopened").map(item => item.body.idempotencyKey)).toEqual(["synthetic-offline-reopened"]);
  } finally { state.releaseReplay?.(); }
});

test("an outstanding reservation denial waits for reconnect replay before purging the queue", async ({ page }) => {
  const state = await collaboration(page);
  await openTrip(page);
  await optIn(page);
  state.holdRead = "reservation-editor";
  state.holdReadStatus = 404;
  await page.getByRole("button", { name: "Refresh reservations" }).click();
  await expect.poll(() => state.readStarted).toBe(true);
  state.network = false;
  await queueMessage(page);
  const queued = await page.evaluate(({ user, trip }) => window.Travel.queue(user, trip), { user, trip: tripId });
  state.network = true;
  state.access = 404;
  state.holdSession = true;
  state.holdSessionStatus = 200;
  await page.evaluate(() => window.dispatchEvent(new Event("online")));
  try {
    await expect.poll(() => state.sessionStarted).toBe(true);
    state.releaseRead();
    await expect.poll(() => state.readReleased).toBe(true);
    expect(await page.evaluate(({ user, trip }) => window.Travel.queue(user, trip), { user, trip: tripId })).toHaveLength(1);
    expect(state.attempts.filter(item => item.body.body === offlineMessage).map(item => item.body.idempotencyKey)).toEqual([queued[0].key]);
    state.releaseSession();
    await expect.poll(() => state.attempts.filter(item => item.body.body === offlineMessage).length).toBe(2);
    expect(state.attempts.filter(item => item.body.body === offlineMessage).map(item => item.body.idempotencyKey)).toEqual([queued[0].key, queued[0].key]);
    await expect(page.getByText("This trip is unavailable or could not be found.")).toBeVisible();
    await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: false, pending: 0, conflict: false });
    expect(state.committed).toHaveLength(0);
  } finally {
    state.releaseRead?.();
    state.releaseSession?.();
  }
});

test("checklist retry buttons cannot bypass a held reconnect session probe", async ({ page, context }) => {
  const state = await collaboration(page);
  state.readinessStatus = 503;
  state.documentStatus = 503;
  await openTrip(page);
  const checklist = page.getByRole("region", { name: "Travel readiness checklist" });
  await expect(checklist.getByRole("button", { name: "Retry travel readiness" })).toBeVisible();
  await expect(checklist.getByRole("button", { name: "Retry travel documents" })).toBeVisible();
  await optIn(page);
  state.network = false;
  await context.setOffline(true);
  await queueMessage(page);
  const baseline = [state.readinessReads, state.documentReads];
  state.network = true;
  state.holdSession = true;
  state.holdSessionStatus = 200;
  await context.setOffline(false);
  try {
    await expect.poll(() => state.sessionStarted).toBe(true);
    await checklist.getByRole("button", { name: "Retry travel readiness" }).click();
    await checklist.getByRole("button", { name: "Retry travel documents" }).click();
    await expect(checklist.getByText("Loading travel readiness and documents…", { exact: true })).toBeVisible();
    await page.waitForTimeout(400);
    expect([state.readinessReads, state.documentReads]).toEqual(baseline);
    expect(state.sessionReleased).toBe(false);
    expect(await page.evaluate(({ user, trip }) => window.Travel.queue(user, trip), { user, trip: tripId })).toHaveLength(1);
    state.readinessStatus = 200;
    state.documentStatus = 200;
    state.releaseSession();
    await expect.poll(() => state.committed.length).toBe(1);
    await expect.poll(() => state.readinessReads).toBeGreaterThan(baseline[0]);
    await expect.poll(() => state.documentReads).toBeGreaterThan(baseline[1]);
    await expect(checklist.getByText("Unverified", { exact: true })).toBeVisible();
    await expect(checklist.getByText("No travel document evidence has been recorded; unverified.", { exact: true })).toBeVisible();
  } finally { state.releaseSession?.(); }
});

test("a preconflicted reconnect releases readiness before a held parent reload", async ({ page }) => {
  const state = await collaboration(page);
  await openTrip(page);
  await optIn(page);
  await page.evaluate(({ user, trip }) => window.Travel.enqueue(user, trip, "synthetic-conflict", "message", { kind: "message", body: "Synthetic conflict" })
    .then(() => window.Travel.markConflict(user, trip, "synthetic-conflict")), { user, trip: tripId });
  const baseline = [state.readinessReads, state.documentReads];
  state.holdRead = "parent";
  state.holdReadStatus = 200;
  await page.evaluate(() => window.dispatchEvent(new Event("online")));
  try {
    await expect.poll(() => state.readStarted).toBe(true);
    await expect.poll(() => state.readinessReads).toBeGreaterThan(baseline[0]);
    await expect.poll(() => state.documentReads).toBeGreaterThan(baseline[1]);
    expect(state.attempts.filter(item => item.body.idempotencyKey === "synthetic-conflict")).toHaveLength(0);
    state.releaseRead();
    await expect(page.getByText("A queued edit conflicts. Refresh, discard the queued change and submit a new edit with the latest revision.")).toBeVisible();
  } finally { state.releaseRead?.(); }
});

test("same-trip itinerary refresh supersedes a held reconnect for readiness and reservation reads", async ({ page }) => {
  const state = await collaboration(page);
  await openTrip(page);
  await optIn(page);
  const baseline = [state.readinessReads, state.documentReads];
  state.holdSession = true;
  state.holdSessionStatus = 200;
  await page.evaluate(() => window.dispatchEvent(new Event("online")));
  try {
    await expect.poll(() => state.sessionStarted).toBe(true);
    await page.getByRole("button", { name: "Refresh itinerary" }).click();
    await expect(page.getByText("Itinerary refreshed. Select an entry to edit its latest revision.")).toBeVisible();
    await page.evaluate(() => window.dispatchEvent(new Event("focus")));
    await expect.poll(() => state.readinessReads).toBeGreaterThan(baseline[0]);
    await expect.poll(() => state.documentReads).toBeGreaterThan(baseline[1]);
    await page.getByRole("button", { name: "Refresh reservations" }).click();
    await expect(page.getByText("No reservations are recorded. Owners and editors can add safe planning metadata.")).toBeVisible();
    expect(state.sessionReleased).toBe(false);
    state.releaseSession();
    await expect.poll(() => state.sessionReleased).toBe(true);
  } finally { state.releaseSession?.(); }
});

test("navigation to B releases A's held reconnect gate for B readiness", async ({ page }) => {
  const state = await collaboration(page);
  await openArchive(page, state);
  await optIn(page);
  state.holdSession = true;
  state.holdSessionStatus = 200;
  await page.evaluate(() => window.dispatchEvent(new Event("online")));
  try {
    await expect.poll(() => state.sessionStarted).toBe(true);
    await navigateTrip(page);
    await expect(page.getByText(secondReadiness, { exact: true })).toBeVisible();
    await expect(page.getByText(secondDocument, { exact: true })).toBeVisible();
    const baseline = [state.secondReadinessReads, state.secondDocumentReads];
    await page.evaluate(() => {
      window.dispatchEvent(new Event("focus"));
      document.dispatchEvent(new Event("visibilitychange"));
    });
    await expect.poll(() => state.secondReadinessReads).toBeGreaterThan(baseline[0]);
    await expect.poll(() => state.secondDocumentReads).toBeGreaterThan(baseline[1]);
    expect(state.sessionReleased).toBe(false);
    await expect(page.getByText(secondReadiness, { exact: true })).toBeVisible();
    await expect(page.getByText(secondDocument, { exact: true })).toBeVisible();
    state.releaseSession();
    await expect.poll(() => state.sessionReleased).toBe(true);
    await expect(page.getByRole("heading", { name: "Synthetic second trip" })).toBeVisible();
  } finally { state.releaseSession?.(); }
});

test("navigation resets A's data and role before B's parent request completes", async ({ page }) => {
  const state = await collaboration(page);
  await openTrip(page);
  await expect(page.getByText(sharedMessage, { exact: false })).toBeVisible();
  await expect(page.getByText("Add a reservation", { exact: true })).toBeVisible();
  state.secondRole = "viewer";
  state.holdSecondTrip = true;
  await page.evaluate(id => Blazor.navigateTo(`/trips/${id}`), secondTripId);
  try {
    await expect.poll(() => state.secondTripStarted).toBe(true);
    await expect(page.getByText("Loading trip…", { exact: true })).toBeVisible();
    await expect(page.getByText(sharedMessage, { exact: false })).toHaveCount(0);
    await expect(page.getByText("Add a reservation", { exact: true })).toHaveCount(0);
    state.releaseSecondTrip();
    await expect(page.getByRole("heading", { name: "Synthetic second trip" })).toBeVisible();
    await expect(page.getByText("Add a reservation", { exact: true })).toHaveCount(0);
    await expect(page.getByText(sharedMessage, { exact: false })).toHaveCount(0);
  } finally { state.releaseSecondTrip?.(); }
});

test("leaving and reopening A releases the disposed page's held reconnect gate", async ({ page }) => {
  const state = await collaboration(page);
  await openTrip(page);
  await optIn(page);
  const baseline = [state.readinessReads, state.documentReads];
  state.holdSession = true;
  state.holdSessionStatus = 200;
  await page.evaluate(() => window.dispatchEvent(new Event("online")));
  try {
    await expect.poll(() => state.sessionStarted).toBe(true);
    await navigateList(page);
    await page.evaluate(id => Blazor.navigateTo(`/trips/${id}`), tripId);
    await expect(page.getByRole("heading", { name: "Synthetic collaboration trip" })).toBeVisible();
    await expect.poll(() => state.readinessReads).toBeGreaterThan(baseline[0]);
    await expect.poll(() => state.documentReads).toBeGreaterThan(baseline[1]);
    expect(state.sessionReleased).toBe(false);
    await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: true, pending: 0, conflict: false });
    state.releaseSession();
    await expect.poll(() => state.sessionReleased).toBe(true);
  } finally { state.releaseSession?.(); }
});

test("local expiry still normalizes evidence while reconnect session preflight is held", async ({ page }) => {
  const state = await collaboration(page);
  state.expiryMs = 7000;
  state.readinessEvidence = { tripId, entryRequirement: "Synthetic expiring entry", entryStatus: "confirmed", entryEligibility: "confirmed", sourceId: "synthetic-entry", sourceStatus: "confirmed" };
  state.documentEvidence = [{ id: "synthetic-document", key: "synthetic-document", title: "Synthetic expiring document", status: "confirmed", sourceId: "synthetic-document", sourceStatus: "confirmed" }];
  await openTrip(page);
  const checklist = page.getByRole("region", { name: "Travel readiness checklist" });
  await expect(checklist.getByText("Confirmed", { exact: true })).toHaveCount(2);
  const baseline = [state.readinessReads, state.documentReads];
  await page.evaluate(() => {
    window.syntheticHidden = true;
    Object.defineProperty(document, "hidden", { configurable: true, get: () => window.syntheticHidden });
  });
  state.holdSession = true;
  state.holdSessionStatus = 200;
  await page.evaluate(() => window.dispatchEvent(new Event("online")));
  try {
    await expect.poll(() => state.sessionStarted).toBe(true);
    await page.evaluate(() => window.dispatchEvent(new Event("focus")));
    await expect(checklist.getByText("Confirmed", { exact: true })).toHaveCount(0);
    await expect(checklist.getByText("Stale", { exact: true })).toHaveCount(1);
    await expect(checklist.getByText("Source freshness: Stale.", { exact: true })).toHaveCount(2);
    expect(state.sessionReleased).toBe(false);
    expect([state.readinessReads, state.documentReads]).toEqual(baseline);
    await page.evaluate(() => { window.syntheticHidden = false; });
    state.releaseSession();
    await expect.poll(() => state.readinessReads).toBeGreaterThan(baseline[0]);
    await expect.poll(() => state.documentReads).toBeGreaterThan(baseline[1]);
  } finally { state.releaseSession?.(); }
});

test("revoked session clears queued and cached private data and offers sign-in recovery", async ({ page, context }) => {
  await page.addInitScript(() => {
    window.syntheticReconnects = { started: 0, completed: 0 };
    let travel;
    Object.defineProperty(window, "Travel", {
      configurable: true,
      get: () => travel,
      set(value) {
        travel = value;
        const listen = travel.listenReconnect;
        travel.listenReconnect = reference => listen({
          invokeMethodAsync(...args) {
            if (args[0] !== "ReconnectWithSequence") return reference.invokeMethodAsync(...args);
            window.syntheticReconnects.started++;
            return reference.invokeMethodAsync(...args).finally(() => window.syntheticReconnects.completed++);
          },
        });
      },
    });
  });
  const state = await collaboration(page);
  await openTrip(page);
  await optIn(page);
  state.network = false;
  await context.setOffline(true);
  await queueMessage(page);
  const queued = await page.evaluate(({ user, trip }) => window.Travel.queue(user, trip), { user, trip: tripId });
  expect(queued).toHaveLength(1);
  const sessionsBeforeReconnect = state.sessionRequests;
  const reconnectsBeforeFirst = await page.evaluate(() => window.syntheticReconnects.completed);
  state.network = true;
  state.access = 401;
  state.session = 401;
  await context.setOffline(false);
  await expect.poll(() => page.evaluate(() => window.syntheticReconnects.completed)).toBe(reconnectsBeforeFirst + 1);
  await expect(page.getByText("You need to sign in to view this trip.")).toBeVisible();
  await expect(page.getByRole("link", { name: "Sign in with an invitation" })).toBeVisible();
  await expect(page.getByText(itineraryTitle, { exact: false })).toHaveCount(0);
  await expect(page.getByText(sharedMessage, { exact: false })).toHaveCount(0);
  await expect(page.getByText(offlineMessage, { exact: false })).toHaveCount(0);
  await expect.poll(() => privateContents(page)).toEqual({ state: [], itineraries: [], queue: [] });
  expect(state.sessionRequests).toBeGreaterThan(sessionsBeforeReconnect);
  // Explicit revocation must not replay the queued private mutation. The recorded attempt is only the offline rejection.
  expect(state.sessionAtReplay).toBe(0);
  expect(state.committed).toHaveLength(0);
  expect(state.attempts.filter(item => item.body.body === offlineMessage).map(item => item.body.idempotencyKey)).toEqual([queued[0].key]);
  const reconnectsBeforeSecond = await page.evaluate(() => window.syntheticReconnects.completed);
  const sessionsBeforeSecond = state.sessionRequests;
  const attemptsBeforeSecond = state.attempts.filter(item => item.body.body === offlineMessage).map(item => item.body.idempotencyKey);
  await page.evaluate(() => window.dispatchEvent(new Event("online")));
  await expect.poll(() => page.evaluate(() => window.syntheticReconnects.completed)).toBe(reconnectsBeforeSecond + 1);
  await expect.poll(() => state.sessionRequests).toBeGreaterThan(sessionsBeforeSecond);
  expect(state.attempts.filter(item => item.body.body === offlineMessage).map(item => item.body.idempotencyKey)).toEqual(attemptsBeforeSecond);
  expect(state.committed).toHaveLength(0);
  expect(await privateContents(page)).toEqual({ state: [], itineraries: [], queue: [] });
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
