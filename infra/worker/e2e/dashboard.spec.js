import { test, expect } from "@playwright/test";

const tripId = "00000000-0000-4000-8000-000000000075";
const secondTripId = "00000000-0000-4000-8000-000000000077";
const member = "00000000-0000-4000-8000-000000000076";
const failure = (code, message) => ({ error: { code, message } });
const notFound = failure("not_found", "The resource was not found.");

const trip = (title = "Synthetic dashboard trip", slug = "synthetic-dashboard") => ({
  id: tripId, slug, title, revision: 1, role: "owner", state: "unscheduled", startDate: null, endDate: null,
});

async function dashboard(page, initial = null) {
  const state = { trip: initial, otherTrip: null, dashboardStatus: 200, memberStatus: 200, inaccessible: false, conflict: false,
    afterConflict: null, sessionStatus: 200, createStatus: 201, heldCreate: null, calls: [], heldTrips: new Map(), heldMembers: new Map(), heldLifecycle: new Map() };
  const origin = new URL(test.info().project.use.baseURL).origin;
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: `${origin}/` } } }));
  await page.route("**/api/v1/**", async route => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    const method = request.method();
    const data = request.postData() ? request.postDataJSON() : null;
    const json = (value, status = 200) => route.fulfill({ status, json: value });
    const denied = () => json(notFound, 404);
    state.calls.push({ path, method, data });
    if (path === "/api/v1/auth/session") return state.sessionStatus === 401 ?
      json(failure("unauthorized", "A valid session is required."), 401) : json({ userId: member, csrfToken: "synthetic-dashboard-csrf" });
    if (path === "/api/v1/trips/dashboard" && method === "GET") {
      if (state.dashboardStatus === 0) return route.abort("failed");
      if (state.dashboardStatus === 401) return json(failure("unauthorized", "A valid session is required."), 401);
      if (state.dashboardStatus === 403) return json(failure("forbidden", "Dashboard access is unavailable."), 403);
      if (state.dashboardStatus === 503) return json(failure("unavailable", "Dashboard is temporarily unavailable. Retry shortly."), 503);
      const trips = [state.trip && !state.inaccessible ? state.trip : null, state.otherTrip].filter(Boolean);
      return json({ trips, upcoming: trips.filter(row => row.state === "upcoming"), active: trips.filter(row => row.state === "active"),
        archived: trips.filter(row => row.state === "archived"), unscheduled: trips.filter(row => row.state === "unscheduled"),
        past: trips.filter(row => row.state === "past") });
    }
    if (path === "/api/v1/trips" && method === "POST") {
      if (state.heldCreate) await state.heldCreate;
      if (state.createStatus === 401) return json(failure("unauthorized", "A valid session is required."), 401);
      if (state.createStatus === 409) return json(failure("conflict", "This short link is already in use."), 409);
      state.trip = { ...trip(data.title, data.slug), startDate: data.startDate, endDate: data.endDate };
      return json(state.trip, 201);
    }
    const pathTrip = path.split("/")[4];
    if (pathTrip && [tripId, secondTripId].includes(pathTrip) && path.endsWith(pathTrip) && method === "GET") {
      const held = state.heldTrips.get(pathTrip);
      if (held) {
        await held.wait;
        if (held.status === 404) return denied();
        if (held.trip) return json(held.trip);
      }
      const target = pathTrip === tripId ? state.trip : state.otherTrip;
      return target && (pathTrip !== tripId || !state.inaccessible) ? json(target) : denied();
    }
    if (pathTrip && [tripId, secondTripId].includes(pathTrip) && path.endsWith("/members") && method === "GET") {
      const held = state.heldMembers.get(pathTrip);
      if (held) { await held.wait; if (held.status === 404) return denied(); }
      const target = pathTrip === tripId ? state.trip : state.otherTrip;
      return target && (pathTrip !== tripId || !state.inaccessible && state.memberStatus === 200) ?
        json({ members: [{ userId: member, displayName: pathTrip === tripId ? "Synthetic dashboard member" : "Synthetic second member", role: "owner" }] }) : denied();
    }
    if (pathTrip === secondTripId && (path.endsWith("/archive") || path.endsWith("/restore"))) {
      const held = state.heldLifecycle.get(pathTrip);
      if (held) { await held.wait; if (held.status === 404) return denied(); }
      state.otherTrip = { ...state.otherTrip, revision: state.otherTrip.revision + 1, state: path.endsWith("/archive") ? "archived" : "unscheduled" };
      return json(state.otherTrip);
    }
    if (path === `/api/v1/trips/${tripId}/archive` || path === `/api/v1/trips/${tripId}/restore`) {
      const held = state.heldLifecycle.get(tripId);
      if (held) { await held.wait; if (held.status === 404) return denied(); }
      if (state.inaccessible) return denied();
      if (state.conflict && data.revision !== state.trip.revision) {
        state.conflict = false;
        if (state.afterConflict === 404) state.inaccessible = true;
        if (state.afterConflict === 401) state.dashboardStatus = 401;
        return json(failure("conflict", "The operation conflicts with the current state."), 409);
      }
      if (data.revision !== state.trip.revision) return json(failure("conflict", "The operation conflicts with the current state."), 409);
      state.trip = { ...state.trip, revision: state.trip.revision + 1, state: path.endsWith("/archive") ? "archived" : "unscheduled" };
      return json(state.trip);
    }
    return denied();
  });
  return state;
}

