import { test, expect } from "@playwright/test";

const key = "synthetic-playwright-bootstrap-key-0001";

test("first owner can bootstrap, create a trip and invite a family member", async ({ browser }) => {
  const owner = await browser.newContext();
  const guest = await browser.newContext();
  const page = await owner.newPage();
  const member = await guest.newPage();
  const failures = [];
  for (const context of [owner, guest]) {
    await context.route("**/appsettings.Development.json", route => route.fulfill({
      json: { Travel: { ApiUrl: "http://localhost:5180/" } },
    }));
  }
  page.on("pageerror", error => failures.push(error.message));
  page.on("response", response => {
    if (response.url().includes("/api/") && response.status() >= 500) failures.push(`${response.status()} ${response.url()}`);
  });

  await page.goto("http://localhost:5181/trips");
  await expect(page.getByText("You need to sign in to view your trips.")).toBeVisible();
  await page.getByRole("link", { name: "Sign in with an invitation" }).click();
  await expect(page.getByRole("heading", { name: "Family access" })).toBeVisible();
  await page.getByText("First owner setup").click();
  await page.getByLabel("Owner display name").fill("Playwright owner");
  await page.getByLabel("Bootstrap key").fill(key);
  await page.getByRole("button", { name: "Bootstrap owner" }).click();
  await expect(page.getByText("Save this recovery token now in a secure location. It is shown only once.")).toBeVisible();
  await expect(page.getByText("You are signed in.")).toBeVisible();
  await page.getByRole("link", { name: "View your trips" }).click();
  await expect(page.getByRole("heading", { name: "Your trips" })).toBeVisible();
  await expect(page.getByText("Family travel")).toBeVisible();
  await page.getByText("Create a trip", { exact: true }).click();
  await page.getByLabel("Title", { exact: true }).fill("Playwright family trip");
  await page.getByLabel("Short link slug").fill("playwright-family");
  await page.getByLabel("Start date", { exact: true }).fill("2027-04-02");
  await page.getByLabel("End date", { exact: true }).fill("2027-04-04");
  await page.getByRole("button", { name: "Create trip" }).click();
  await expect(page.getByRole("link", { name: "Playwright family trip" })).toBeVisible();

  await page.getByRole("link", { name: "Family access" }).click();
  await expect(page.getByText("You are signed in.")).toBeVisible();
  await page.getByLabel("Trip", { exact: true }).selectOption({ label: "Playwright family trip" });
  await page.getByRole("button", { name: "Create invitation" }).click();
  await expect(page.getByText("Share this invitation only with the intended family member. It is single-use.")).toBeVisible();
  const invitation = await page.getByRole("link", { name: "Invitation link" }).getAttribute("href");
  expect(invitation).toBeTruthy();

  await member.goto(invitation);
  await expect(member.getByRole("heading", { name: "Family access" })).toBeVisible();
  await member.getByLabel("Display name", { exact: true }).fill("Playwright guest");
  await member.getByRole("button", { name: "Accept invitation" }).click();
  await expect(member.getByRole("heading", { name: "Playwright family trip" })).toBeVisible();
  await expect(member.getByText("Your trip role: viewer")).toBeVisible();
  expect(failures).toEqual([]);
  await owner.close();
  await guest.close();
});
