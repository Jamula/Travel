import { test, expect as baseExpect } from "@playwright/test";

const expect = baseExpect.configure({ timeout: 30_000 });
test.describe.configure({ timeout: 120_000 });

const tripId = "00000000-0000-0000-0000-000000000071";
const official = "https://www.ica.gov.sg/enter-transit-depart/entering-singapore";
const checkedAt = "2026-12-21T00:00:00Z";
const document = {
  id: "synthetic-document", key: "synthetic-document", title: "Synthetic travel document", mediaType: "application/pdf",
  status: "confirmed", sourceId: "synthetic-source", sourceReference: "SG-TEST:document", sourceStatus: "unverified",
  sourceUrl: "javascript:alert(1)", sourceCheckedAt: checkedAt, contentAvailable: true, sourceType: "synthetic-confirmation",
};

async function fixture(page, context) {
  const origin = new URL(test.info().project.use.baseURL).origin;
  const state = {
    role: "viewer", readiness: 200, documents: 200, trip: 200, downloads: 0, origin, readinessReads: 0, documentReads: 0, expiresIn: null,
    holdReadiness: false, holdDocuments: false, releaseReadiness: null, releaseDocuments: null,
    entry: {
      tripId, entryRequirement: "Synthetic entry requirement", entryStatus: "confirmed", entryEligibility: "unverified",
      sourceId: "synthetic-official", sourceReference: "SG-TEST:official", sourceUrl: official,
      sourceStatus: "suggested", sourceType: "synthetic-official-link", checkedAt,
      officialLink: { url: official, status: "unverified", confirmed: false, provenance: "official-domain" },
    },
    documentsData: [document],
  };
  await page.route("**/appsettings.Development.json", route => route.fulfill({
    json: { Travel: { ApiUrl: `${origin}/` } },
  }));
  await context.route("**/api/v1/**", async route => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    const json = (value, status = 200) => route.fulfill({ status, json: value });
    if (path === "/api/v1/auth/session") return json({ userId: "synthetic-member", sessionId: "synthetic-session", isOwner: false, csrfToken: "synthetic-csrf" });
    if (path === `/api/v1/trips/${tripId}`) return state.trip === 200
      ? json({ id: tripId, title: "Synthetic readiness trip", revision: 1, role: state.role })
      : state.trip === 0 ? route.abort("internetdisconnected") : json({ error: { message: "Trip unavailable." } }, state.trip);
    if (path.endsWith("/itinerary")) return json({ itinerary: [] });
    if (path.endsWith("/reservation-editor")) return json({ reservations: [], conflicts: [] });
    if (path.endsWith("/imports/capability")) return json({ available: false });
    if (path.endsWith("/memories")) return json({ memories: [] });
    if (path.endsWith("/lessons")) return json({ lessons: [] });
    if (path.endsWith("/messages")) return json({ messages: [], suggestions: [] });
    if (path.endsWith("/history")) return json({ history: [] });
    if (path.endsWith("/conflicts")) return json({ conflicts: [] });
    if (path.endsWith("/readiness")) {
      state.readinessReads++;
      if (state.holdReadiness) await new Promise(resolve => { state.releaseReadiness = resolve; });
      return state.readiness === 200 ? json(state.expiresIn ? { ...state.entry, sourceExpiresAt: new Date(Date.now() + state.expiresIn).toISOString() } : state.entry)
        : json({ error: { message: "Readiness temporarily unavailable." } }, state.readiness);
    }
    if (path.endsWith("/documents")) {
      state.documentReads++;
      if (state.holdDocuments) await new Promise(resolve => { state.releaseDocuments = resolve; });
      return state.documents === 200 ? json({ documents: state.documentsData }) : json({ error: { message: "Documents temporarily unavailable." } }, state.documents);
    }
    if (path.endsWith("/documents/synthetic-document")) {
      state.downloads++;
      return route.fulfill({ contentType: "text/plain", headers: { "cache-control": "no-store" }, body: "synthetic document" });
    }
    return json({ error: { message: "Not found." } }, 404);
  });
  return state;
}

async function open(page) {
  await page.goto(`/trips/${tripId}`, { waitUntil: "domcontentloaded" });
  await expect(page.getByRole("heading", { name: "Synthetic readiness trip" })).toBeVisible({ timeout: 60_000 });
  await expect(page.getByRole("region", { name: "Reservations" }).getByText("No reservations are recorded.", { exact: false })).toBeVisible();
}

