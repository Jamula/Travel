import { test, expect as baseExpect } from "@playwright/test";

const expect = baseExpect.configure({ timeout: 30_000 });
test.describe.configure({ timeout: 120_000 });

const trip = "00000000-0000-0000-0000-000000000154";
const initial = { id: "entry", key: "entry", title: "Synthetic existing walk", kind: "activity", status: "optional", sourceId: "source",
  sourceReference: "synthetic", sourceStatus: "suggested", dateOnly: true, day: "2027-04-02", localDate: "2027-04-02", position: 1, revision: 1 };
const failure = (code, message) => ({ error: { code, message } });

async function setup(page, role = "editor") {
  const state = { role, entries: [initial], requests: [], itineraryReads: 0, conflict: false, itineraryUnavailable: false, itineraryAccessStatus: 200, sessionStatus: 200, tripStatus: 200, loseCreateResponse: false, creates: [], pauseCreate: null };
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: new URL(route.request().url()).origin + "/" } } }));
  await page.route("**/api/v1/**", async route => {
    const request = route.request(), url = new URL(request.url()), path = url.pathname, method = request.method();
    const json = (value, status = 200) => route.fulfill({ status, json: value });
    if (path === "/api/v1/auth/session") return state.sessionStatus === 200
      ? json({ userId: "synthetic", csrfToken: "synthetic-csrf" }) : json(failure("unauthorized", "A valid session is required."), state.sessionStatus);
    if (path === `/api/v1/trips/${trip}`) return state.tripStatus === 200
      ? json({ id: trip, title: "Synthetic itinerary trip", revision: 1, role: state.role }) : json(failure("not_found", "This trip is unavailable."), state.tripStatus);
    if (path === `/api/v1/trips/${trip}/reservation-editor`) return json({ reservations: [], conflicts: [] });
    if (path === `/api/v1/trips/${trip}/itinerary` && method === "GET") {
      state.itineraryReads++;
      if (state.itineraryUnavailable) return route.abort("internetdisconnected");
      if (state.itineraryAccessStatus !== 200) return json(failure("access_changed", "Itinerary access changed."), state.itineraryAccessStatus);
      return json({ itinerary: state.entries });
    }
    if (path === `/api/v1/trips/${trip}/itinerary` && method === "POST") {
      const body = request.postDataJSON();
      state.requests.push({ path, method, body, csrf: request.headers()["x-travel-csrf"] });
      const prior = state.creates.find(item => item.key === body.idempotencyKey);
      if (prior) return json(prior.entry);
      const entry = { ...initial, id: "created", key: "created", title: body.title, kind: body.kind, status: "unverified", sourceStatus: "unverified",
        dateOnly: body.dateOnly ?? true, day: body.localDate ?? "2027-04-04", localDate: body.localDate ?? "2027-04-04",
        startsAtUtc: body.startsAtUtc, endsAtUtc: body.endsAtUtc, timeZone: body.timeZone, revision: 1 };
      state.entries.push(entry);
      state.creates.push({ key: body.idempotencyKey, entry });
      if (state.loseCreateResponse === true) { state.loseCreateResponse = false; return route.abort("internetdisconnected"); }
      if (state.loseCreateResponse === "server") { state.loseCreateResponse = false; return json(failure("unavailable", "The data service is unavailable."), 503); }
      if (state.pauseCreate) await state.pauseCreate;
      return json(entry, 201);
    }
    if (path === `/api/v1/trips/${trip}/itinerary/entry` && method === "PATCH") {
      const body = request.postDataJSON();
      state.requests.push({ path, method, body, csrf: request.headers()["x-travel-csrf"] });
      if (state.conflict) return json(failure("conflict", "The itinerary revision changed."), 409);
      const entry = { ...initial, title: body.title, revision: body.revision + 1 };
      state.entries = [entry];
      return json(entry);
    }
    if (path.endsWith("/messages")) return json({ messages: [], suggestions: [] });
    if (path.endsWith("/history")) return json({ history: [] });
    if (path.endsWith("/conflicts")) return json({ conflicts: [] });
    if (path.endsWith("/memories")) return json({ memories: [] });
    if (path.endsWith("/lessons")) return json({ lessons: [] });
    if (path.endsWith("/readiness")) return json({ tripId: trip, entryStatus: "unverified", entryEligibility: "unverified", suitableOptions: [], transferBuffers: [] });
    if (path.endsWith("/documents")) return json({ documents: [] });
    return json(failure("not_found", "Not found"), 404);
  });
  await page.goto(`/trips/${trip}`, { waitUntil: "domcontentloaded" });
  await expect(page.getByRole("heading", { name: "Synthetic itinerary trip" })).toBeVisible();
  return state;
}

