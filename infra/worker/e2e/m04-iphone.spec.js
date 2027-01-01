import { test, expect as baseExpect, devices } from "@playwright/test";

const expect = baseExpect.configure({ timeout: 30_000 });
test.describe.configure({ timeout: 120_000 });
test.use({ ...devices["iPhone 13"], browserName: "chromium", serviceWorkers: "allow" });

const tripId = "00000000-0000-0000-0000-000000000062";
const user = "synthetic-iphone-member";
const tripTitle = "Synthetic iPhone trip";
const itineraryTitle = "Synthetic iPhone approved itinerary";
const sharedMessage = "Synthetic iPhone shared message";
const documentSentinel = "Synthetic iPhone private document";
const queuedMessage = "Synthetic iPhone queued message";
const itinerary = [{ title: itineraryTitle, kind: "activity", status: "confirmed", day: "2027-04-02", position: 1 }];
const timestamp = "2027-04-02T12:00:00Z";

async function fixture(context) {
  const state = { offline: false, tripOffline: false, messageOffline: false, authenticated: true, logout: 0, documents: 0, privateAtLogout: null, cacheAtLogout: null };
  const web = new URL(test.info().project.use.baseURL);
  const origin = web.origin;
  await context.route("**/appsettings.Development.json", route => route.fulfill({
    json: { Travel: { ApiUrl: `${origin}/` } },
  }));
  await context.route("**/api/v1/**", async route => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    const method = request.method();
    const headers = {
      "access-control-allow-origin": request.headers().origin ?? origin,
      "access-control-allow-credentials": "true",
      "access-control-allow-methods": "GET, POST, OPTIONS",
      "access-control-allow-headers": "content-type, traceparent, x-travel-client, x-requested-with, x-travel-csrf",
    };
    const json = (value, status = 200) => route.fulfill({ status, headers, json: value });
    const denied = () => json({ error: { code: "unauthorized", message: "A valid session is required." } }, 401);
    if (method === "OPTIONS") return route.fulfill({ status: 204, headers });
    if (state.offline) return route.abort("internetdisconnected");
    if (path === "/api/v1/auth/session") return state.authenticated
      ? json({ userId: user, sessionId: "synthetic-iphone-session", isOwner: false, csrfToken: "synthetic-iphone-csrf" })
      : denied();
    if (path === "/api/v1/auth/oidc") return json({ enabled: false });
    if (path === "/api/v1/auth/logout" && method === "POST") {
      state.logout++;
      const page = context.pages()[0];
      state.privateAtLogout = await privateContents(page);
      state.cacheAtLogout = await privateCacheNames(page);
      state.authenticated = false;
      return route.fulfill({ status: 204, headers });
    }
    if (path.startsWith("/api/v1/trips/") && !state.authenticated) return denied();
    if (path === `/api/v1/trips/${tripId}`) return state.tripOffline
      ? route.abort("internetdisconnected")
      : json({ id: tripId, slug: "synthetic-iphone", title: tripTitle, revision: 1, role: "editor" });
    if (path === `/api/v1/trips/${tripId}/itinerary`) return json({ itinerary });
    if (path === `/api/v1/trips/${tripId}/messages` && method === "GET") return json({
      messages: [{ id: "synthetic-iphone-message", tripId, authorId: user, kind: "message", body: sharedMessage, revision: 1, createdAt: timestamp, updatedAt: timestamp }],
      suggestions: [],
    });
    if (path === `/api/v1/trips/${tripId}/messages` && method === "POST") {
      if (state.messageOffline) return route.abort("internetdisconnected");
      return json({ error: { code: "unexpected", message: "This fixture does not commit messages." } }, 500);
    }
    if (path === `/api/v1/trips/${tripId}/readiness`) return json({ tripId });
    if (path === `/api/v1/trips/${tripId}/documents`) return json({
      documents: [{ id: "synthetic-iphone-document", key: "synthetic-iphone-document", title: documentSentinel, status: "unverified", contentAvailable: true }],
    });
    if (path === `/api/v1/trips/${tripId}/documents/synthetic-iphone-document`) {
      state.documents++;
      return route.fulfill({ headers, contentType: "text/plain", body: documentSentinel });
    }
    if (path === `/api/v1/trips/${tripId}/reservation-editor`) return json({ reservations: [], conflicts: [] });
    if (path === `/api/v1/trips/${tripId}/memories`) return json({ memories: [] });
    if (path === `/api/v1/trips/${tripId}/lessons`) return json({ lessons: [] });
    if (path === `/api/v1/trips/${tripId}/history`) return json({ history: [] });
    if (path === `/api/v1/trips/${tripId}/conflicts`) return json({ conflicts: [] });
    return json({ error: { code: "not_found", message: "Synthetic route unavailable." } }, 404);
  });
  await context.route(url => url.pathname.startsWith("/documents/"), route => {
    state.documents++;
    return route.fulfill({ contentType: "text/plain", body: documentSentinel });
  });
  return state;
}

