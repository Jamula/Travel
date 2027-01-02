import { test, expect } from "@playwright/test";

test.describe.configure({ timeout: 90_000 });

const id = "00000000-0000-0000-0000-000000000108";
const row = { id: "reservation", key: "manual-synthetic", title: "Synthetic hotel", category: "hotel", status: "unverified", sourceId: "source",
  sourceReference: "manual:reservation", sourceStatus: "unverified", sourceCheckedAt: null, sourceStale: false, revision: 1, editableStatus: true, confirmed: false,
  sourceUrl: "https://example.test/source" };
const imported = { ...row, id: "imported", key: "hotel", title: "Synthetic imported edit", sourceReference: "synthetic:hotel",
  sourceStatus: "confirmed", editableStatus: false, revision: 2, sourceUrl: "https://user:secret@example.test/path?token=private",
  original: { title: "Synthetic imported original", category: "hotel", status: "confirmed" } };

async function setup(page, role) {
  const state = { revision: 1, requests: [], creates: [], createdRows: [], listStatus: 200, mutationStatus: 200, sessionStatus: 200, tripStatus: 200 };
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: `${new URL(route.request().url()).origin}/` } } }));
  await page.route("**/api/v1/**", async route => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    const json = (value, status = 200) => route.fulfill({ status, json: value });
    if (path === "/api/v1/auth/session") return state.sessionStatus === 200
      ? json({ userId: "synthetic", csrfToken: "synthetic-csrf" }) : json({ error: { message: "A valid session is required." } }, state.sessionStatus);
    if (path === `/api/v1/trips/${id}`) return state.tripStatus === 200
      ? json({ id, title: "Synthetic trip", role }) : json({ error: { message: "Trip unavailable." } }, state.tripStatus);
    if (path === `/api/v1/trips/${id}/reservation-editor` && request.method() === "GET") {
      if (state.listStatus !== 200) return json({ error: { message: "Reservation access denied." } }, state.listStatus);
      if (state.unreadableList) return json({ reservations: [] });
      if (state.malformedRow) return json({ reservations: [{ ...row, sourceReference: null }], conflicts: [] });
      return json({ reservations: [{ ...row, revision: state.revision }, imported, ...state.createdRows], conflicts: [] });
    }
    if (path === `/api/v1/trips/${id}/reservations` && request.method() === "POST") {
      const body = request.postDataJSON();
      state.requests.push(body);
      if (state.mutationStatus !== 200) return json({ error: { message: "Reservation access denied." } }, state.mutationStatus);
      const prior = state.creates.find(item => item.token === body.idempotencyKey);
      if (prior) return prior.result.title === body.title && prior.result.category === body.category ? json(prior.result, 201) : json({ error: { message: "Conflict" } }, 409);
      const result = { ...row, id: "added", key: "manual-added", title: body.title, category: body.category, revision: 1 };
      state.creates.push({ token: body.idempotencyKey, result });
      state.createdRows.push(result);
      ++state.revision;
      if (state.unreadableCreate) { state.unreadableCreate = false; return route.fulfill({ status: 201, contentType: "application/json", body: "invalid" }); }
      return json(result, 201);
    }
    if (path === `/api/v1/trips/${id}/reservations/manual-synthetic` && request.method() === "PATCH") {
      if (state.mutationStatus !== 200) return json({ error: { message: "Reservation access denied." } }, state.mutationStatus);
      if (request.postDataJSON().revision !== state.revision) return json({ error: { message: "Conflict" } }, 409);
      if (state.holdPatch) { state.patchStarted?.(); await state.patchGate; }
      if (state.unreadablePatch) return route.fulfill({ status: 200, contentType: "application/json", body: "invalid" });
      return json({ ...row, revision: ++state.revision });
    }
    if (path.endsWith("/itinerary")) return json({ itinerary: [] });
    if (path.endsWith("/readiness")) return json({ tripId: id, entryStatus: "unverified", entryEligibility: "unverified", sourceStatus: "unverified", suitableOptions: [], transferBuffers: [] });
    if (path.endsWith("/documents")) return json({ documents: [] });
    if (path.endsWith("/messages")) return json({ messages: [], suggestions: [] });
    if (path.endsWith("/history")) return json({ history: [] });
    if (path.endsWith("/conflicts")) return json({ conflicts: [] });
    return json({}, 404);
  });
  await page.goto(`/trips/${id}`);
  await expect(page.getByRole("heading", { name: "Reservations" })).toBeVisible({ timeout: 45_000 });
  return state;
}