test("editor can add and edit safe itinerary fields and explicitly recover from revision conflicts", async ({ page }) => {
  const state = await setup(page);
  await expect(page.getByText("Source: suggested")).toBeVisible();
  await expect(page.getByLabel("Kind", { exact: true })).toHaveCount(1);
  await page.getByLabel("Itinerary title").fill("Synthetic added walk");
  await page.getByLabel("Itinerary type").fill("walk");
  await page.getByLabel("Local date").fill("2027-04-03");
  await page.getByRole("button", { name: "Add itinerary entry" }).click();
  await expect(page.getByText("Itinerary entry added.")).toBeVisible();
  expect(state.requests[0]).toMatchObject({ method: "POST", csrf: "synthetic-csrf", body: { title: "Synthetic added walk", kind: "walk", localDate: "2027-04-03", status: "unverified" } });
  await page.getByRole("button", { name: "Edit itinerary entry: Synthetic existing walk" }).click();
  await page.getByLabel("Itinerary title").fill("Synthetic changed walk");
  state.conflict = true;
  await page.getByRole("button", { name: "Save itinerary entry" }).click();
  await expect(page.getByRole("alert")).toHaveText("The itinerary revision changed. Refresh and explicitly retry with the current revision.");
  expect(state.requests[1]).toMatchObject({ method: "PATCH", csrf: "synthetic-csrf", body: { title: "Synthetic changed walk", revision: 1 } });
  state.conflict = false;
  state.itineraryUnavailable = true;
  await page.getByRole("button", { name: "Refresh itinerary" }).click();
  await expect(page.getByRole("alert")).toHaveText("Itinerary could not be refreshed. Your draft was kept; reconnect and try again.");
  await expect(page.getByLabel("Itinerary title")).toHaveValue("Synthetic changed walk");
  await expect(page.getByRole("button", { name: "Edit itinerary entry: Synthetic existing walk" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Save itinerary entry" })).toBeVisible();
  state.itineraryUnavailable = false;
  await page.getByRole("button", { name: "Refresh itinerary" }).click();
  await expect(page.getByText("Itinerary refreshed. Select an entry to edit its latest revision.")).toBeVisible();
  await page.getByRole("button", { name: "Edit itinerary entry: Synthetic existing walk" }).click();
  await page.getByLabel("Itinerary title").fill("Synthetic changed walk");
  await page.getByRole("button", { name: "Save itinerary entry" }).click();
  await expect(page.getByText("Itinerary entry saved.")).toBeVisible();
  await expect(page.getByText("Synthetic changed walk", { exact: false })).toBeVisible();
});

for (const [role, status] of [["editor", 401], ["owner", 404]]) {
  test(`an itinerary ${status} revokes the ${role}'s in-memory itinerary and editor state`, async ({ page }) => {
    const state = await setup(page, role);
    await expect(page.getByText(`Your trip role: ${role}`)).toBeVisible();
    await expect(page.getByText("Source: suggested")).toBeVisible();
    await page.getByRole("button", { name: "Edit itinerary entry: Synthetic existing walk" }).click();
    await page.getByLabel("Itinerary title").fill("Synthetic revoked draft");
    await page.getByLabel("Itinerary type").fill("walk");
    await page.getByRole("button", { name: "Save approved itinerary for offline use" }).click();
    await expect(page.getByRole("button", { name: "Remove offline data and queued changes" })).toBeVisible();
    state.itineraryAccessStatus = status;
    if (status === 401) state.sessionStatus = 401;
    if (status === 404) state.tripStatus = 404;
    await page.getByRole("button", { name: "Refresh itinerary" }).click();
    await expect(page.getByText(status === 401 ? "You need to sign in to view this trip." : "This trip is unavailable or could not be found.")).toBeVisible();
    await expect(page.getByText("Synthetic existing walk", { exact: false })).toHaveCount(0);
    await expect(page.getByText("Synthetic revoked draft", { exact: false })).toHaveCount(0);
    await expect(page.getByText("Source: suggested")).toHaveCount(0);
    await expect(page.getByText(`Your trip role: ${role}`)).toHaveCount(0);
    await expect(page.getByRole("heading", { name: "Itinerary editor" })).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Edit itinerary entry: Synthetic existing walk" })).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Save itinerary entry" })).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Send", exact: true })).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Save title" })).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Remove offline data and queued changes" })).toHaveCount(0);
    if (status === 401) await expect(page.getByRole("link", { name: "Sign in with an invitation" })).toBeVisible();

    state.itineraryAccessStatus = 200;
    state.sessionStatus = 200;
    state.tripStatus = 200;
    await Promise.all([page.waitForResponse(response => response.url().endsWith("/itinerary") && response.request().method() === "GET"),
      page.evaluate(() => window.dispatchEvent(new Event("online")))]);
    await expect(page.getByText(`Your trip role: ${role}`)).toBeVisible();
    await expect(page.getByRole("heading", { name: "Itinerary editor" })).toBeVisible();
    await expect(page.getByLabel("Itinerary title")).toHaveValue("");
    await expect(page.getByLabel("Itinerary type")).toHaveValue("activity");
    await expect(page.getByRole("button", { name: "Add itinerary entry" })).toBeVisible();
    await expect(page.getByRole("button", { name: "Cancel itinerary edit" })).toHaveCount(0);
  });
}