for (const role of ["owner", "editor", "viewer"]) {
  test(`readiness and protected document links are read-only for ${role}`, async ({ page, context }) => {
    const state = await fixture(page, context);
    state.role = role;
    await open(page);
    const checklist = page.getByRole("region", { name: "Travel readiness checklist" });
    await expect(checklist).toBeVisible();
    await expect(checklist.getByText("Synthetic entry requirement")).toBeVisible();
    await expect(checklist.getByText("Unverified", { exact: true })).toHaveCount(2);
    await expect(checklist.getByText("Source freshness: Suggested.")).toBeVisible();
    await expect(checklist.getByText(/^Last checked:/)).toBeVisible();
    await expect(checklist.getByText(/^Source last checked:/)).toBeVisible();
    const source = checklist.getByRole("link", { name: "Official entry guidance" });
    await expect(source).toHaveAttribute("href", official);
    await expect(source).toHaveAttribute("rel", "noopener noreferrer");
    const protectedLink = checklist.getByRole("link", { name: "Synthetic travel document" });
    await expect(protectedLink).toHaveAttribute("href", `${state.origin}/api/v1/trips/${tripId}/documents/synthetic-document`);
    await expect(checklist.getByRole("link", { name: "Document source" })).toHaveCount(0);
    await expect(checklist.getByRole("button")).toHaveCount(0);
    expect(state.downloads).toBe(0);
    const download = context.waitForEvent("page");
    await protectedLink.click();
    const documentPage = await download;
    await expect.poll(() => state.downloads).toBe(1);
    await documentPage.close();
    const sectionBox = await checklist.boundingBox();
    const messagesBox = await page.getByRole("region", { name: "Trip messages and suggestions" }).boundingBox();
    expect(sectionBox.y).toBeLessThan(messagesBox.y);
  });
}

test("readiness does not label an unverified lookalike URL as official", async ({ page, context }) => {
  const state = await fixture(page, context);
  const lookalike = "https://www.ica.gov.sg.example.test/enter-transit-depart/entering-singapore";
  state.entry.sourceUrl = lookalike;
  state.entry.officialLink = { url: lookalike, status: "unverified", confirmed: false, provenance: "unverified" };
  await open(page);
  const checklist = page.getByRole("region", { name: "Travel readiness checklist" });
  await expect(checklist.getByRole("link", { name: "Entry guidance" })).toHaveAttribute("href", lookalike);
  await expect(checklist.getByRole("link", { name: "Official entry guidance" })).toHaveCount(0);
});

test("readiness shows absent evidence as unverified and never caches protected data", async ({ page, context }) => {
  const state = await fixture(page, context);
  await open(page);
  const checklist = page.getByRole("region", { name: "Travel readiness checklist" });
  await expect(checklist.getByText("Synthetic entry requirement")).toBeVisible();
  await expect(checklist.getByRole("link", { name: "Synthetic travel document" })).toBeVisible();
  await page.getByRole("button", { name: "Save approved itinerary for offline use" }).click();
  await expect(page.getByText("Itinerary saved for offline use.")).toBeVisible();
  const stored = await page.evaluate(() => new Promise((resolve, reject) => {
    const request = indexedDB.open("travel-private-v1", 1);
    request.onerror = () => reject(request.error);
    request.onsuccess = () => {
      const db = request.result;
      const transaction = db.transaction(["state", "itineraries", "queue"], "readonly");
      const values = {};
      for (const name of ["state", "itineraries", "queue"]) {
        const read = transaction.objectStore(name).getAll();
        read.onsuccess = () => { values[name] = read.result; };
      }
      transaction.oncomplete = () => { db.close(); resolve(JSON.stringify(values)); };
      transaction.onerror = () => reject(transaction.error);
    };
  }));
  expect(stored).not.toContain("Synthetic entry requirement");
  expect(stored).not.toContain("Synthetic travel document");
  state.entry = { tripId, entryStatus: "unverified", entryEligibility: "unverified", sourceStatus: "unverified" };
  state.documentsData = [];
  await page.evaluate(() => window.dispatchEvent(new Event("focus")));
  await expect(checklist.getByText("No entry requirement has been recorded.")).toBeVisible();
  await expect(checklist.getByText("No source link has been recorded.")).toBeVisible();
  await expect(checklist.getByText("No source or verification date has been recorded.")).toBeVisible();
  await expect(checklist.getByText("No travel document evidence has been recorded; unverified.")).toBeVisible();
  await expect(checklist.getByText("Confirmed", { exact: true })).toHaveCount(0);
  state.trip = 0;
  await page.reload();
  await expect(page.getByText("You are offline. Only your opted-in itinerary is shown; shared messages and protected documents are not cached.")).toBeVisible();
  await expect(checklist).toHaveCount(0);
});