test("viewer sees unverified provenance but no reservation mutation", async ({ page }) => {
  await setup(page, "viewer");
  await expect(page.getByRole("heading", { name: "Reservations" })).toBeVisible();
  await expect(page.getByText("Synthetic hotel", { exact: true })).toBeVisible();
  await expect(page.getByText("Source: manual:reservation", { exact: false })).toBeVisible();
  await expect(page.getByText("Freshness not recorded", { exact: false }).first()).toBeVisible();
  await expect(page.getByRole("link", { name: "Open source (new tab)" })).toHaveCount(1);
  await expect(page.getByRole("link", { name: "Open source (new tab)" })).toHaveAttribute("href", "https://example.test/source");
  await page.getByText("Original imported metadata for Synthetic imported edit", { exact: true }).click();
  await expect(page.getByText("Synthetic imported original — hotel — confirmed", { exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Edit Synthetic hotel" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Add reservation" })).toHaveCount(0);
});

test("editor can add and edit metadata and receives a visible conflict", async ({ page }) => {
  const state = await setup(page, "editor");
  await expect(page.getByRole("button", { name: "Edit Synthetic hotel" })).toBeVisible();
  await page.getByText("Add a reservation", { exact: true }).click();
  await page.getByLabel("Title", { exact: true }).fill("Synthetic added");
  await page.getByLabel("Category", { exact: true }).fill("hotel");
  await page.getByRole("button", { name: "Add reservation" }).click();
  await expect(page.getByText("Reservation metadata added; it is not a booking.")).toBeVisible();
  await page.getByRole("button", { name: "Edit Synthetic hotel" }).click();
  await expect(page.getByText("Editing Synthetic hotel (revision 2).")).toBeVisible();
  await page.getByLabel("Title", { exact: true }).fill("Synthetic edit");
  state.revision = 3;
  await page.getByRole("button", { name: "Save reservation" }).click();
  await expect(page.getByText("Conflict: refresh to see the latest revision before editing again. No change was overwritten.")).toBeVisible();
  await page.getByRole("button", { name: "Refresh reservations" }).click();
  await expect(page.getByText("Conflict: refresh to see the latest revision before editing again. No change was overwritten.")).toHaveCount(0);
  await expect(page.getByText("Editing Synthetic hotel (revision 2).")).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Save reservation" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Cancel edit" })).toHaveCount(0);
  await expect(page.getByLabel("Title", { exact: true })).toHaveValue("");
  await expect(page.getByLabel("Category", { exact: true })).toHaveValue("");
  await page.getByRole("button", { name: "Edit Synthetic hotel" }).click();
  await expect(page.getByText("Editing Synthetic hotel (revision 3).")).toBeVisible();
  await page.getByRole("button", { name: "Save reservation" }).click();
  await expect(page.getByText("Reservation metadata saved; the external booking was not changed.")).toBeVisible();
});