for (const [failureStatus, operation] of [[503, "edit"], [0, "add"]]) {
  test(`a committed ${operation} survives an itinerary ${failureStatus} refresh without overwriting offline data`, async ({ page }) => {
    const state = await setup(page);
    await expect(page.getByText("Source: suggested")).toBeVisible();
    await page.evaluate(() => {
      window.itinerarySaves = 0;
      const save = window.Travel.saveItinerary.bind(window.Travel);
      window.Travel.saveItinerary = async (...args) => { window.itinerarySaves++; return save(...args); };
    });
    await page.getByRole("button", { name: "Save approved itinerary for offline use" }).click();
    await expect(page.getByRole("button", { name: "Remove offline data and queued changes" })).toBeVisible();
    await page.evaluate(() => { window.itinerarySaves = 0; });
    const committedTitle = operation === "edit" ? "Synthetic committed edit" : "Synthetic committed add";
    if (operation === "edit") {
      await page.getByRole("button", { name: "Edit itinerary entry: Synthetic existing walk" }).click();
      await page.getByLabel("Itinerary title").fill(committedTitle);
    } else {
      await page.getByLabel("Itinerary title").fill(committedTitle);
      await page.getByLabel("Local date").fill("2027-04-03");
    }
    state.itineraryAccessStatus = failureStatus || 200;
    state.itineraryUnavailable = failureStatus === 0;
    state.itineraryReads = 0;
    await page.getByRole("button", { name: operation === "edit" ? "Save itinerary entry" : "Add itinerary entry" }).click();
    await expect(page.getByText(operation === "edit" ? "Itinerary entry saved." : "Itinerary entry added.")).toBeVisible();
    await expect(page.getByRole("alert")).toHaveText("Itinerary change saved, but the itinerary could not be refreshed. Try again.");
    await expect(page.getByText(committedTitle, { exact: false })).toBeVisible();
    if (operation === "edit") await expect(page.getByText("Synthetic existing walk", { exact: false })).toHaveCount(0);
    else await expect(page.getByText("Synthetic existing walk", { exact: false })).toBeVisible();
    await expect.poll(() => page.evaluate(() => window.itinerarySaves)).toBe(0);
    await expect.poll(() => page.evaluate(trip => window.Travel.itinerary(trip), trip)).toEqual({
      user: "synthetic", trip, entries: [{ title: initial.title, kind: initial.kind, status: initial.status, day: initial.day, position: initial.position }],
    });
    expect(state.itineraryReads).toBe(failureStatus === 0 ? 2 : 1);
  });
}