test("readiness distinguishes failed loads and keeps document evidence independently visible", async ({ page, context }) => {
  const state = await fixture(page, context);
  state.readiness = 503;
  state.entry.sourceStatus = "confirmed";
  state.entry.entryEligibility = "confirmed";
  state.documentsData = [{ ...document, sourceStatus: "stale", sourceUrl: official }];
  await open(page);
  const checklist = page.getByRole("region", { name: "Travel readiness checklist" });
  await expect(checklist.getByRole("alert")).toHaveText("Readiness temporarily unavailable.");
  await expect(checklist.getByText("Synthetic entry requirement")).toHaveCount(0);
  await expect(checklist.getByText("Stale", { exact: true })).toBeVisible();
  await expect(checklist.getByRole("link", { name: "Document source" })).toHaveAttribute("href", official);
  await expect(checklist.getByRole("link", { name: "Official document source" })).toHaveCount(0);
  state.readiness = 200;
  state.documents = 503;
  await page.reload();
  await expect(page.getByRole("heading", { name: "Synthetic readiness trip" })).toBeVisible({ timeout: 60_000 });
  await expect(checklist.getByRole("alert")).toHaveText("Documents temporarily unavailable.");
  await expect(checklist.getByText("Confirmed", { exact: true })).toBeVisible();
  await expect(checklist.getByRole("link", { name: "Synthetic travel document" })).toHaveCount(0);
});

test("readiness and documents render independently when either request stalls", async ({ page, context }) => {
  const state = await fixture(page, context);
  state.holdReadiness = true;
  await open(page);
  const checklist = page.getByRole("region", { name: "Travel readiness checklist" });
  await expect(checklist.getByRole("link", { name: "Synthetic travel document" })).toBeVisible();
  await expect(checklist.getByText("Loading travel readiness…")).toBeVisible();
  await expect.poll(() => typeof state.releaseReadiness).toBe("function");
  state.releaseReadiness();
  state.holdReadiness = false;
  await expect(checklist.getByText("Synthetic entry requirement")).toBeVisible();
  state.holdDocuments = true;
  state.expiresIn = 1000;
  state.entry.sourceType = "synthetic-research";
  state.entry.sourceUrl = "https://example.test/entry";
  state.entry.officialLink = { url: state.entry.sourceUrl, status: "unverified", confirmed: false, provenance: "unverified" };
  state.entry.sourceStatus = "confirmed";
  state.entry.entryEligibility = "confirmed";
  await page.reload();
  await expect(page.getByRole("heading", { name: "Synthetic readiness trip" })).toBeVisible({ timeout: 60_000 });
  await expect(checklist.getByText("Synthetic entry requirement")).toBeVisible();
  await expect(checklist.getByRole("link", { name: "Entry guidance", exact: true })).toBeVisible();
  await expect(checklist.getByRole("link", { name: "Official entry guidance", exact: true })).toHaveCount(0);
  await expect(checklist.getByText("Loading travel documents…")).toBeVisible();
  await expect.poll(() => typeof state.releaseDocuments).toBe("function");
  await expect(checklist.getByText("Confirmed", { exact: true })).toBeVisible();
  const documentReads = state.documentReads;
  const readinessReads = state.readinessReads;
  await page.waitForTimeout(2200);
  expect(state.documentReads).toBe(documentReads);
  expect(state.readinessReads).toBe(readinessReads);
  await expect(checklist.getByText("Confirmed", { exact: true })).toHaveCount(0);
  state.expiresIn = null;
  state.releaseDocuments();
  state.holdDocuments = false;
  await expect(checklist.getByRole("link", { name: "Synthetic travel document" })).toBeVisible();
});

