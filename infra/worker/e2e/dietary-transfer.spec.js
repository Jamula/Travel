import { test, expect } from "@playwright/test";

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
  const state = { readiness: initial, status: 200, offline: false, calls: [] };
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: baseURL } } }));
  await page.route("**/api/v1/**", route => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    state.calls.push([path, request.method()]);
    const json = (value, status = 200) => route.fulfill({ status, json: value });
    if (path === "/api/v1/auth/session") return json({ userId: "synthetic-user", csrfToken: "synthetic-csrf" });
    if (path === `/api/v1/trips/${trip}`) return json({ id: trip, title: "Synthetic readiness trip", role });
    if (path === `/api/v1/trips/${trip}/readiness`) return state.offline ? route.abort("internetdisconnected") : json(state.readiness, state.status);
    if (path.endsWith("/itinerary")) return json({ itinerary: [] });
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
    await expect(section.getByRole("link", { name: "View source" })).toHaveAttribute("href", "https://example.test/dietary");
    await expect(section.locator("a[href^='javascript:']")).toHaveCount(0);
    await expect(section.getByRole("button")).toHaveCount(0);
    expect(state.calls.filter(([path]) => path.endsWith("/readiness"))).toEqual([[`/api/v1/trips/${trip}/readiness`, "GET"]]);
  });
}

test("missing evidence is explicit and failed requests can retry", async ({ page, baseURL }) => {
  const state = await setup(page, "viewer", { ...readiness, suitableOptions: [], dietaryStatus: "unverified", dietaryEvidenceStatus: "unverified", transferBuffers: [] }, baseURL);
  await page.goto(`/trips/${trip}`);
  const section = page.getByRole("region", { name: "Dietary and transfer options" });
  await expect(section.getByText("No suitable dietary options are verified for this trip.")).toBeVisible();
  await expect(section.getByText("No transfer buffer evidence is available.")).toBeVisible();
  await page.reload();
  await expect(section.getByText("No transfer buffer evidence is available.")).toBeVisible();
  state.status = 503;
  await page.reload();
  await expect(section.getByRole("alert")).toContainText("could not be loaded");
  state.status = 200;
  state.offline = true;
  await page.reload();
  await expect(section.getByText("Dietary and transfer options are unavailable offline. Reconnect to check their evidence.")).toBeVisible();
  await expect(section.getByText("Synthetic vegetarian option")).toHaveCount(0);
  state.offline = false;
  state.status = 200;
  await page.reload();
  await expect(section.getByText("No transfer buffer evidence is available.")).toBeVisible();
  state.status = 503;
  await page.reload();
  await expect(section.getByRole("button", { name: "Retry dietary and transfer options" })).toBeVisible();
  state.status = 200;
  await section.getByRole("button", { name: "Retry dietary and transfer options" }).click();
  await expect(section.getByText("No transfer buffer evidence is available.")).toBeVisible();
});