test("a committed mutation saves the offline projection from a successful fresh read only once", async ({ page }) => {
  const state = await setup(page);
  await expect(page.getByText("Source: suggested")).toBeVisible();
  await page.evaluate(() => {
    window.itinerarySaves = 0;
    const save = window.Travel.saveItinerary.bind(window.Travel);
    window.Travel.saveItinerary = async (...args) => { window.itinerarySaves++; return save(...args); };
  });
  await page.getByRole("button", { name: "Save approved itinerary for offline use" }).click();
  await expect(page.getByRole("button", { name: "Remove offline data and queued changes" })).toBeVisible();
  await page.evaluate(() => { window.itinerarySaves = 0; });
  state.itineraryReads = 0;
  await page.getByRole("button", { name: "Edit itinerary entry: Synthetic existing walk" }).click();
  await page.getByLabel("Itinerary title").fill("Synthetic freshly saved edit");
  await page.getByRole("button", { name: "Save itinerary entry" }).click();
  await expect(page.getByText("Itinerary entry saved.")).toBeVisible();
  await expect(page.getByText("Synthetic freshly saved edit", { exact: false })).toBeVisible();
  await expect.poll(() => page.evaluate(() => window.itinerarySaves)).toBe(1);
  await expect.poll(() => page.evaluate(trip => window.Travel.itinerary(trip), trip)).toEqual({
    user: "synthetic", trip, entries: [{ title: "Synthetic freshly saved edit", kind: initial.kind, status: initial.status, day: initial.day, position: initial.position }],
  });
  expect(state.itineraryReads).toBe(1);
});

test("a server refresh failure keeps the draft and retry key", async ({ page }) => {
  const state = await setup(page);
  await page.getByLabel("Itinerary title").fill("Synthetic refresh draft");
  await page.getByLabel("Local date").fill("2027-04-03");
  state.loseCreateResponse = "server";
  await page.getByRole("button", { name: "Add itinerary entry" }).click();
  await expect(page.getByRole("alert")).toContainText("It may already have been saved");
  state.itineraryAccessStatus = 503;
  await page.getByRole("button", { name: "Refresh itinerary" }).click();
  await expect(page.getByRole("alert")).toHaveText("Itinerary could not be refreshed. Your draft was kept; reconnect and try again.");
  await expect(page.getByLabel("Itinerary title")).toHaveValue("Synthetic refresh draft");
  state.itineraryAccessStatus = 200;
  await page.getByRole("button", { name: "Add itinerary entry" }).click();
  await expect(page.getByText("Itinerary entry added.")).toBeVisible();
  expect(state.requests[0].body).toEqual(state.requests[1].body);
  expect(state.creates).toHaveLength(1);
});