async function openTrip(page) {
  await page.goto(`/trips/${tripId}`, { waitUntil: "domcontentloaded" });
  await expect(page.getByRole("heading", { name: tripTitle })).toBeVisible();
  await expect(page.getByText(sharedMessage, { exact: false })).toBeVisible();
  await expect(page.getByRole("link", { name: documentSentinel })).toHaveAttribute("href", new URL(`/api/v1/trips/${tripId}/documents/synthetic-iphone-document`, test.info().project.use.baseURL).href);
}

async function optIn(page) {
  await page.getByRole("button", { name: "Save approved itinerary for offline use" }).tap();
  await expect(page.getByText("Itinerary saved for offline use.")).toBeVisible();
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId))
    .toEqual({ enabled: true, pending: 0, conflict: false });
}

async function reopenOffline(context, page) {
  await page.close();
  const reopened = await context.newPage();
  const navigation = reopened.waitForResponse(response => response.request().isNavigationRequest() && new URL(response.url()).pathname === `/trips/${tripId}`);
  await reopened.goto(`/trips/${tripId}`, { waitUntil: "domcontentloaded" });
  expect((await navigation).fromServiceWorker()).toBe(true);
  await expect.poll(() => reopened.evaluate(async () => (await navigator.serviceWorker.ready).active?.state)).toBe("activated");
  await expect.poll(() => reopened.evaluate(() => Boolean(navigator.serviceWorker.controller))).toBe(true);
  return reopened;
}

async function publicCaches(page) {
  return page.evaluate(async sentinels => {
    const snapshot = {};
    for (const name of await caches.keys()) {
      const cache = await caches.open(name);
      const requests = await cache.keys();
      snapshot[name] = [];
      for (const request of requests) {
        const response = await cache.match(request);
        const type = response?.headers.get("content-type") ?? "";
        const text = response && /^(text\/|application\/(json|javascript))/.test(type) ? await response.text() : "";
        snapshot[name].push({ url: new URL(request.url).pathname, sentinels: sentinels.filter(sentinel => text.includes(sentinel)) });
      }
    }
    return snapshot;
  }, [itineraryTitle, sharedMessage, documentSentinel, queuedMessage]);
}

async function privateContents(page) {
  return page.evaluate(() => new Promise((resolve, reject) => {
    const open = indexedDB.open("travel-private-v1", 1);
    open.onerror = () => reject(open.error);
    open.onsuccess = () => {
      const db = open.result;
      const transaction = db.transaction(["state", "itineraries", "queue"], "readonly");
      const stores = {};
      for (const name of ["state", "itineraries", "queue"]) {
        const request = transaction.objectStore(name).getAll();
        request.onsuccess = () => { stores[name] = request.result; };
      }
      transaction.oncomplete = () => { db.close(); resolve(stores); };
      transaction.onerror = () => reject(transaction.error);
    };
  }));
}

async function privateCacheNames(page) {
  return page.evaluate(async () => (await caches.keys()).filter(name => name.startsWith("travel-private-")));
}