test("readiness retries failed evidence on reconnect without a page reload", async ({ page, context }) => {
  const state = await fixture(page, context);
  state.readiness = 503;
  await open(page);
  const checklist = page.getByRole("region", { name: "Travel readiness checklist" });
  await expect(checklist.getByRole("alert")).toHaveText("Readiness temporarily unavailable.");
  const reads = state.readinessReads;
  state.readiness = 200;
  await page.evaluate(() => window.dispatchEvent(new Event("online")));
  await expect(checklist.getByText("Synthetic entry requirement")).toBeVisible();
  expect(state.readinessReads).toBeGreaterThan(reads);
});

test("readiness retries failed evidence independently without hiding the other result", async ({ page, context }) => {
  const state = await fixture(page, context);
  state.readiness = 503;
  await open(page);
  const checklist = page.getByRole("region", { name: "Travel readiness checklist" });
  await expect(checklist.getByRole("button", { name: "Retry travel readiness" })).toBeVisible();
  await expect(checklist.getByRole("link", { name: "Synthetic travel document" })).toBeVisible();
  const documentReads = state.documentReads;
  state.readiness = 200;
  await checklist.getByRole("button", { name: "Retry travel readiness" }).click();
  await expect(checklist.getByText("Synthetic entry requirement")).toBeVisible();
  await expect(checklist.getByRole("button", { name: "Retry travel readiness" })).toHaveCount(0);
  expect(state.documentReads).toBe(documentReads);
  state.documents = 503;
  await page.evaluate(() => window.dispatchEvent(new Event("focus")));
  await expect(checklist.getByRole("button", { name: "Retry travel documents" })).toBeVisible();
  await expect(checklist.getByText("Synthetic entry requirement")).toBeVisible();
  const readinessReads = state.readinessReads;
  state.documents = 200;
  await checklist.getByRole("button", { name: "Retry travel documents" }).click();
  await expect(checklist.getByRole("link", { name: "Synthetic travel document" })).toBeVisible();
  expect(state.readinessReads).toBe(readinessReads);
});

