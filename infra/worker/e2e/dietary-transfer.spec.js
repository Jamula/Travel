import { test, expect as baseExpect } from "@playwright/test";

const expect = baseExpect.configure({ timeout: 45_000 });
test.describe.configure({ timeout: 180_000 });

const trip = "00000000-0000-0000-0000-000000000190";
const now = "2026-12-21T00:00:00Z";
const readiness = {
  tripId: trip, dietaryRequirement: "vegetarian", suitableOptions: ["Synthetic vegetarian option"],
  dietaryStatus: "suggested", dietaryEvidenceStatus: "suggested", dietaryEligibility: "unverified",
  dietarySourceReference: "SG-TEST:dietary", dietarySourceUrl: "https://example.test/dietary", dietaryCheckedAt: now,
  transferStatus: "unverified", transferBuffers: [{
    id: "transfer", key: "transfer", title: "Synthetic transfer", sourceReference: "SG-TEST:hotel",
    sourceUrl: "javascript:invalid", origin: "Synthetic airport", destination: "Synthetic hotel",
    bufferMinutes: 30, requiredBufferMinutes: 90, bufferStatus: "unverified", status: "unverified",
    evidenceStatus: "conflicted", verificationStatus: "unverified", stale: false, checkedAt: now, bookingConfirmed: false,
  }],
};

async function setup(page, role, initial = readiness, baseURL) {
  const state = { readiness: initial, status: 200, tripStatus: 200, offline: false, allOffline: false, expiryDelay: 0, hold: false, held: false, itinerary: [], calls: [] };
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: baseURL } } }));
  await page.route("**/api/v1/**", async route => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    state.calls.push([path, request.method()]);
    const json = (value, status = 200) => route.fulfill({ status, json: value });
    if (state.allOffline) return route.abort("internetdisconnected");
    if (path === "/api/v1/auth/session") return json({ userId: "synthetic-user", csrfToken: "synthetic-csrf" });
    if (path === `/api/v1/trips/${trip}`) {
      if (state.tripStatus === 0) return route.abort("internetdisconnected");
      return json(state.tripStatus === 200 ? { id: trip, title: "Synthetic readiness trip", role } : { error: { message: "Not found" } }, state.tripStatus);
    }
    if (path === `/api/v1/trips/${trip}/readiness`) {
      if (state.offline) return route.abort("internetdisconnected");
      if (state.hold) {
        state.held = true;
        await new Promise(resolve => { state.release = resolve; });
      }
      const dietaryDelay = state.dietaryExpiryDelay ?? state.expiryDelay;
      const transferDelay = state.transferExpiryDelay ?? state.expiryDelay;
      const dietary = dietaryDelay ? new Date(Date.now() + dietaryDelay).toISOString() : undefined;
      const transfer = transferDelay ? new Date(Date.now() + transferDelay).toISOString() : undefined;
      return json(dietary || transfer ? { ...state.readiness, dietaryExpiresAt: dietary, transferBuffers: state.readiness.transferBuffers?.map(item => ({ ...item, expiresAt: transfer })) } : state.readiness, state.status);
    }
    if (path.endsWith("/itinerary")) return json({ itinerary: state.itinerary });
    if (path.endsWith("/documents")) return json({ documents: [] });
    if (path.endsWith("/reservation-editor")) return json({ reservations: [], conflicts: [] });
    if (path.endsWith("/memories")) return json({ memories: [] });
    if (path.endsWith("/lessons")) return json({ lessons: [] });
    if (path.endsWith("/messages")) return json({ messages: [], suggestions: [] });
    if (path.endsWith("/history")) return json({ history: [] });
    if (path.endsWith("/conflicts")) return json({ conflicts: [] });
    return json({ error: { message: "Not found" } }, 404);
  });
  return state;
}

for (const role of ["owner", "editor", "viewer"]) {
  test(`${role} sees sourced suggestions and unverified conflicts without booking claims`, async ({ page, baseURL }) => {
    const state = await setup(page, role, readiness, baseURL);
    await page.goto(`/trips/${trip}`);
    const section = page.getByRole("region", { name: "Dietary and transfer options" });
    await expect(section.getByText("Synthetic vegetarian option")).toBeVisible();
    await expect(section.getByText("dietary eligibility: unverified", { exact: false })).toBeVisible();
    await expect(section.getByText("Transfer or linked reservation sources conflict; this buffer is unverified.")).toBeVisible();
    await expect(section.getByText("Booking: unverified.", { exact: false })).toBeVisible();
    await expect(section.getByText("Available buffer: 30 minutes; required buffer: 90 minutes.")).toBeVisible();
    await expect(section.getByRole("alert")).toHaveText("Warning: recorded buffer is 60 minutes below the requirement. This warning does not verify the buffer.");
    await expect(section.getByRole("link", { name: "View source" })).toHaveAttribute("href", "https://example.test/dietary");
    await expect(section.locator("a[href^='javascript:']")).toHaveCount(0);
    await expect(section.getByRole("button")).toHaveCount(0);
    expect(state.calls.filter(([path]) => path.endsWith("/readiness"))).toEqual([[`/api/v1/trips/${trip}/readiness`, "GET"]]);
  });
}