async function expectPublicOnly(page) {
  const snapshot = await publicCaches(page);
  const shell = Object.keys(snapshot).find(name => name.startsWith("travel-shell-"));
  expect(shell).toBeTruthy();
  expect(snapshot[shell].map(item => item.url)).toContain("/index.html");
  expect(Object.keys(snapshot).filter(name => name.startsWith("travel-private-"))).toEqual([]);
  for (const entries of Object.values(snapshot)) {
    expect(entries.filter(item => item.url.startsWith("/api/") || item.url.includes("/documents"))).toEqual([]);
    expect(entries.flatMap(item => item.sentinels)).toEqual([]);
  }
}

async function expectCacheProbe(page) {
  const path = "/synthetic-iphone-cache-probe.json";
  const name = await page.evaluate(async ({ path, sentinel }) => {
    const name = (await caches.keys()).find(name => name.startsWith("travel-shell-"));
    await (await caches.open(name)).put(path, new Response(JSON.stringify({ sentinel }), { headers: { "Content-Type": "application/json" } }));
    return name;
  }, { path, sentinel: documentSentinel });
  try {
    const snapshot = await publicCaches(page);
    expect(snapshot[name].find(item => item.url === path)?.sentinels).toEqual([documentSentinel]);
  } finally {
    await page.evaluate(async ({ name, path }) => { await (await caches.open(name)).delete(path); }, { name, path });
  }
}

test("iPhone install metadata and the real service worker expose only a public shell", async ({ page, context }) => {
  const state = await fixture(context);
  await page.goto("/", { waitUntil: "domcontentloaded" });
  await expect.poll(() => page.evaluate(async () => (await navigator.serviceWorker.ready).active?.state)).toBe("activated");
  await expect.poll(() => page.evaluate(() => Boolean(navigator.serviceWorker.controller))).toBe(true);
  const installation = await page.evaluate(async () => {
    const manifestLink = document.querySelector('link[rel="manifest"]');
    const touchIcon = document.querySelector('link[rel="apple-touch-icon"]');
    const viewport = document.querySelector('meta[name="viewport"]');
    const registration = await navigator.serviceWorker.getRegistration();
    const manifest = await (await fetch(manifestLink.href)).json();
    const icon = await (await fetch(touchIcon.href)).arrayBuffer();
    return {
      manifest, registration: { scope: registration.scope, script: registration.active.scriptURL },
      viewport: viewport.content, touchIcon: touchIcon.getAttribute("href"), png: Array.from(new Uint8Array(icon).slice(0, 8)),
      userAgent: navigator.userAgent, viewportWidth: window.innerWidth,
    };
  });
  expect(installation.manifest).toMatchObject({
    name: "Jamula Travel", short_name: "Travel", start_url: "/", scope: "/", display: "standalone",
  });
  expect(installation.manifest.icons).toEqual(expect.arrayContaining([
    expect.objectContaining({ src: "icon-192.png", sizes: "192x192", type: "image/png" }),
    expect.objectContaining({ src: "icon-512.png", sizes: "512x512", type: "image/png" }),
  ]));
  expect(installation.touchIcon).toBe("icon-192.png");
  expect(installation.png).toEqual([137, 80, 78, 71, 13, 10, 26, 10]);
  expect(installation.viewport).toContain("width=device-width");
  expect(installation.viewport).toContain("initial-scale=1");
  expect(installation.userAgent).toContain("iPhone");
  expect(installation.viewportWidth).toBe(390);
  expect(installation.registration.scope).toBe(new URL(test.info().project.use.baseURL).origin + "/");
  expect(new URL(installation.registration.script).pathname).toBe("/service-worker.js");
  const worker = context.serviceWorkers().find(worker => worker.url() === installation.registration.script);
  expect(worker).toBeTruthy();
  await worker.evaluate(() => {
    globalThis.iphoneFetches = [];
    self.addEventListener("fetch", event => {
      const path = new URL(event.request.url).pathname;
      if (path.startsWith("/api/v1/") || path.startsWith("/documents/")) globalThis.iphoneFetches.push(path);
    });
  });
  const apiPath = `/api/v1/trips/${tripId}`;
  const documentPath = `/api/v1/trips/${tripId}/documents/synthetic-iphone-document`;
  const publicDocumentPath = "/documents/synthetic-iphone-document";
  const apiResponse = page.waitForResponse(response => new URL(response.url()).pathname === apiPath);
  const documentResponse = page.waitForResponse(response => new URL(response.url()).pathname === documentPath);
  const publicDocumentResponse = page.waitForResponse(response => new URL(response.url()).pathname === publicDocumentPath);
  const native = await page.evaluate(async ({ apiPath, documentPath, publicDocumentPath }) => {
    const [api, document, publicDocument] = await Promise.all([fetch(apiPath), fetch(documentPath), fetch(publicDocumentPath)]);
    return { api: { status: api.status, body: await api.json() }, document: { status: document.status, body: await document.text() }, publicDocument: { status: publicDocument.status, body: await publicDocument.text() } };
  }, { apiPath, documentPath, publicDocumentPath });
  expect(native).toEqual({ api: { status: 200, body: expect.objectContaining({ title: tripTitle }) }, document: { status: 200, body: documentSentinel }, publicDocument: { status: 200, body: documentSentinel } });
  expect((await apiResponse).fromServiceWorker()).toBe(false);
  expect((await documentResponse).fromServiceWorker()).toBe(false);
  expect((await publicDocumentResponse).fromServiceWorker()).toBe(false);
  await expect.poll(() => worker.evaluate(() => globalThis.iphoneFetches)).toEqual(expect.arrayContaining([apiPath, documentPath, publicDocumentPath]));
  expect(state.documents).toBe(2);
  await expectPublicOnly(page);
  await expectCacheProbe(page);
  await page.getByRole("link", { name: "Help", exact: true }).tap();
  await expect(page).toHaveURL(/\/help$/);
});

