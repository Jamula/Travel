import { test, expect as baseExpect } from "@playwright/test";

const expect = baseExpect.configure({ timeout: 30_000 });
test.describe.configure({ timeout: 120_000 });

const trip = "00000000-0000-0000-0000-000000000154";
const initial = { id: "entry", key: "entry", title: "Synthetic existing walk", kind: "activity", status: "optional", sourceId: "source",
  sourceReference: "synthetic", sourceStatus: "suggested", dateOnly: true, day: "2027-04-02", localDate: "2027-04-02", position: 1, revision: 1 };
const failure = (code, message) => ({ error: { code, message } });

async function setup(page, role = "editor") {
  const state = { role, entries: [initial], requests: [], conflict: false, itineraryUnavailable: false, loseCreateResponse: false, creates: [] };
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: new URL(route.request().url()).origin + "/" } } }));
  await page.route("**/api/v1/**", async route => {
    const request = route.request(), url = new URL(request.url()), path = url.pathname, method = request.method();
    const json = (value, status = 200) => route.fulfill({ status, json: value });
    if (path === "/api/v1/auth/session") return json({ userId: "synthetic", csrfToken: "synthetic-csrf" });
    if (path === `/api/v1/trips/${trip}`) return json({ id: trip, title: "Synthetic itinerary trip", revision: 1, role: state.role });
    if (path === `/api/v1/trips/${trip}/itinerary` && method === "GET") return state.itineraryUnavailable ? route.abort("internetdisconnected") : json({ itinerary: state.entries });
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
    return json(failure("not_found", "Not found"), 404);
  });
  await page.goto(`/trips/${trip}`, { waitUntil: "domcontentloaded" });
  await expect(page.getByRole("heading", { name: "Synthetic itinerary trip" })).toBeVisible();
  return state;
}

test("editor can add and edit safe itinerary fields and explicitly recover from revision conflicts", async ({ page }) => {
  const state = await setup(page);
  await expect(page.getByText("Source: suggested")).toBeVisible();
  await expect(page.getByLabel("Kind")).toHaveCount(1);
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
  state.itineraryUnavailable = false;
  await page.getByRole("button", { name: "Refresh itinerary" }).click();
  await page.getByRole("button", { name: "Edit itinerary entry: Synthetic existing walk" }).click();
  await page.getByLabel("Itinerary title").fill("Synthetic changed walk");
  await page.getByRole("button", { name: "Save itinerary entry" }).click();
  await expect(page.getByText("Itinerary entry saved.")).toBeVisible();
  await expect(page.getByText("Synthetic changed walk", { exact: false })).toBeVisible();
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

test("timed itinerary controls preserve offsets and the explicit time zone", async ({ page }) => {
  const state = await setup(page);
  await page.getByLabel("Itinerary title").fill("Synthetic timed walk");
  await page.getByLabel("Itinerary timing").selectOption("timed");
  await page.getByLabel("Starts at (with offset)").fill("2027-04-04T09:30:00+08:00");
  await page.getByLabel("Ends at (with offset, optional)").fill("2027-04-04T10:30:00+08:00");
  await page.getByLabel("IANA time zone").fill("Asia/Singapore");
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

test("viewers can read but cannot see itinerary mutation controls", async ({ page }) => {
  const state = await setup(page, "viewer");
  await expect(page.getByText("Synthetic existing walk", { exact: false })).toBeVisible();
  await expect(page.getByText("Source: suggested")).toBeVisible();
  await expect(page.getByRole("heading", { name: "Itinerary editor" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Edit itinerary entry: Synthetic existing walk" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Add itinerary entry" })).toHaveCount(0);
  expect(state.requests).toHaveLength(0);
});