test("populated evidence is discarded offline; missing and failed evidence can retry", async ({ page, baseURL }) => {
  const state = await setup(page, "viewer", readiness, baseURL);
  await page.goto(`/trips/${trip}`);
  const section = page.getByRole("region", { name: "Dietary and transfer options" });
  await expect(section.getByText("Synthetic vegetarian option")).toBeVisible();
  await expect(section.getByText("Synthetic transfer", { exact: true })).toBeVisible();
  state.readiness = { ...readiness, suitableOptions: [], dietaryStatus: "unverified", dietaryEvidenceStatus: "unverified", transferBuffers: [] };
  state.offline = true;
  await page.reload();
  await expect(section.getByText("Dietary and transfer options are unavailable offline. Reconnect to check their evidence.")).toBeVisible();
  await expect(section.getByText("Synthetic vegetarian option")).toHaveCount(0);
  await expect(section.getByText("Synthetic transfer", { exact: true })).toHaveCount(0);
  state.offline = false;
  await section.getByRole("button", { name: "Retry dietary and transfer options" }).click();
  await expect(section.getByText("No suitable dietary options are verified for this trip.")).toBeVisible();
  await expect(section.getByText("No transfer buffer evidence is available.")).toBeVisible();
  state.status = 503;
  await page.reload();
  await expect(section.getByRole("button", { name: "Retry dietary and transfer options" })).toBeVisible();
  state.status = 200;
  await section.getByRole("button", { name: "Retry dietary and transfer options" }).click();
  await expect(section.getByText("No transfer buffer evidence is available.")).toBeVisible();
});

test("all API requests offline still show readiness and retry the trip after a reload", async ({ page, baseURL }) => {
  const state = await setup(page, "viewer", readiness, baseURL);
  state.itinerary = [{ title: "Synthetic itinerary sentinel", kind: "activity", status: "confirmed", day: "2027-04-02", position: 1 }];
  await page.goto(`/trips/${trip}`);
  const section = page.getByRole("region", { name: "Dietary and transfer options" });
  await expect(section.getByText("Synthetic vegetarian option")).toBeVisible();
  await page.getByRole("button", { name: "Save approved itinerary for offline use" }).click();
  await expect(page.getByText("Itinerary saved for offline use.")).toBeVisible();
  const cached = await page.evaluate(trip => window.Travel.itinerary(trip), trip);
  expect(JSON.stringify(cached)).not.toContain("Synthetic vegetarian option");
  state.allOffline = true;
  await page.reload();
  await expect(page.getByText("Synthetic itinerary sentinel", { exact: false })).toBeVisible();
  await expect(section.getByText("Dietary and transfer options are unavailable offline. Reconnect to check their evidence.")).toBeVisible();
  await expect(section.getByText("Synthetic vegetarian option")).toHaveCount(0);
  await section.getByRole("button", { name: "Retry dietary and transfer options" }).click();
  await expect(section.getByText("Dietary and transfer options are unavailable offline. Reconnect to check their evidence.")).toBeVisible();
  await expect(section.getByRole("button", { name: "Retry dietary and transfer options" })).toBeEnabled();
  state.allOffline = false;
  await section.getByRole("button", { name: "Retry dietary and transfer options" }).click();
  await expect(section.getByText("Synthetic vegetarian option")).toBeVisible();
  expect(state.calls.filter(([path]) => path === `/api/v1/trips/${trip}` && path !== "/api/v1/auth/session").length).toBeGreaterThanOrEqual(3);
});

