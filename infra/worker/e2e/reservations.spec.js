import { test, expect } from "@playwright/test";

const id = "00000000-0000-0000-0000-000000000108";
const row = { id: "reservation", key: "manual-synthetic", title: "Synthetic hotel", category: "hotel", status: "unverified", sourceId: "source",
  sourceReference: "manual:reservation", sourceStatus: "unverified", sourceCheckedAt: null, sourceStale: false, revision: 1, editableStatus: true, confirmed: false,
  sourceUrl: "https://example.test/source" };
const imported = { ...row, id: "imported", key: "hotel", title: "Synthetic imported edit", sourceReference: "synthetic:hotel",
  sourceStatus: "confirmed", editableStatus: false, revision: 2, sourceUrl: "https://user:secret@example.test/path?token=private",
  original: { title: "Synthetic imported original", category: "hotel", status: "confirmed" } };

async function setup(page, role) {
  const state = { revision: 1 };
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: `${new URL(route.request().url()).origin}/` } } }));
  await page.route("**/api/v1/**", route => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    const json = (value, status = 200) => route.fulfill({ status, json: value });
    if (path === "/api/v1/auth/session") return json({ userId: "synthetic", csrfToken: "synthetic-csrf" });
    if (path === `/api/v1/trips/${id}`) return json({ id, title: "Synthetic trip", role });
    if (path === `/api/v1/trips/${id}/reservation-editor` && request.method() === "GET")
      return json({ reservations: [{ ...row, revision: state.revision }, imported], conflicts: [] });
    if (path === `/api/v1/trips/${id}/reservations` && request.method() === "POST")
      return json({ ...row, revision: ++state.revision }, 201);
    if (path === `/api/v1/trips/${id}/reservations/manual-synthetic` && request.method() === "PATCH") {
      if (request.postDataJSON().revision !== state.revision) return json({ error: { message: "Conflict" } }, 409);
      return json({ ...row, revision: ++state.revision });
    }
    if (path.endsWith("/itinerary")) return json({ itinerary: [] });
    if (path.endsWith("/messages")) return json({ messages: [], suggestions: [] });
    if (path.endsWith("/history")) return json({ history: [] });
    if (path.endsWith("/conflicts")) return json({ conflicts: [] });
    return json({}, 404);
  });
  await page.goto(`/trips/${id}`);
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
  await page.getByRole("button", { name: "Edit Synthetic hotel" }).click();
  await expect(page.getByText("Editing Synthetic hotel (revision 3).")).toBeVisible();
  await page.getByRole("button", { name: "Save reservation" }).click();
  await expect(page.getByText("Reservation metadata saved; the external booking was not changed.")).toBeVisible();
});
