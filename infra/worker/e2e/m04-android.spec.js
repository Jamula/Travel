import { devices, expect as baseExpect, test } from "@playwright/test";

const expect = baseExpect.configure({ timeout: 30_000 });
test.use({ ...devices["Pixel 7"], serviceWorkers: "allow" });
test.describe.configure({ timeout: 120_000 });

const trip = "00000000-0000-0000-0000-000000000063";
const user = "synthetic-android-user";
const title = "Synthetic Android itinerary sentinel";
const shared = "Synthetic Android shared message sentinel";
const queued = "Synthetic Android queued message sentinel";
const document = "Synthetic Android protected document sentinel";
const readiness = "Synthetic Android readiness sentinel";
const privateCache = "travel-private-android-fixture";
const itinerary = [{ title, kind: "activity", status: "confirmed", day: "2027-04-02", position: 1 }];
const timestamp = "2027-04-02T12:00:00Z";
const failure = (code, message) => ({ error: { code, message } });

async function fixture(context) {
  const state = { authenticated: true, offline: false, messageOffline: false, logout: 0, privateAtLogout: null, privateCacheAtLogout: null, readinessReads: 0, documentReads: 0, apiOrigins: new Set() };
  const origin = new URL(test.info().project.use.baseURL).origin;
  await context.route("**/appsettings.Development.json", route => route.fulfill({
    json: { Travel: { ApiUrl: `${origin}/` } },
  }));
  await context.route("**/api/v1/**", async route => {
    const request = route.request();
    const url = new URL(request.url());
    const path = url.pathname;
    const method = request.method();
    state.apiOrigins.add(url.origin);
    const headers = {
      "access-control-allow-origin": request.headers().origin ?? origin,
      "access-control-allow-credentials": "true",
      "access-control-allow-methods": "GET, POST, OPTIONS",
      "access-control-allow-headers": "content-type, traceparent, x-travel-client, x-requested-with, x-travel-csrf",
    };
    const json = (value, status = 200) => route.fulfill({ status, headers, json: value });
    if (method === "OPTIONS") return route.fulfill({ status: 204, headers });
    if (state.offline) return route.abort("internetdisconnected");
    if (path === "/api/v1/auth/session") {
      return state.authenticated
        ? json({ userId: user, sessionId: "synthetic-android-session", isOwner: false, csrfToken: "synthetic-android-csrf" })
        : json(failure("unauthorized", "A valid session is required."), 401);
    }
    if (path === "/api/v1/auth/logout" && method === "POST") {
      state.logout++;
      const page = context.pages()[0];
      state.privateAtLogout = await privateContents(page);
      state.privateCacheAtLogout = await page.evaluate(async name => (await caches.keys()).includes(name), privateCache);
      state.authenticated = false;
      return route.fulfill({ status: 204, headers });
    }
    if (path === "/api/v1/auth/oidc") return json({ enabled: false });
    if (path === `/api/v1/trips/${trip}`) return json({ id: trip, slug: "synthetic-android", title: "Synthetic Android trip", revision: 1, role: "editor" });
    if (path === `/api/v1/trips/${trip}/itinerary`) return json({ itinerary });
    if (path === `/api/v1/trips/${trip}/reservation-editor`) return json({ reservations: [], conflicts: [] });
    if (path === `/api/v1/trips/${trip}/memories`) return json({ memories: [] });
    if (path === `/api/v1/trips/${trip}/lessons`) return json({ lessons: [] });
    if (path === `/api/v1/trips/${trip}/readiness`) {
      state.readinessReads++;
      return json({ tripId: trip, entryRequirement: readiness, entryStatus: "unverified", entryEligibility: "unverified" });
    }
    if (path === `/api/v1/trips/${trip}/documents`) {
      state.documentReads++;
      return json({ documents: [{ id: "synthetic-android-document", key: "synthetic-android-document", title: document, status: "unverified" }] });
    }
    if (path === `/api/v1/trips/${trip}/messages` && method === "GET") return json({
      messages: [{ id: "synthetic-android-message", tripId: trip, authorId: user, kind: "message", body: shared, revision: 1, createdAt: timestamp, updatedAt: timestamp }],
      suggestions: [],
    });
    if (path === `/api/v1/trips/${trip}/messages` && method === "POST") {
      if (state.messageOffline) return route.abort("internetdisconnected");
      return json(failure("unexpected", "This fixture does not commit messages."), 500);
    }
    if (path === `/api/v1/trips/${trip}/history`) return json({ history: [] });
    if (path === `/api/v1/trips/${trip}/conflicts`) return json({ conflicts: [] });
    return json(failure("not_found", "This fixture route is unavailable."), 404);
  });
  return state;
}