test("an uncertain create keeps its key and payload so retry cannot duplicate a saved entry", async ({ page }) => {
  const state = await setup(page);
  state.loseCreateResponse = true;
  await page.getByLabel("Itinerary title").fill("Synthetic uncertain walk");
  await page.getByLabel("Local date").fill("2027-04-03");
  await page.getByRole("button", { name: "Add itinerary entry" }).click();
  await expect(page.getByRole("alert")).toContainText("The change may already have been saved");
  await expect(page.getByLabel("Itinerary title")).toHaveValue("Synthetic uncertain walk");
  await Promise.all([page.waitForResponse(response => response.url().endsWith("/itinerary") && response.request().method() === "GET"),
    page.evaluate(() => window.dispatchEvent(new Event("online")))]);
  await expect(page.getByLabel("Itinerary title")).toHaveValue("Synthetic uncertain walk");
  await page.getByRole("button", { name: "Add itinerary entry" }).click();
  await expect(page.getByText("Itinerary entry added.")).toBeVisible();
  expect(state.requests).toHaveLength(2);
  expect(state.requests[0].body).toEqual(state.requests[1].body);
  expect(state.creates).toHaveLength(1);
});

test("a retry confirmed while reconnect is still reloading is not replaced by the older replay notice", async ({ page }) => {
  const state = await setup(page);
  state.loseCreateResponse = true;
  await page.getByLabel("Itinerary title").fill("Synthetic slow reconnect walk");
  await page.getByLabel("Local date").fill("2027-04-03");
  await page.getByRole("button", { name: "Add itinerary entry" }).click();
  await expect(page.getByRole("alert")).toContainText("The change may already have been saved");

  let release;
  const released = new Promise(resolve => { release = resolve; });
  let held = false;
  await page.route("**/history", async route => {
    if (!held) { held = true; await released; }
    await route.fallback();
  });
  const reconnectRead = page.waitForRequest(request => request.url().endsWith("/history"));
  await page.evaluate(() => window.dispatchEvent(new Event("online")));
  const heldRequest = await reconnectRead;
  await page.getByRole("button", { name: "Add itinerary entry" }).click();
  await expect(page.getByText("Itinerary entry added.")).toBeVisible();

  // The reservation editor remounts only once the held reconnect has finished reloading.
  const reconnected = page.waitForResponse(response => response.url().endsWith("/reservation-editor"));
  release();
  await (await heldRequest.response()).finished();
  await reconnected;
  await expect(page.getByText("Itinerary entry added.")).toBeVisible();
  await expect(page.getByText("No changes were replayed", { exact: false })).toHaveCount(0);
  expect(state.requests).toHaveLength(2);
  expect(state.requests[0].body).toEqual(state.requests[1].body);
  expect(state.creates).toHaveLength(1);
});

test("timed itinerary controls preserve offsets and the explicit time zone", async ({ page }) => {
  const state = await setup(page);
  await page.getByLabel("Itinerary title").fill("Synthetic timed walk");
  await page.getByLabel("Itinerary timing").selectOption("timed");
  await page.getByLabel("Starts at (with offset)").fill("2027-04-04T09:30:00+08:00");
  await page.getByLabel("Ends at (with offset, optional)").fill("2027-04-04T10:30:00+08:00");
  await page.getByLabel("IANA time zone", { exact: true }).fill("Asia/Singapore");
  await page.getByRole("button", { name: "Add itinerary entry" }).click();
  await expect(page.getByText("Itinerary entry added.")).toBeVisible();
  expect(state.requests[0]).toMatchObject({ body: { dateOnly: false, startsAtUtc: "2027-04-04T09:30:00+08:00",
    endsAtUtc: "2027-04-04T10:30:00+08:00", timeZone: "Asia/Singapore" } });
  expect(state.requests[0].body).not.toHaveProperty("localDate");
});

test("a 503 after a committed create retains the key and retries without a duplicate", async ({ page }) => {
  const state = await setup(page);
  state.loseCreateResponse = "server";
  await page.getByLabel("Itinerary title").fill("Synthetic uncertain server walk");
  await page.getByLabel("Local date").fill("2027-04-03");
  await page.getByRole("button", { name: "Add itinerary entry" }).click();
  await expect(page.getByRole("alert")).toContainText("It may already have been saved");
  await expect(page.getByLabel("Itinerary title")).toHaveValue("Synthetic uncertain server walk");
  await page.getByRole("button", { name: "Add itinerary entry" }).click();
  await expect(page.getByText("Itinerary entry added.")).toBeVisible();
  expect(state.requests).toHaveLength(2);
  expect(state.requests[0].body).toEqual(state.requests[1].body);
  expect(state.creates).toHaveLength(1);
});

