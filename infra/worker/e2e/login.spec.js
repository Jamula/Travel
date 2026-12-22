import { test, expect } from "@playwright/test";

test("bootstrap denial preserves the key and explains recovery for an existing owner", async ({ page }) => {
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: "http://localhost:5181/" } } }));
  await page.route("**/api/v1/auth/session", route => route.fulfill({ status: 401, json: { error: { code: "unauthorized", message: "A valid session is required." } } }));
  let status = 403;
  await page.route("**/api/v1/auth/bootstrap", route => route.fulfill({
    status,
    json: { error: { code: status === 403 ? "forbidden" : "conflict", message: "The operation is not permitted." } },
  }));
  await page.goto("/login");
  await page.getByText("First owner setup", { exact: true }).click();
  await page.getByLabel("Owner display name").fill("Synthetic owner");
  await page.getByLabel("Bootstrap key").fill("synthetic-bootstrap-key");
  await page.getByRole("button", { name: "Bootstrap owner" }).click();
  await expect(page.getByRole("alert")).toContainText("Check the administrator-provided key");
  await expect(page.getByLabel("Bootstrap key")).toHaveValue("synthetic-bootstrap-key");
  status = 409;
  await page.getByRole("button", { name: "Bootstrap owner" }).click();
  await expect(page.getByRole("alert")).toContainText("An owner is already configured");
  await expect(page.getByText("Recover owner access", { exact: true })).toBeVisible();
});