test("iPhone offline reopen shows only the explicitly saved itinerary and no shared message", async ({ page, context }) => {
  const state = await fixture(context);
  await openTrip(page);
  await expect.poll(() => page.evaluate(async () => (await navigator.serviceWorker.ready).active?.state)).toBe("activated");
  await expect.poll(() => page.evaluate(() => Boolean(navigator.serviceWorker.controller))).toBe(true);
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId))
    .toEqual({ enabled: false, pending: 0, conflict: false });
  expect(await privateContents(page)).toEqual({ state: [user], itineraries: [], queue: [] });
  await expectPublicOnly(page);

  state.tripOffline = true;
  await page.reload({ waitUntil: "domcontentloaded" });
  await expect(page.getByRole("alert")).toHaveText("Travel is unavailable. Please try again.");
  await expect(page.getByText(itineraryTitle, { exact: false })).toHaveCount(0);
  await expect(page.getByText(sharedMessage, { exact: false })).toHaveCount(0);
  await expect(page.getByText(documentSentinel, { exact: false })).toHaveCount(0);
  expect(await page.evaluate(trip => window.Travel.offlineState(trip), tripId)).toEqual({ enabled: false, pending: 0, conflict: false });
  state.tripOffline = false;
  await openTrip(page);

  await optIn(page);
  await expect(page.getByText(itineraryTitle, { exact: false })).toBeVisible();
  expect(await page.evaluate(trip => window.Travel.itinerary(trip), tripId)).toEqual({ user, trip: tripId, entries: itinerary });
  const stored = await privateContents(page);
  expect(stored.itineraries).toEqual([{ user, trip: tripId, entries: itinerary }]);
  expect(JSON.stringify(stored)).not.toContain(sharedMessage);
  expect(JSON.stringify(stored)).not.toContain(documentSentinel);
  await expectPublicOnly(page);

  state.offline = true;
  await context.setOffline(true);
  page = await reopenOffline(context, page);
  await expect(page.getByText("You are offline. Only your opted-in itinerary is shown; shared messages and protected documents are not cached.")).toBeVisible();
  await expect(page.getByText(itineraryTitle, { exact: false })).toBeVisible();
  await expect(page.getByText(sharedMessage, { exact: false })).toHaveCount(0);
  await expect(page.getByText(documentSentinel, { exact: false })).toHaveCount(0);
  await expect(page.getByRole("heading", { name: "Trip messages and suggestions" })).toHaveCount(0);
  expect(JSON.stringify(await privateContents(page))).not.toContain(sharedMessage);
  expect(JSON.stringify(await privateContents(page))).not.toContain(documentSentinel);
  await expectPublicOnly(page);
});

