import { test, expect } from "@playwright/test";

test("home and anonymous trips stay usable across desktop and mobile", async ({ page }) => {
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: "http://localhost:5180/" } } }));
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto("/");
  await expect(page.getByRole("heading", { name: /Plan together\.\s*Travel smarter\./ })).toBeVisible();
  await expect(page.getByRole("navigation").getByRole("link", { name: "Home" })).toHaveAttribute("aria-current", "page");
  await expect(page.locator(".route-art")).toBeVisible();

  await page.setViewportSize({ width: 375, height: 812 });
  await expect(page.getByRole("heading", { name: /Plan together\.\s*Travel smarter\./ })).toBeVisible();
  await expect(page.locator(".route-art")).toBeHidden();
  await expect(page.getByRole("link", { name: "Traveler access" }).first()).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);

  await page.goto("/trips");
  await expect(page.getByRole("heading", { name: "A place for your travel plans" })).toBeVisible();
  await expect(page.getByRole("link", { name: "Sign in with an invitation" })).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
});

test("unavailable trips show recovery instead of an editable dashboard", async ({ page }) => {
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: "http://localhost:5180/" } } }));
  await page.route("**/api/v1/trips/dashboard", route => route.fulfill({
    status: 503, json: { error: { code: "unavailable", message: "The data service is unavailable." } },
  }));
  await page.goto("/trips");
  await expect(page.getByRole("heading", { name: "Travel is unavailable" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Try again" })).toBeVisible();
  await expect(page.getByText("Create a trip", { exact: true })).toHaveCount(0);
});