async function ready(page) {
  await page.waitForFunction(() => Boolean(window.Travel) && Boolean(navigator.serviceWorker?.controller), undefined, { timeout: 60_000 });
  await page.evaluate(() => navigator.serviceWorker.ready);
}

async function openTrip(page) {
  await page.goto(`/trips/${trip}`, { waitUntil: "domcontentloaded" });
  await expect(page.getByRole("heading", { name: "Synthetic Android trip" })).toBeVisible();
  await expect(page.getByText(shared, { exact: false })).toBeVisible();
  await expect(page.getByText(document, { exact: false })).toBeVisible();
  await expect(page.getByText(readiness, { exact: false })).toBeVisible();
  await ready(page);
}

async function optIn(page) {
  await page.getByRole("button", { name: "Save approved itinerary for offline use" }).click();
  await expect(page.getByText("Itinerary saved for offline use.")).toBeVisible();
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), trip)).toEqual({ enabled: true, pending: 0, conflict: false });
}

async function privateContents(page) {
  return page.evaluate(() => new Promise((resolve, reject) => {
    const open = indexedDB.open("travel-private-v1", 1);
    open.onerror = () => reject(open.error);
    open.onsuccess = () => {
      const db = open.result;
      const stores = {};
      const names = ["state", "itineraries", "queue"];
      const tx = db.transaction(names, "readonly");
      for (const name of names) {
        const request = tx.objectStore(name).getAll();
        request.onsuccess = () => { stores[name] = request.result; };
      }
      tx.oncomplete = () => { db.close(); resolve(stores); };
      tx.onerror = () => reject(tx.error);
    };
  }));
}

async function publicCaches(page) {
  return page.evaluate(async sentinels => {
    const names = await caches.keys();
    const publicNames = names.filter(name => name.startsWith("travel-shell-"));
    const urls = [];
    const shell = [];
    const privateMatches = [];
    let inspected = 0;
    for (const name of publicNames) {
      const cache = await caches.open(name);
      for (const request of await cache.keys()) {
        urls.push(request.url);
        const response = await cache.match(request);
        if (!response) throw new Error(`Cached response unavailable: ${request.url}`);
        const body = await response.text();
        inspected++;
        if (new URL(request.url).pathname === "/index.html") shell.push(body);
        for (const sentinel of sentinels) if (body.includes(sentinel)) privateMatches.push({ url: request.url, sentinel });
      }
    }
    return { names, publicNames, urls, shell, privateMatches, inspected };
  }, [title, shared, queued, document, readiness, trip, user]);
}

async function coldOfflineTrip(page, context, state) {
  const tripUrl = page.url();
  state.offline = true;
  await context.setOffline(true);
  await page.close();
  expect(context.pages()).toHaveLength(0);
  const reopened = await context.newPage();
  await reopened.goto(tripUrl, { waitUntil: "domcontentloaded" });
  await ready(reopened);
  return reopened;
}

test("Android install metadata and service worker expose only a public shell", async ({ page, context, request }) => {
  await fixture(context);
  await page.goto("/");
  await expect(page.getByRole("heading", { name: /Plan together\.\s*Travel smarter\./ })).toBeVisible();
  await ready(page);
  const registration = await page.evaluate(async () => ({
    scope: (await navigator.serviceWorker.ready).scope,
    active: navigator.serviceWorker.controller.scriptURL,
    manifest: document.querySelector('link[rel="manifest"]').getAttribute("href"),
    viewport: document.querySelector('meta[name="viewport"]').content,
    touch: navigator.maxTouchPoints,
    userAgent: navigator.userAgent,
  }));
  expect(registration).toMatchObject({ scope: `${new URL(page.url()).origin}/`, active: `${new URL(page.url()).origin}/service-worker.js`, manifest: "manifest.webmanifest", viewport: "width=device-width, initial-scale=1" });
  expect(registration.touch).toBeGreaterThan(0);
  expect(registration.userAgent).toContain("Android");
  expect(page.viewportSize()).toEqual(devices["Pixel 7"].viewport);
  const manifest = await (await request.get(registration.manifest)).json();
  expect(manifest).toMatchObject({ name: "Jamula Travel", short_name: "Travel", start_url: "/", scope: "/", display: "standalone" });
  expect(manifest.icons).toEqual(expect.arrayContaining([
    { src: "icon-192.png", sizes: "192x192", type: "image/png", purpose: "any maskable" },
    { src: "icon-512.png", sizes: "512x512", type: "image/png", purpose: "any maskable" },
    { src: "icon.svg", sizes: "any", type: "image/svg+xml", purpose: "any" },
  ]));
  for (const size of [192, 512]) {
    const icon = await request.get(`icon-${size}.png`);
    expect(icon.ok()).toBe(true);
    expect(icon.headers()["content-type"]).toContain("image/png");
    const bytes = await icon.body();
    expect(bytes.subarray(0, 8)).toEqual(Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]));
    expect([bytes.readUInt32BE(16), bytes.readUInt32BE(20)]).toEqual([size, size]);
  }
  const svg = await request.get("icon.svg");
  expect(svg.ok()).toBe(true);
  expect(svg.headers()["content-type"]).toContain("image/svg+xml");
  expect(await svg.text()).toContain("<svg");
  const cache = await publicCaches(page);
  expect(cache.publicNames).toHaveLength(1);
  expect(cache.names).toEqual(cache.publicNames);
  expect(cache.urls.some(url => new URL(url).pathname === "/index.html")).toBe(true);
  expect(cache.urls.filter(url => /\/api\/|\/documents/.test(new URL(url).pathname))).toEqual([]);
  expect(cache.inspected).toBe(cache.urls.length);
  expect(cache.privateMatches).toEqual([]);
  expect(cache.shell.join(" ")).not.toMatch(/Synthetic Android/);
});

