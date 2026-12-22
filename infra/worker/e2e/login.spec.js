import { test, expect } from "@playwright/test";

test("bootstrap denial preserves the key and explains recovery for an existing owner", async ({ page }) => {
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: new URL(test.info().project.use.baseURL).origin + "/" } } }));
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

test("external sign-in is opt-in and its controls are named and keyboard reachable", async ({ page }) => {
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: "http://localhost:5180/" } } }));
  await page.route("**/api/v1/auth/session", route => route.fulfill({ status: 200, json: { userId: "synthetic", csrfToken: "synthetic-csrf", isOwner: false } }));
  await page.route("**/api/v1/auth/oidc", route => route.fulfill({ json: { enabled: true, provider: "oidc" } }));
  await page.route("**/api/v1/auth/external-identities", route => route.fulfill({ json: { identities: [] } }));
  await page.route("**/api/v1/auth/oidc/link/oidc", route => route.fulfill({ json: { url: "https://id.travel.test/authorize" } }));
  await page.route("https://id.travel.test/**", route => route.fulfill({ contentType: "text/html", body: "<h1>Synthetic provider</h1>" }));
  await page.setViewportSize({ width: 375, height: 812 });
  await page.goto("/login");
  const button = page.getByRole("button", { name: "Link external sign-in" });
  await expect(button).toBeVisible();
  await expect(page.getByText("Link external accounts to this existing Travel account. Linking or unlinking does not change trip access.")).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
  await page.getByRole("button", { name: "Sign out" }).focus();
  await page.keyboard.press("Tab");
  await expect(button).toBeFocused();
  await page.keyboard.press("Enter");
  await expect(page.getByRole("heading", { name: "Synthetic provider" })).toBeVisible();
});

test("multiple external providers are selectable without exposing provider secrets", async ({ page }) => {
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: "http://localhost:5180/" } } }));
  await page.route("**/api/v1/auth/session", route => route.fulfill({ status: 200, json: { userId: "synthetic", csrfToken: "synthetic-csrf", isOwner: false } }));
  await page.route("**/api/v1/auth/oidc", route => route.fulfill({ json: { enabled: true, providers: [{ id: "microsoft", name: "Microsoft / Hotmail" }, { id: "google", name: "Google / Gmail" }, { id: "meta", name: "Meta" }] } }));
  await page.route("**/api/v1/auth/external-identities", route => route.fulfill({ json: { identities: [{ provider: "google" }] } }));
  let selected = "";
  await page.route("**/api/v1/auth/oidc/link/*", route => {
    selected = new URL(route.request().url()).pathname.split("/").at(-1);
    return route.fulfill({ json: { url: "https://id.travel.test/authorize" } });
  });
  await page.route("https://id.travel.test/**", route => route.fulfill({ contentType: "text/html", body: "<h1>Synthetic provider</h1>" }));
  await page.goto("/login");
  await expect(page.getByText("Google / Gmail is linked.")).toBeVisible();
  await expect(page.getByRole("button", { name: "Unlink Google / Gmail" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Link Meta" })).toBeVisible();
  await page.getByRole("button", { name: "Link Microsoft / Hotmail" }).click();
  await expect(page.getByRole("heading", { name: "Synthetic provider" })).toBeVisible();
  expect(selected).toBe("microsoft");
});

test("a revoked session clears previously opted-in trip data before showing the sign-in state", async ({ page }) => {
  const trip = "00000000-0000-0000-0000-000000000001";
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: "http://localhost:5180/" } } }));
  await page.route("**/api/v1/auth/session", route => route.fulfill({ status: 401, json: { error: { code: "unauthorized", message: "A valid session is required." } } }));
  await page.goto("/");
  await page.waitForFunction(() => Boolean(window.Travel));
  await page.evaluate(async trip => {
    await window.Travel.saveItinerary("synthetic", trip, [{ title: "Private offline sentinel" }]);
  }, trip);
  await page.goto(`/trips/${trip}`);
  await expect(page.getByText("You need to sign in to view this trip.")).toBeVisible();
  await expect(page.getByText("Private offline sentinel")).toHaveCount(0);
  await expect.poll(() => page.evaluate(trip => window.Travel.itinerary(trip), trip)).toBeNull();
});