async function open(page) {
  await page.goto("/trips");
  await expect(page.getByRole("heading", { name: "Your trips" })).toBeVisible({ timeout: 30_000 });
}

test("dashboard distinguishes an empty list and creates an unscheduled trip without exposing other data", async ({ page }) => {
  await dashboard(page);
  await open(page);
  await expect(page.getByText("No trips are shared with you yet.")).toBeVisible();
  await expect(page.getByRole("heading", { name: "Unscheduled (0)" })).toBeVisible();
  await expect(page.getByText("No unscheduled trips.")).toBeVisible();
  await expect(page.getByRole("heading", { name: "Archived (0)" })).toBeVisible();
  await page.getByText("Create a trip", { exact: true }).click();
  await page.getByLabel("Title", { exact: true }).fill("Synthetic new trip");
  await page.getByLabel("Short link slug").fill("synthetic-new");
  await page.getByRole("button", { name: "Create trip" }).click();
  await expect(page.getByText("No trips are shared with you yet.")).toHaveCount(0);
  await expect(page.getByRole("heading", { name: "Unscheduled (1)" })).toBeVisible();
  const row = page.getByRole("listitem").filter({ has: page.getByRole("link", { name: "Synthetic new trip" }) });
  await expect(row).toBeVisible();
  await expect(row.getByText("to", { exact: false })).toHaveCount(0);
  await expect(page.getByRole("heading", { name: "Archived (0)" })).toBeVisible();
  await expect(page.getByRole("link", { name: "Synthetic new trip" })).toHaveAttribute("href", `/trips/${tripId}`);
});

for (const source of ["session", "create"]) {
  test(`dashboard clears accessible data when ${source} revokes access during creation`, async ({ page }) => {
    const state = await dashboard(page, trip());
    await open(page);
    await page.getByRole("button", { name: "Manage" }).click();
    await expect(page.getByText("Synthetic dashboard member — owner")).toBeVisible();
    await page.getByText("Create a trip", { exact: true }).click();
    await page.getByLabel("Title", { exact: true }).first().fill("Synthetic new trip");
    await page.getByLabel("Short link slug").fill("synthetic-new");
    if (source === "session") state.sessionStatus = 401;
    else state.createStatus = 401;
    await page.getByRole("button", { name: "Create trip" }).click();
    await expect(page.getByText("You need to sign in to view your trips.")).toBeVisible();
    await expect(page.getByRole("link", { name: "Sign in with an invitation" })).toBeVisible();
    await expect(page.getByRole("link", { name: "Synthetic dashboard trip" })).toHaveCount(0);
    await expect(page.getByText("Synthetic dashboard member — owner")).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Archive trip" })).toHaveCount(0);
    expect(state.calls.filter(call => call.method === "POST" && call.path === "/api/v1/trips")).toHaveLength(source === "session" ? 0 : 1);
    expect(state.calls.filter(call => call.path === "/api/v1/trips/dashboard")).toHaveLength(1);
  });
}