test("Android cold offline reopen does not expose an unapproved itinerary", async ({ page, context }) => {
  const state = await fixture(context);
  await openTrip(page);
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), trip)).toEqual({ enabled: false, pending: 0, conflict: false });
  const stored = await privateContents(page);
  expect(stored).toEqual({ state: [user], itineraries: [], queue: [] });

  page = await coldOfflineTrip(page, context, state);
  await expect(page.getByRole("alert")).toHaveText("Travel is unavailable. Please try again.");
  await expect(page.getByRole("button", { name: "Retry trip" })).toBeVisible();
  await expect(page.getByText(title, { exact: false })).toHaveCount(0);
  await expect(page.getByText(shared, { exact: false })).toHaveCount(0);
  await expect(page.getByText(document, { exact: false })).toHaveCount(0);
  await expect(page.getByText(readiness, { exact: false })).toHaveCount(0);
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), trip)).toEqual({ enabled: false, pending: 0, conflict: false });
  expect(await privateContents(page)).toEqual({ state: [user], itineraries: [], queue: [] });
  const cache = await publicCaches(page);
  expect(cache.privateMatches).toEqual([]);
  expect(cache.names).toEqual(cache.publicNames);
});

test("Android offline reopen shows only an explicitly approved itinerary", async ({ page, context }) => {
  const state = await fixture(context);
  await openTrip(page);
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), trip)).toEqual({ enabled: false, pending: 0, conflict: false });
  expect(await privateContents(page)).toEqual({ state: [user], itineraries: [], queue: [] });
  expect([state.readinessReads, state.documentReads]).toEqual([1, 1]);
  expect(state.apiOrigins).toEqual(new Set([new URL(page.url()).origin]));
  const defaultCache = await publicCaches(page);
  expect(defaultCache.names).toEqual(defaultCache.publicNames);
  expect(defaultCache.urls.filter(url => /\/api\/|\/documents/.test(new URL(url).pathname))).toEqual([]);
  expect(defaultCache.inspected).toBe(defaultCache.urls.length);
  expect(defaultCache.privateMatches).toEqual([]);

  await optIn(page);
  expect(await page.evaluate(trip => window.Travel.itinerary(trip), trip)).toEqual({ user, trip, entries: itinerary });
  expect(JSON.stringify(await privateContents(page))).not.toContain(shared);
  expect(JSON.stringify(await privateContents(page))).not.toContain(document);
  expect(JSON.stringify(await privateContents(page))).not.toContain(readiness);
  expect((await publicCaches(page)).privateMatches).toEqual([]);

  const probe = "/synthetic-android-cache-probe.json";
  await page.evaluate(async ({ path, sentinels }) => {
    const name = (await caches.keys()).find(name => name.startsWith("travel-shell-"));
    const cache = await caches.open(name);
    await cache.put(path, new Response(JSON.stringify({ sentinels }), { headers: { "Content-Type": "application/json" } }));
  }, { path: probe, sentinels: [shared, readiness] });
  try {
    const cache = await publicCaches(page);
    expect(cache.privateMatches).toEqual([
      { url: new URL(probe, page.url()).href, sentinel: shared },
      { url: new URL(probe, page.url()).href, sentinel: readiness },
    ]);
    expect(cache.inspected).toBe(cache.urls.length);
  } finally {
    await page.evaluate(async path => {
      const name = (await caches.keys()).find(name => name.startsWith("travel-shell-"));
      await (await caches.open(name)).delete(path);
    }, probe);
  }

  page = await coldOfflineTrip(page, context, state);
  await expect(page.getByText("You are offline. Only your opted-in itinerary is shown; shared messages and protected documents are not cached.")).toBeVisible();
  await expect(page.getByText(title, { exact: false })).toBeVisible();
  await expect(page.getByText(shared, { exact: false })).toHaveCount(0);
  await expect(page.getByText(document, { exact: false })).toHaveCount(0);
  await expect(page.getByText(readiness, { exact: false })).toHaveCount(0);
  await expect(page.getByRole("heading", { name: "Trip messages and suggestions" })).toHaveCount(0);
  await expect(page.getByRole("heading", { name: "Travel documents" })).toHaveCount(0);
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), trip)).toEqual({ enabled: true, pending: 0, conflict: false });
  expect((await publicCaches(page)).privateMatches).toEqual([]);
  expect(state.apiOrigins).toEqual(new Set([new URL(page.url()).origin]));
});