test("a retry after reconnect applies the saved create only once", async ({ page }) => {
  const state = await setup(page);
  state.loseCreateResponse = true;
  await page.getByLabel("Itinerary title").fill("Synthetic replayed");
  await page.getByLabel("Local date").fill("2027-04-03");
  await page.getByRole("button", { name: "Add itinerary entry" }).click();
  await expect(page.getByRole("alert")).toContainText("The change may already have been saved");
  await Promise.all([page.waitForResponse(response => response.url().endsWith("/itinerary") && response.request().method() === "GET"),
    page.evaluate(() => window.dispatchEvent(new Event("online")))]);
  await expect(page.getByText("Synthetic replayed", { exact: false })).toHaveCount(1);
  await expect(page.getByLabel("Itinerary title")).toHaveValue("Synthetic replayed");
  await page.getByRole("button", { name: "Add itinerary entry" }).click();
  await expect(page.getByText("Itinerary entry added.")).toBeVisible();
  await expect(page.getByText("Synthetic replayed", { exact: false })).toHaveCount(1);
  expect(state.requests[0].body).toEqual(state.requests[1].body);
});

test("date-only conversion sends the displayed date even when it matches the timed entry local date", async ({ page }) => {
  const state = await setup(page);
  state.entries = [{ ...initial, dateOnly: false, localDate: "2027-04-02", startsAtUtc: "2027-04-02T09:30:00Z", timeZone: "UTC" }];
  await page.getByRole("button", { name: "Refresh itinerary" }).click();
  await expect(page.getByText("Itinerary refreshed. Select an entry to edit its latest revision.")).toBeVisible();
  await page.getByRole("button", { name: "Edit itinerary entry: Synthetic existing walk" }).click();
  await page.getByLabel("Itinerary timing").selectOption("date");
  await page.getByRole("button", { name: "Save itinerary entry" }).click();
  await expect(page.getByText("Itinerary entry saved.")).toBeVisible();
  expect(state.requests[0].body).toMatchObject({ dateOnly: true, localDate: "2027-04-02" });
});

test("draft controls and entry selection are disabled during a pending save", async ({ page }) => {
  const state = await setup(page);
  let release;
  state.pauseCreate = new Promise(resolve => { release = resolve; });
  await page.getByLabel("Itinerary title").fill("Synthetic slow");
  await page.getByLabel("Local date").fill("2027-04-03");
  await page.getByRole("button", { name: "Add itinerary entry" }).click();
  await expect(page.getByLabel("Itinerary title")).toBeDisabled();
  await expect(page.getByLabel("Itinerary type")).toBeDisabled();
  await expect(page.getByLabel("Itinerary timing")).toBeDisabled();
  await expect(page.getByRole("button", { name: "Edit itinerary entry: Synthetic existing walk" })).toBeDisabled();
  release();
  await expect(page.getByText("Itinerary entry added.")).toBeVisible();
  await expect(page.getByLabel("Itinerary title")).toBeEnabled();
});

test("viewers can read but cannot see itinerary mutation controls", async ({ page }) => {
  const state = await setup(page, "viewer");
  await expect(page.getByText("Synthetic existing walk", { exact: false })).toBeVisible();
  await expect(page.getByText("Source: suggested")).toBeVisible();
  await expect(page.getByRole("heading", { name: "Itinerary editor" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Edit itinerary entry: Synthetic existing walk" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Add itinerary entry" })).toHaveCount(0);
  expect(state.requests).toHaveLength(0);
});