test("documents endpoint 404 preserves verified trip access and retries without evicting cached itinerary", async ({ page, context }) => {
  const state = await fixture(page, context);
  await open(page);
  const checklist = page.getByRole("region", { name: "Travel readiness checklist" });
  await expect(checklist.getByRole("link", { name: "Synthetic travel document" })).toBeVisible();
  await page.getByRole("button", { name: "Save approved itinerary for offline use" }).click();
  await expect(page.getByText("Itinerary saved for offline use.")).toBeVisible();
  state.documents = 404;
  await page.evaluate(() => window.dispatchEvent(new Event("focus")));
  await expect(checklist.getByRole("button", { name: "Retry travel documents" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Synthetic readiness trip" })).toBeVisible();
  await expect(checklist.getByText("Synthetic entry requirement")).toBeVisible();
  await expect.poll(() => page.evaluate(async trip => (await window.Travel.itinerary(trip)) !== null, tripId)).toBe(true);
  state.documents = 200;
  await checklist.getByRole("button", { name: "Retry travel documents" }).click();
  await expect(checklist.getByRole("link", { name: "Synthetic travel document" })).toBeVisible();
  state.documents = 404;
  state.trip = 404;
  await page.evaluate(() => window.dispatchEvent(new Event("focus")));
  await expect(checklist).toHaveCount(0);
  await expect(page.getByText("This trip is unavailable or could not be found.")).toBeVisible();
  await expect.poll(() => page.evaluate(async trip => (await window.Travel.itinerary(trip)) ?? null, tripId)).toBeNull();
});

for (const status of [401, 403, 404]) {
  test(`readiness authorization ${status} clears the parent and both checklist results`, async ({ page, context }) => {
    const state = await fixture(page, context);
    await open(page);
    await expect(page.getByText("Synthetic entry requirement")).toBeVisible();
    await page.getByRole("button", { name: "Save approved itinerary for offline use" }).click();
    await expect(page.getByText("Itinerary saved for offline use.")).toBeVisible();
    if (status === 403) state.documents = status;
    else state.readiness = status;
    if (status === 404) state.trip = 404;
    await page.evaluate(() => window.dispatchEvent(new Event("focus")));
    await expect(page.getByRole("region", { name: "Travel readiness checklist" })).toHaveCount(0);
    await expect(page.getByRole("region", { name: "Trip messages and suggestions" })).toHaveCount(0);
    await expect.poll(() => page.evaluate(async trip => (await window.Travel.itinerary(trip)) ?? null, tripId)).toBeNull();
    await expect(page.getByText(status === 401 ? "You need to sign in to view this trip." : status === 403 ?
      "You do not have permission to view this trip." : "This trip is unavailable or could not be found.")).toBeVisible();
  });
}

test("readiness skips polling while hidden and invalidates expiry before a pending refresh", async ({ page, context }) => {
  const state = await fixture(page, context);
  state.entry.sourceStatus = "confirmed";
  state.entry.entryEligibility = "confirmed";
  state.expiresIn = 1500;
  await open(page);
  const checklist = page.getByRole("region", { name: "Travel readiness checklist" });
  await expect(checklist.getByText("Confirmed", { exact: true })).toBeVisible();
  const reads = state.readinessReads;
  await page.evaluate(() => {
    Object.defineProperty(document, "hidden", { configurable: true, get: () => true });
    document.dispatchEvent(new Event("visibilitychange"));
  });
  await page.waitForTimeout(1700);
  expect(state.readinessReads).toBe(reads);
  state.holdReadiness = true;
  state.holdDocuments = true;
  await page.evaluate(() => {
    Object.defineProperty(document, "hidden", { configurable: true, get: () => false });
    document.dispatchEvent(new Event("visibilitychange"));
  });
  await expect(checklist.getByText("Confirmed", { exact: true })).toHaveCount(0);
  await expect.poll(() => typeof state.releaseReadiness === "function" && typeof state.releaseDocuments === "function").toBe(true);
  state.holdReadiness = false;
  state.holdDocuments = false;
  state.releaseReadiness();
  state.releaseDocuments();
});

test("readiness revalidates expiry and tab return and never links unavailable document content", async ({ page, context }) => {
  const state = await fixture(page, context);
  state.entry.sourceStatus = "confirmed";
  state.entry.entryEligibility = "confirmed";
  state.expiresIn = 2500;
  state.documentsData = [{ ...document, sourceStatus: "confirmed" }, { ...document, key: "metadata-only", title: "Metadata only", sourceStatus: "confirmed", contentAvailable: false }];
  await open(page);
  const checklist = page.getByRole("region", { name: "Travel readiness checklist" });
  await expect(checklist.getByText("Confirmed", { exact: true })).toHaveCount(3);
  await expect(checklist.getByText("Document content is unavailable; only metadata is recorded.")).toBeVisible();
  await expect(checklist.getByRole("link", { name: "Metadata only" })).toHaveCount(0);
  state.expiresIn = null;
  state.entry = { ...state.entry, sourceStatus: "stale", entryEligibility: "unverified", sourceExpiresAt: null };
  state.documentsData = [{ ...document, sourceStatus: "stale" }];
  await expect(checklist.getByText("Stale", { exact: true })).toHaveCount(1, { timeout: 10_000 });
  await expect(checklist.getByText("Source freshness: Stale.", { exact: true })).toHaveCount(2);
  await expect(checklist.getByText("Confirmed", { exact: true })).toHaveCount(0);
  state.entry = { ...state.entry, sourceStatus: "confirmed", entryEligibility: "confirmed" };
  state.documentsData = [{ ...document, sourceStatus: "confirmed" }];
  await page.evaluate(() => window.dispatchEvent(new Event("focus")));
  await expect(checklist.getByText("Confirmed", { exact: true })).toHaveCount(2);
  state.readiness = 503;
  state.documents = 503;
  await page.evaluate(() => window.dispatchEvent(new Event("focus")));
  await expect(checklist.getByRole("alert")).toHaveCount(2);
  await expect(checklist.getByText("Confirmed", { exact: true })).toHaveCount(0);
});

test("readiness links and evidence are keyboard reachable on mobile", async ({ page, context }) => {
  await fixture(page, context);
  await page.setViewportSize({ width: 320, height: 812 });
  await open(page);
  const checklist = page.getByRole("region", { name: "Travel readiness checklist" });
  const source = checklist.getByRole("link", { name: "Official entry guidance" });
  const documentLink = checklist.getByRole("link", { name: "Synthetic travel document" });
  await source.focus();
  await expect(source).toBeFocused();
  await page.keyboard.press("Tab");
  await expect(documentLink).toBeFocused();
  await expect.poll(() => documentLink.evaluate(element => getComputedStyle(element).outlineStyle)).not.toBe("none");
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
  for (const link of [source, documentLink]) {
    const box = await link.boundingBox();
    expect(box.x).toBeGreaterThanOrEqual(0);
    expect(box.x + box.width).toBeLessThanOrEqual(320);
  }
});