test("same-trip expiry and disconnect invalidate displayed readiness and reconnect revalidates", async ({ page, baseURL }) => {
  const confirmed = { ...readiness, dietaryStatus: "confirmed", dietaryEvidenceStatus: "confirmed",
    transferStatus: "confirmed", transferBuffers: [{ ...readiness.transferBuffers[0], status: "confirmed", evidenceStatus: "confirmed", verificationStatus: "confirmed", bufferStatus: "insufficient", bookingConfirmed: true }] };
  const state = await setup(page, "viewer", confirmed, baseURL);
  state.expiryDelay = 8_000;
  await page.goto(`/trips/${trip}`);
  const section = page.getByRole("region", { name: "Dietary and transfer options" });
  await expect(section.getByText("Synthetic vegetarian option")).toBeVisible();
  await expect(section.getByText("Booking: confirmed.", { exact: false })).toBeVisible();
  state.expiryDelay = 0;
  state.readiness = { ...readiness, suitableOptions: [], dietaryStatus: "unverified", dietaryEvidenceStatus: "stale", transferBuffers: [] };
  await expect(section.getByText("Synthetic vegetarian option")).toHaveCount(0);
  await expect(section.getByText("No transfer buffer evidence is available.")).toBeVisible();
  await expect.poll(() => state.calls.filter(([path]) => path.endsWith("/readiness")).length).toBeGreaterThanOrEqual(2);
  state.readiness = confirmed;
  await page.evaluate(() => window.dispatchEvent(new Event("offline")));
  await expect(section.getByText("Dietary and transfer options are unavailable offline. Reconnect to check their evidence.")).toBeVisible();
  await expect(section.getByText("Synthetic vegetarian option")).toHaveCount(0);
  await page.evaluate(() => window.dispatchEvent(new Event("online")));
  await expect(section.getByText("Synthetic vegetarian option")).toBeVisible();
  await expect(section.getByText("Booking: confirmed.", { exact: false })).toBeVisible();
});

test("staggered expiry schedules the future deadline and hides booking while refresh is stalled", async ({ page, baseURL }) => {
  const confirmed = { ...readiness, dietaryStatus: "confirmed", dietaryEvidenceStatus: "confirmed",
    transferStatus: "confirmed", transferBuffers: [{ ...readiness.transferBuffers[0], status: "confirmed", evidenceStatus: "confirmed", verificationStatus: "confirmed", bufferStatus: "insufficient", bookingConfirmed: true }] };
  const state = await setup(page, "viewer", confirmed, baseURL);
  state.dietaryExpiryDelay = -1_000;
  state.transferExpiryDelay = 10_000;
  await page.goto(`/trips/${trip}`);
  const section = page.getByRole("region", { name: "Dietary and transfer options" });
  await expect(section.getByText("Booking: confirmed.", { exact: false })).toBeVisible();
  await expect(section.getByText("Synthetic vegetarian option")).toHaveCount(0);
  state.dietaryExpiryDelay = 0;
  state.transferExpiryDelay = 0;
  state.hold = true;
  state.readiness = { ...readiness, suitableOptions: [], dietaryStatus: "unverified", dietaryEvidenceStatus: "stale", transferBuffers: [] };
  await expect.poll(() => state.held).toBe(true);
  await expect(section.getByText("Loading dietary and transfer options…")).toBeVisible();
  await expect(section.getByText("Booking: confirmed.", { exact: false })).toHaveCount(0);
  await expect(section.getByText("Synthetic transfer", { exact: true })).toHaveCount(0);
  state.hold = false;
  state.release();
  await expect(section.getByText("No transfer buffer evidence is available.")).toBeVisible();
});

test("a readiness 404 clears opted-in data only when trip access is also denied", async ({ page, baseURL }) => {
  const state = await setup(page, "editor", readiness, baseURL);
  state.itinerary = [{ title: "Synthetic itinerary sentinel", kind: "activity", status: "confirmed", day: "2027-04-02", position: 1 }];
  state.expiryDelay = 8_000;
  await page.goto(`/trips/${trip}`);
  const section = page.getByRole("region", { name: "Dietary and transfer options" });
  await expect(section.getByText("Synthetic vegetarian option")).toBeVisible();
  await page.getByRole("button", { name: "Save approved itinerary for offline use" }).click();
  await expect(page.getByText("Itinerary saved for offline use.")).toBeVisible();
  await page.getByText("Edit trip title with revision protection", { exact: true }).click();
  await expect(page.getByRole("button", { name: "Save title" })).toBeVisible();
  const previousTripReads = state.calls.filter(([path]) => path === `/api/v1/trips/${trip}`).length;
  state.expiryDelay = 0;
  state.status = 404;
  await expect(section.getByRole("alert")).toHaveText("Dietary and transfer options are unavailable for this session. Your trip access is unchanged; try again.");
  await expect(section.getByRole("button", { name: "Retry dietary and transfer options" })).toBeEnabled();
  expect(state.calls.filter(([path]) => path === `/api/v1/trips/${trip}`).length).toBeGreaterThan(previousTripReads);
  expect(await page.evaluate(trip => window.Travel.itinerary(trip), trip)).not.toBeNull();
  await expect(page.getByRole("button", { name: "Save title" })).toBeVisible();
  await expect(page.getByText("Synthetic itinerary sentinel", { exact: false })).toBeVisible();
  state.status = 200;
  await section.getByRole("button", { name: "Retry dietary and transfer options" }).click();
  await expect(section.getByText("Synthetic vegetarian option")).toBeVisible();
  state.expiryDelay = 8_000;
  await page.reload();
  await expect(section.getByText("Synthetic vegetarian option")).toBeVisible();
  await page.getByText("Edit trip title with revision protection", { exact: true }).click();
  await expect(page.getByRole("button", { name: "Save title" })).toBeVisible();
  state.expiryDelay = 0;
  state.status = 404;
  state.tripStatus = 404;
  await expect(page.getByText("This trip is unavailable or could not be found.")).toBeVisible();
  await expect(page.getByRole("button", { name: "Save title" })).toHaveCount(0);
  await expect(page.getByText("Synthetic itinerary sentinel", { exact: false })).toHaveCount(0);
  await expect.poll(() => page.evaluate(async trip => (await window.Travel.itinerary(trip)) ?? null, trip)).toBeNull();
  state.allOffline = true;
  await page.reload();
  await expect(section.getByText("Dietary and transfer options are unavailable offline. Reconnect to check their evidence.")).toBeVisible();
  await expect(page.getByText("Synthetic itinerary sentinel", { exact: false })).toHaveCount(0);
});