for (const [operation, status] of [["refresh", 401], ["refresh", 404], ["edit", 401], ["edit", 404], ["add", 401], ["add", 404]]) {
  test(`a reservation ${operation} ${status} invalidates the trip and clears private drafts`, async ({ page }) => {
    const state = await setup(page, "editor");
    await expect(page.getByText("Your trip role: editor")).toBeVisible();
    await expect(page.getByText("Synthetic hotel", { exact: true })).toBeVisible();
    await page.getByRole("button", { name: "Save approved itinerary for offline use" }).click();
    await expect(page.getByRole("button", { name: "Remove offline data and queued changes" })).toBeVisible();
    if (operation !== "add") await page.getByRole("button", { name: "Edit Synthetic hotel" }).click();
    else await page.getByText("Add a reservation", { exact: true }).click();
    await page.getByLabel("Title", { exact: true }).fill("Synthetic revoked draft");
    await page.getByLabel("Category", { exact: true }).fill("hotel");
    if (status === 401) state.sessionStatus = 401;
    if (status === 404) state.tripStatus = 404;
    if (operation === "refresh") state.listStatus = status;
    else state.mutationStatus = status;
    await page.getByRole("button", { name: operation === "refresh" ? "Refresh reservations" : operation === "edit" ? "Save reservation" : "Add reservation" }).click();
    await expect(page.getByText(status === 401 ? "You need to sign in to view this trip." : "This trip is unavailable or could not be found.")).toBeVisible();
    await expect(page.getByText("Synthetic hotel", { exact: true })).toHaveCount(0);
    await expect(page.getByText("Synthetic revoked draft", { exact: true })).toHaveCount(0);
    await expect(page.getByText("Your trip role: editor")).toHaveCount(0);
    await expect(page.getByRole("heading", { name: "Reservations" })).toHaveCount(0);
    await expect(page.getByRole("heading", { name: "Offline access" })).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Remove offline data and queued changes" })).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Send", exact: true })).toHaveCount(0);
    await expect.poll(() => page.evaluate(async trip => (await window.Travel.itinerary(trip)) ?? null, id)).toBeNull();
    if (status === 401) await expect(page.getByRole("link", { name: "Sign in with an invitation" })).toBeVisible();
  });
}

test("pending save disables edits and cancellation without losing the selected draft", async ({ page }) => {
  const state = await setup(page, "editor");
  const started = new Promise(resolve => { state.patchStarted = resolve; });
  state.patchGate = new Promise(resolve => { state.releasePatch = resolve; });
  state.holdPatch = true;
  await page.getByRole("button", { name: "Edit Synthetic hotel" }).click();
  await page.getByLabel("Title", { exact: true }).fill("Synthetic pending");
  await page.getByRole("button", { name: "Save reservation" }).click();
  await started;
  await expect(page.getByLabel("Title", { exact: true })).toBeDisabled();
  await expect(page.getByLabel("Category", { exact: true })).toBeDisabled();
  await expect(page.getByRole("button", { name: "Cancel edit" })).toBeDisabled();
  await expect(page.getByRole("button", { name: "Edit Synthetic imported edit" })).toBeDisabled();
  await expect(page.getByRole("button", { name: "Refresh reservations" })).toBeDisabled();
  await page.getByRole("button", { name: "Edit Synthetic imported edit" }).evaluate(button => button.click());
  await expect(page.getByText("Editing Synthetic hotel (revision 1).")).toBeVisible();
  state.releasePatch();
  await expect(page.getByText("Reservation metadata saved; the external booking was not changed.")).toBeVisible();
});