for (const [status, outcome] of [[401, "ignores a delayed creation denial"], [409, "shows a delayed creation conflict"]]) {
  test(`dashboard ${outcome} after a newer selection succeeds`, async ({ page }) => {
    const state = await dashboard(page, trip());
    let release;
    state.heldCreate = new Promise(resolve => { release = resolve; });
    state.createStatus = status;
    await open(page);
    await page.getByText("Create a trip", { exact: true }).click();
    await page.getByLabel("Title", { exact: true }).fill("Synthetic new trip");
    await page.getByLabel("Short link slug").fill("synthetic-new");
    const create = page.getByRole("button", { name: "Create trip" });
    await create.click();
    try {
      await expect.poll(() => state.calls.some(call => call.method === "POST" && call.path === "/api/v1/trips")).toBe(true);
      await page.getByRole("button", { name: "Manage" }).click();
      await expect(page.getByText("Synthetic dashboard member — owner")).toBeVisible();
    } finally {
      release();
    }
    await expect(create).toBeEnabled();
    if (status === 409) await expect(page.getByRole("alert")).toHaveText("This short link is already in use.");
    else await expect(page.getByRole("alert")).toHaveCount(0);
    await expect(page.getByText("Synthetic dashboard member — owner")).toBeVisible();
    await expect(page.getByRole("link", { name: "Synthetic dashboard trip" })).toBeVisible();
  });
}