test("Android logout clears approved and queued private data before the request", async ({ page, context }) => {
  const state = await fixture(context);
  await openTrip(page);
  await optIn(page);
  await page.evaluate(async ({ name, value }) => {
    const cache = await caches.open(name);
    await cache.put("/synthetic-private-entry", new Response(value));
  }, { name: privateCache, value: "Synthetic Android private cache sentinel" });
  state.messageOffline = true;
  await page.getByLabel("Message", { exact: true }).fill(queued);
  await page.getByRole("button", { name: "Send", exact: true }).click();
  await expect(page.getByText("Queued while offline; it will replay when connected.")).toBeVisible();
  const before = await privateContents(page);
  expect(before.itineraries).toEqual([{ user, trip, entries: itinerary }]);
  expect(before.queue).toEqual([expect.objectContaining({ user, trip, operation: "message", payload: { kind: "message", body: queued } })]);
  expect((await publicCaches(page)).names).toContain(privateCache);

  state.offline = true;
  await context.setOffline(true);
  await page.getByRole("navigation").getByRole("link", { name: "Traveler access" }).click();
  await expect(page.getByRole("heading", { name: "Traveler access" })).toBeVisible();
  state.offline = false;
  await context.setOffline(false);
  await page.reload({ waitUntil: "domcontentloaded" });
  await expect(page.getByText("You are signed in.")).toBeVisible();
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), trip)).toEqual({ enabled: true, pending: 1, conflict: false });
  expect((await privateContents(page)).queue).toHaveLength(1);
  await page.getByRole("button", { name: "Sign out" }).click();
  await expect(page.getByLabel("Display name", { exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Accept invitation" })).toBeVisible();
  expect(state.logout).toBe(1);
  expect(state.privateAtLogout).toEqual({ state: [], itineraries: [], queue: [] });
  expect(state.privateCacheAtLogout).toBe(false);
  expect(await privateContents(page)).toEqual({ state: [], itineraries: [], queue: [] });
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), trip)).toEqual({ enabled: false, pending: 0, conflict: false });
  const cache = await publicCaches(page);
  expect(cache.names).not.toContain(privateCache);
  expect(cache.publicNames).toHaveLength(1);
  expect(cache.privateMatches).toEqual([]);
  await page.goto(`/trips/${trip}`);
  await expect(page.getByText("You need to sign in to view this trip.")).toBeVisible();
  await expect(page.getByText(title, { exact: false })).toHaveCount(0);
  await expect(page.getByText(shared, { exact: false })).toHaveCount(0);
  await expect(page.getByText(queued, { exact: false })).toHaveCount(0);
  await expect(page.getByText(document, { exact: false })).toHaveCount(0);

  page = await coldOfflineTrip(page, context, state);
  await expect(page.getByRole("alert")).toHaveText("Travel is unavailable. Please try again.");
  await expect(page.getByRole("button", { name: "Retry trip" })).toBeVisible();
  await expect(page.getByText(title, { exact: false })).toHaveCount(0);
  await expect(page.getByText(shared, { exact: false })).toHaveCount(0);
  await expect(page.getByText(queued, { exact: false })).toHaveCount(0);
  await expect(page.getByText(document, { exact: false })).toHaveCount(0);
  await expect(page.getByText(readiness, { exact: false })).toHaveCount(0);
  await expect.poll(() => page.evaluate(trip => window.Travel.offlineState(trip), trip)).toEqual({ enabled: false, pending: 0, conflict: false });
  expect(await privateContents(page)).toEqual({ state: [], itineraries: [], queue: [] });
  const offlineCache = await publicCaches(page);
  expect(offlineCache.names).toEqual(offlineCache.publicNames);
  expect(offlineCache.privateMatches).toEqual([]);
});