test("iPhone logout purges the opted-in itinerary and queued private data but keeps the public shell", async ({ page, context }) => {
  const state = await fixture(context);
  await openTrip(page);
  await expect.poll(() => page.evaluate(() => Boolean(navigator.serviceWorker.controller))).toBe(true);
  await optIn(page);
  await page.evaluate(async sentinel => {
    const cache = await caches.open("travel-private-synthetic");
    await cache.put("/documents/synthetic-private-cache", new Response(sentinel));
  }, documentSentinel);
  expect(await privateCacheNames(page)).toEqual(["travel-private-synthetic"]);

  state.messageOffline = true;
  await page.getByLabel("Message", { exact: true }).fill(queuedMessage);
  await page.getByRole("button", { name: "Send", exact: true }).click();
  await expect(page.getByText("Queued while offline; it will replay when connected.")).toBeVisible();
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), tripId))
    .toEqual({ enabled: true, pending: 1, conflict: false });
  await page.getByRole("link", { name: "Traveler access" }).click();
  await expect(page.getByRole("button", { name: "Sign out" })).toBeVisible();
  const before = await privateContents(page);
  expect(before.itineraries).toEqual([{ user, trip: tripId, entries: itinerary }]);
  expect(before.queue).toEqual([expect.objectContaining({ user, trip: tripId, operation: "message", payload: { kind: "message", body: queuedMessage } })]);
  expect(await privateCacheNames(page)).toEqual(["travel-private-synthetic"]);
  await page.getByRole("button", { name: "Sign out" }).click();
  await expect(page.getByLabel("Display name", { exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Accept invitation" })).toBeVisible();
  expect(state.logout).toBe(1);
  expect(state.privateAtLogout).toEqual({ state: [], itineraries: [], queue: [] });
  expect(state.cacheAtLogout).toEqual([]);
  expect(await privateCacheNames(page)).toEqual([]);
  expect(await privateContents(page)).toEqual({ state: [], itineraries: [], queue: [] });
  await expectPublicOnly(page);

  await page.goto(`/trips/${tripId}`, { waitUntil: "domcontentloaded" });
  await expect(page.getByText("You need to sign in to view this trip.")).toBeVisible();
  await expect(page.getByText(itineraryTitle, { exact: false })).toHaveCount(0);
  await expect(page.getByText(sharedMessage, { exact: false })).toHaveCount(0);
  await expect(page.getByText(queuedMessage, { exact: false })).toHaveCount(0);
  await expect(page.getByText(documentSentinel, { exact: false })).toHaveCount(0);
  expect(await privateContents(page)).toEqual({ state: [], itineraries: [], queue: [] });

  state.offline = true;
  await context.setOffline(true);
  page = await reopenOffline(context, page);
  await expect(page.getByRole("alert")).toHaveText("Travel is unavailable. Please try again.");
  await expect(page.getByText(itineraryTitle, { exact: false })).toHaveCount(0);
  await expect(page.getByText(sharedMessage, { exact: false })).toHaveCount(0);
  await expect(page.getByText(queuedMessage, { exact: false })).toHaveCount(0);
  await expect(page.getByText(documentSentinel, { exact: false })).toHaveCount(0);
  expect(await privateContents(page)).toEqual({ state: [], itineraries: [], queue: [] });
  await expectPublicOnly(page);
});
