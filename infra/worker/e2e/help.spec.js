import { test, expect } from "@playwright/test";

test("a failed MCP grant keeps the existing token and revoke action", async ({ page }) => {
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: "http://localhost:5181/" } } }));
  await page.route("**/api/v1/auth/session", route => route.fulfill({ json: { userId: "synthetic-user", sessionId: "synthetic-session", isOwner: true, csrfToken: "synthetic-csrf" } }));
  await page.route("**/api/v1/trips", route => route.fulfill({ json: { trips: [{ id: "synthetic-trip", title: "Synthetic trip", role: "owner" }] } }));
  let attempts = 0;
  await page.route("**/api/v1/mcp/authorizations", route => {
    attempts++;
    return attempts === 1
      ? route.fulfill({ status: 201, json: { id: "grant-one", token: "synthetic-token", tripId: "synthetic-trip", scope: "read", expiresAt: "2027-01-01T00:00:00Z" } })
      : route.fulfill({ status: 503, json: { error: { code: "unavailable", message: "Grant unavailable." } } });
  });
  await page.goto("/help");
  await page.getByRole("button", { name: "Create MCP token" }).click();
  await expect(page.getByLabel("MCP token", { exact: true })).toHaveValue("synthetic-token");
  await page.getByRole("button", { name: "Create MCP token" }).click();
  await expect(page.getByText("Grant unavailable.")).toBeVisible();
  await expect(page.getByLabel("MCP token", { exact: true })).toHaveValue("synthetic-token");
  await expect(page.getByRole("button", { name: "Revoke this token" })).toBeVisible();
});