for (const tripStatus of [0, 403, 503]) {
  test(`a readiness 404 does not claim unchanged access when trip verification returns ${tripStatus}`, async ({ page, baseURL }) => {
    const state = await setup(page, "editor", readiness, baseURL);
    state.itinerary = [{ title: "Synthetic itinerary sentinel", kind: "activity", status: "confirmed", day: "2027-04-02", position: 1 }];
    state.expiryDelay = 8_000;
    await page.goto(`/trips/${trip}`);
    const section = page.getByRole("region", { name: "Dietary and transfer options" });
    await expect(section.getByText("Synthetic vegetarian option")).toBeVisible();
    await page.getByRole("button", { name: "Save approved itinerary for offline use" }).click();
    await expect(page.getByText("Itinerary saved for offline use.")).toBeVisible();
    const previousTripReads = state.calls.filter(([path]) => path === `/api/v1/trips/${trip}`).length;
    state.expiryDelay = 0;
    state.status = 404;
    state.tripStatus = tripStatus;
    await expect(section.getByRole("alert")).toHaveText("Dietary and transfer options are unavailable, and trip access could not be verified. Try again.");
    await expect(section.getByText("Your trip access is unchanged", { exact: false })).toHaveCount(0);
    await expect(section.getByRole("button", { name: "Retry dietary and transfer options" })).toBeEnabled();
    expect(state.calls.filter(([path]) => path === `/api/v1/trips/${trip}`).length).toBeGreaterThan(previousTripReads);
    expect(await page.evaluate(trip => window.Travel.itinerary(trip), trip)).not.toBeNull();
    await expect(page.getByText("Synthetic itinerary sentinel", { exact: false })).toBeVisible();
    state.tripStatus = 200;
    await section.getByRole("button", { name: "Retry dietary and transfer options" }).click();
    await expect(section.getByRole("alert")).toHaveText("Dietary and transfer options are unavailable for this session. Your trip access is unchanged; try again.");
  });
}

test("a direct readiness 401 clears in-memory trip and edit controls and offers sign-in", async ({ page, baseURL }) => {
  const state = await setup(page, "editor", readiness, baseURL);
  state.itinerary = [{ title: "Synthetic itinerary sentinel", kind: "activity", status: "confirmed", day: "2027-04-02", position: 1 }];
  state.expiryDelay = 8_000;
  await page.goto(`/trips/${trip}`);
  const section = page.getByRole("region", { name: "Dietary and transfer options" });
  await expect(section.getByText("Synthetic vegetarian option")).toBeVisible();
  await page.getByText("Edit trip title with revision protection", { exact: true }).click();
  await expect(page.getByRole("button", { name: "Save title" })).toBeVisible();
  await page.getByRole("button", { name: "Save approved itinerary for offline use" }).click();
  await expect(page.getByText("Itinerary saved for offline use.")).toBeVisible();
  state.expiryDelay = 0;
  state.status = 401;
  await expect(page.getByText("You need to sign in to view this trip.")).toBeVisible();
  await expect(page.getByRole("link", { name: "Sign in with an invitation" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Save title" })).toHaveCount(0);
  await expect(page.getByText("Synthetic itinerary sentinel", { exact: false })).toHaveCount(0);
  await expect.poll(() => page.evaluate(async trip => (await window.Travel.itinerary(trip)) ?? null, trip)).toBeNull();
});