test("dashboard ignores a delayed selection when a refresh denies access", async ({ page }) => {
  const state = await dashboard(page, trip());
  state.otherTrip = { ...trip("Synthetic second trip", "synthetic-second"), id: secondTripId };
  await open(page);
  let release;
  const held = { wait: new Promise(resolve => { release = resolve; }), status: 200 };
  state.heldTrips.set(tripId, held);
  await page.getByRole("listitem").filter({ has: page.getByRole("link", { name: "Synthetic dashboard trip" }) })
    .getByRole("button", { name: "Manage" }).click();
  await expect.poll(() => state.calls.some(call => call.path === `/api/v1/trips/${tripId}`)).toBe(true);
  await page.getByText("Create a trip", { exact: true }).click();
  await page.getByLabel("Title", { exact: true }).fill("Synthetic new trip");
  await page.getByLabel("Short link slug").fill("synthetic-new");
  state.dashboardStatus = 403;
  await page.getByRole("button", { name: "Create trip" }).click();
  await expect(page.getByRole("alert")).toHaveText("Dashboard access is unavailable.");
  const response = page.waitForResponse(item => new URL(item.url()).pathname === `/api/v1/trips/${tripId}`);
  release();
  await response;
  await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
  await expect(page.getByRole("alert")).toHaveText("Dashboard access is unavailable.");
  await expect(page.getByRole("link", { name: "Synthetic dashboard trip" })).toHaveCount(0);
  await expect(page.getByRole("heading", { name: "Manage Synthetic dashboard trip" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Archive trip" })).toHaveCount(0);
  expect(state.calls.filter(call => call.path === `/api/v1/trips/${tripId}/members`)).toHaveLength(0);
});

test("dashboard archives and restores with the displayed revision and refreshes stale lifecycle conflicts", async ({ page }) => {
  const state = await dashboard(page, trip());
  await open(page);
  await page.getByRole("button", { name: "Manage" }).click();
  await expect(page.getByText("State: unscheduled · Your role: owner")).toBeVisible();
  await page.getByRole("button", { name: "Archive trip" }).click();
  await expect(page.getByRole("heading", { name: "Archived (1)" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Unscheduled (0)" })).toBeVisible();
  await expect(page.getByText("State: archived · Your role: owner")).toBeVisible();
  await page.getByRole("button", { name: "Restore trip" }).click();
  await expect(page.getByRole("heading", { name: "Archived (0)" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Unscheduled (1)" })).toBeVisible();
  await expect(page.getByText("State: unscheduled · Your role: owner")).toBeVisible();
  expect(state.calls.filter(call => call.method === "POST" && call.path.includes("/trips/")).map(call => [call.path, call.data.revision])).toEqual([
    [`/api/v1/trips/${tripId}/archive`, 1], [`/api/v1/trips/${tripId}/restore`, 2],
  ]);
  state.trip = { ...state.trip, revision: 4, state: "archived" };
  state.conflict = true;
  await page.getByRole("button", { name: "Archive trip" }).click();
  await expect(page.getByRole("alert")).toHaveText("This trip changed. Review its current state before trying again.");
  await expect(page.getByText("State: archived · Your role: owner")).toBeVisible();
  await page.getByRole("button", { name: "Restore trip" }).click();
  await expect(page.getByText("State: unscheduled · Your role: owner")).toBeVisible();
  expect(state.calls.filter(call => call.method === "POST" && call.path.includes("/trips/")).slice(2).map(call => [call.path, call.data.revision])).toEqual([
    [`/api/v1/trips/${tripId}/archive`, 3], [`/api/v1/trips/${tripId}/restore`, 4],
  ]);
});

test("dashboard removes inaccessible links and selected member data after a protected 404", async ({ page }) => {
  const state = await dashboard(page, trip());
  await open(page);
  await page.getByRole("button", { name: "Manage" }).click();
  await expect(page.getByText("Synthetic dashboard member — owner")).toBeVisible();
  state.inaccessible = true;
  await page.getByRole("button", { name: "Archive trip" }).click();
  await expect(page.getByRole("alert")).toHaveText("This trip is unavailable or is no longer shared with you.");
  await expect(page.getByRole("link", { name: "Synthetic dashboard trip" })).toHaveCount(0);
  await expect(page.getByText("Synthetic dashboard member — owner")).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Archive trip" })).toHaveCount(0);
  await expect(page.getByText("No trips are shared with you yet.")).toBeVisible();
});

test("dashboard ignores a delayed same-trip selection after a settings denial", async ({ page }) => {
  const state = await dashboard(page, { ...trip(), role: "editor" });
  await open(page);
  const manage = page.getByRole("button", { name: "Manage" });
  const settings = page.getByRole("button", { name: "Save trip settings" });
  await manage.click();
  await expect(settings).toBeVisible();
  let release;
  state.heldTrips.set(tripId, { wait: new Promise(resolve => { release = resolve; }), trip: state.trip });
  await manage.click();
  try {
    await expect.poll(() => state.calls.filter(call => call.path === `/api/v1/trips/${tripId}`)).toHaveLength(2);
    state.inaccessible = true;
    await settings.click();
    await expect(page.getByRole("alert")).toHaveText("This trip is unavailable or is no longer shared with you.");
    await expect(page.getByText("No trips are shared with you yet.")).toBeVisible();
    const response = page.waitForResponse(item => new URL(item.url()).pathname === `/api/v1/trips/${tripId}` && item.status() === 200);
    release();
    await (await response).finished();
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
    await expect(page.getByRole("alert")).toHaveText("This trip is unavailable or is no longer shared with you.");
    await expect(settings).toHaveCount(0);
    await expect(page.getByRole("heading", { name: "Manage Synthetic dashboard trip" })).toHaveCount(0);
  } finally {
    release();
  }
});

for (const source of ["trip", "members"]) {
  for (const status of [0, 401, 403, 503]) {
    test(`dashboard preserves a ${status} refresh failure after a protected ${source} 404`, async ({ page }) => {
      const state = await dashboard(page, trip());
      await open(page);
      await expect(page.getByRole("link", { name: "Synthetic dashboard trip" })).toBeVisible();
      if (source === "trip") state.inaccessible = true;
      else state.memberStatus = 404;
      state.dashboardStatus = status;
      await page.getByRole("button", { name: "Manage" }).click();
      if (status === 401) {
        await expect(page.getByText("You need to sign in to view your trips.")).toBeVisible();
        await expect(page.getByRole("link", { name: "Sign in with an invitation" })).toBeVisible();
      } else if (status === 403) {
        await expect(page.getByRole("alert")).toHaveText("Dashboard access is unavailable.");
      } else {
        await expect(page.getByRole("heading", { name: "Travel is unavailable" })).toBeVisible();
        await expect(page.getByText(status === 0 ? "Travel is unavailable. Please try again." : "Dashboard is temporarily unavailable. Retry shortly.")).toBeVisible();
        await expect(page.getByRole("button", { name: "Try again" })).toBeVisible();
      }
      await expect(page.getByText("This trip is unavailable or is no longer shared with you.")).toHaveCount(0);
      await expect(page.getByRole("button", { name: "Archive trip" })).toHaveCount(0);
      expect(state.calls.filter(call => call.path === "/api/v1/trips/dashboard")).toHaveLength(2);
      if (source === "trip") expect(state.calls.filter(call => call.path === `/api/v1/trips/${tripId}/members`)).toHaveLength(0);
      else expect(state.calls.filter(call => call.path === `/api/v1/trips/${tripId}/members`)).toHaveLength(1);
    });
  }
}

for (const source of ["trip", "members", "lifecycle"]) {
  test(`dashboard ignores a delayed ${source} 404 from a previously selected trip`, async ({ page }) => {
    const state = await dashboard(page, trip());
    state.otherTrip = { ...trip("Synthetic second trip", "synthetic-second"), id: secondTripId };
    await open(page);
    let release;
    const held = { wait: new Promise(resolve => { release = resolve; }), status: 404 };
    const gates = source === "trip" ? state.heldTrips : source === "members" ? state.heldMembers : state.heldLifecycle;
    gates.set(tripId, held);
    await page.getByRole("listitem").filter({ has: page.getByRole("link", { name: "Synthetic dashboard trip" }) })
      .getByRole("button", { name: "Manage" }).click();
    const path = source === "trip" ? `/api/v1/trips/${tripId}` : source === "members" ? `/api/v1/trips/${tripId}/members` : `/api/v1/trips/${tripId}/archive`;
    if (source === "lifecycle") {
      await expect(page.getByText("Synthetic dashboard member — owner")).toBeVisible();
      await page.getByRole("button", { name: "Archive trip" }).click();
    }
    await expect.poll(() => state.calls.some(call => call.path === path)).toBe(true);
    await page.getByRole("listitem").filter({ has: page.getByRole("link", { name: "Synthetic second trip" }) })
      .getByRole("button", { name: "Manage" }).click();
    await expect(page.getByText("Synthetic second member — owner")).toBeVisible();
    const response = page.waitForResponse(item => new URL(item.url()).pathname === path && item.status() === 404);
    release();
    await response;
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
    await expect(page.getByText("Manage Synthetic second trip")).toBeVisible();
    await expect(page.getByRole("link", { name: "Synthetic second trip" })).toBeVisible();
    await expect(page.getByText("Synthetic second member — owner")).toBeVisible();
    await expect(page.getByText("This trip is unavailable or is no longer shared with you.")).toHaveCount(0);
    await expect.poll(() => state.calls.filter(call => call.path === "/api/v1/trips/dashboard")).toHaveLength(1);
  });
}

for (const status of [401, 404]) {
  test(`dashboard preserves the ${status} refresh outcome when a stale lifecycle conflicts`, async ({ page }) => {
    const state = await dashboard(page, trip());
    await open(page);
    await page.getByRole("button", { name: "Manage" }).click();
    await expect(page.getByText("State: unscheduled · Your role: owner")).toBeVisible();
    state.trip = { ...state.trip, revision: 2 };
    state.conflict = true;
    state.afterConflict = status;
    await page.getByRole("button", { name: "Archive trip" }).click();
    if (status === 401) await expect(page.getByText("You need to sign in to view your trips.")).toBeVisible();
    else await expect(page.getByRole("alert")).toHaveText("This trip is unavailable or is no longer shared with you.");
    await expect(page.getByText("This trip changed. Review its current state before trying again.")).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Archive trip" })).toHaveCount(0);
    await expect(page.getByRole("link", { name: "Synthetic dashboard trip" })).toHaveCount(0);
  });
}