test("unreadable reservation data keeps the draft and displays an alert", async ({ page }) => {
  const state = await setup(page, "editor");
  await expect(page.getByRole("button", { name: "Edit Synthetic hotel" })).toBeVisible();
  await page.getByRole("button", { name: "Edit Synthetic hotel" }).click();
  await page.getByLabel("Title", { exact: true }).fill("Synthetic refresh draft");
  state.unreadableList = true;
  await page.getByRole("button", { name: "Refresh reservations" }).click();
  await expect(page.getByRole("region", { name: "Reservations" }).getByRole("alert")).toHaveText("The service returned an unreadable response.");
  await expect(page.getByLabel("Title", { exact: true })).toHaveValue("Synthetic refresh draft");
  await expect(page.getByRole("button", { name: "Cancel edit" })).toBeVisible();
  state.unreadableList = false;
  state.malformedRow = true;
  await page.getByRole("button", { name: "Refresh reservations" }).click();
  await expect(page.getByRole("region", { name: "Reservations" }).getByRole("alert")).toHaveText("The service returned an unreadable response.");
  await expect(page.getByLabel("Title", { exact: true })).toHaveValue("Synthetic refresh draft");
  await expect(page.getByRole("button", { name: "Cancel edit" })).toBeVisible();
  state.malformedRow = false;
  await page.getByRole("button", { name: "Refresh reservations" }).click();
  await expect(page.getByLabel("Title", { exact: true })).toHaveValue("");
  await page.getByRole("button", { name: "Edit Synthetic hotel" }).click();
  await page.getByLabel("Title", { exact: true }).fill("Synthetic retained");
  state.unreadablePatch = true;
  await page.getByRole("button", { name: "Save reservation" }).click();
  await expect(page.getByRole("status")).toHaveText("The service returned an unreadable response.");
  await expect(page.getByLabel("Title", { exact: true })).toHaveValue("Synthetic retained");
  await expect(page.getByText("Editing Synthetic hotel (revision 1).")).toBeVisible();
  state.unreadablePatch = false;
  await page.getByRole("button", { name: "Save reservation" }).click();
  await expect(page.getByText("Reservation metadata saved; the external booking was not changed.")).toBeVisible();
});

test("an unreadable committed create retains its token through refresh and retries without a duplicate", async ({ page }) => {
  const state = await setup(page, "editor");
  state.unreadableCreate = true;
  await page.getByText("Add a reservation", { exact: true }).click();
  await page.getByLabel("Title", { exact: true }).fill("Synthetic retry");
  await page.getByLabel("Category", { exact: true }).fill("hotel");
  await page.getByRole("button", { name: "Add reservation" }).click();
  await expect(page.getByRole("status")).toHaveText("The service returned an unreadable response.");
  await expect(page.getByLabel("Title", { exact: true })).toHaveValue("Synthetic retry");
  expect(state.requests).toHaveLength(1);
  expect(state.requests[0].idempotencyKey).toMatch(/^[a-f0-9-]{36}$/);
  expect(state.requests[0]).not.toHaveProperty("key");
  await page.getByRole("button", { name: "Refresh reservations" }).click();
  await expect(page.getByLabel("Title", { exact: true })).toHaveValue("Synthetic retry");
  await page.getByLabel("Title", { exact: true }).fill("Synthetic changed after uncertainty");
  await page.getByRole("button", { name: "Add reservation" }).click();
  await expect(page.getByText("Conflict: no reservation was added by this retry. Restore the original draft to retry, or cancel this add to start another reservation.")).toBeVisible();
  await expect(page.getByLabel("Title", { exact: true })).toHaveValue("Synthetic changed after uncertainty");
  await page.getByLabel("Title", { exact: true }).fill("Synthetic retry");
  await page.getByRole("button", { name: "Add reservation" }).click();
  await expect(page.getByText("Reservation metadata added; it is not a booking.")).toBeVisible();
  expect(state.requests).toHaveLength(3);
  expect(state.requests[1].idempotencyKey).toBe(state.requests[0].idempotencyKey);
  expect(state.requests[2].idempotencyKey).toBe(state.requests[0].idempotencyKey);
  expect(state.creates).toHaveLength(1);
  expect(state.createdRows).toHaveLength(1);
  await expect(page.getByRole("button", { name: "Cancel add" })).toHaveCount(0);
  await page.getByLabel("Title", { exact: true }).fill("Synthetic next");
  await page.getByLabel("Category", { exact: true }).fill("hotel");
  await page.getByRole("button", { name: "Add reservation" }).click();
  await expect(page.getByText("Reservation metadata added; it is not a booking.")).toBeVisible();
  expect(state.requests[3].idempotencyKey).not.toBe(state.requests[0].idempotencyKey);
});
