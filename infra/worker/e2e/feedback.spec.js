import { test, expect } from "@playwright/test";

async function setup(page, enabled = true) {
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: "http://localhost:5181/" } } }));
  await page.route("**/api/v1/feedback", async route => {
    if (route.request().method() === "GET") return route.fulfill({ json: { enabled, siteKey: enabled ? "synthetic-site-key" : null } });
    return route.fulfill({ status: 201, json: { issueUrl: "https://github.com/Jamula/Travel/issues/42" } });
  });
  await page.addInitScript(() => {
    window.feedbackWidgetCount = 0;
    window.feedbackResets = [];
    window.turnstile = {
      render(element, options) { options.callback("synthetic.challenge-token"); return `widget-${++window.feedbackWidgetCount}`; },
      remove() {},
      reset(id) { window.feedbackResets.push(id); }
    };
  });
}

test("feedback is public, consent-gated, and creates a GitHub issue without private data", async ({ page }) => {
  await setup(page);
  await page.goto("/");
  await page.getByRole("button", { name: "Send feedback" }).click();
  const dialog = page.getByRole("dialog", { name: "Send feedback" });
  await expect(dialog).toBeVisible();
  const submit = dialog.getByRole("button", { name: "Submit feedback" });
  await expect(submit).toBeDisabled();
  await dialog.getByLabel("Feedback type").selectOption("Feature");
  await dialog.getByLabel("Feedback title", { exact: true }).fill("Synthetic feature");
  await dialog.getByLabel("Description and reproduction steps").fill("Synthetic feedback for a trip planning feature.");
  await expect(submit).toBeDisabled();
  await dialog.getByRole("checkbox").check();
  await expect(submit).toBeEnabled();
  const request = page.waitForRequest(value => value.url().endsWith("/api/v1/feedback") && value.method() === "POST");
  await submit.click();
  const payload = (await request).postDataJSON();
  expect(payload).toEqual({ kind: "Feature", title: "Synthetic feature", details: "Synthetic feedback for a trip planning feature.", token: "synthetic.challenge-token" });
  await expect(dialog.getByRole("link", { name: "View created GitHub issue" })).toHaveAttribute("href", "https://github.com/Jamula/Travel/issues/42");
  await dialog.getByRole("button", { name: "Close" }).click();
  await expect(dialog).toBeHidden();
  await expect(page.getByRole("button", { name: "Send feedback" })).toBeFocused();
});

test("MCP help explains explicit public feedback consent", async ({ page }) => {
  await setup(page);
  await page.goto("/help");
  await expect(page.getByText("travel.send_feedback", { exact: true })).toBeVisible();
  await expect(page.getByText("publish=true", { exact: true })).toBeVisible();
  await expect(page.getByText(/never includes trip data/)).toBeVisible();
});

test("unavailable feedback stays usable on mobile and offers GitHub directly", async ({ page }) => {
  await setup(page, false);
  await page.setViewportSize({ width: 375, height: 812 });
  await page.goto("/help");
  await page.getByRole("button", { name: "Send feedback" }).click();
  const dialog = page.getByRole("dialog");
  await expect(dialog.getByText(/In-app feedback is unavailable/)).toBeVisible();
  await expect(dialog.getByRole("link", { name: "Use GitHub directly until in-app submission is available" })).toHaveAttribute("href", "https://github.com/Jamula/Travel/issues/new");
  await dialog.getByLabel("Feedback title", { exact: true }).fill("Keep this text");
  await page.keyboard.press("Escape");
  await page.getByRole("button", { name: "Send feedback" }).click();
  await expect(dialog.getByLabel("Feedback title", { exact: true })).toHaveValue("Keep this text");
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
});

test("failed feedback preserves entered text and resets verification", async ({ page }) => {
  await setup(page);
  await page.route("**/api/v1/feedback", route => route.request().method() === "POST"
    ? route.fulfill({ status: 502, json: { error: "Issue creation is unavailable. Your text is still here; try again." } })
    : route.fulfill({ json: { enabled: true, siteKey: "synthetic-site-key" } }));
  await page.goto("/");
  await page.getByRole("button", { name: "Send feedback" }).click();
  const dialog = page.getByRole("dialog");
  await dialog.getByLabel("Feedback title", { exact: true }).fill("Preserve this title");
  await dialog.getByLabel("Description and reproduction steps").fill("This synthetic text must remain after failure.");
  await dialog.getByRole("checkbox").check();
  await dialog.getByRole("button", { name: "Submit feedback" }).click();
  await expect(dialog.getByText(/Issue creation is unavailable/)).toBeVisible();
  await expect(dialog.getByRole("link", { name: "Use GitHub directly if submission keeps failing" })).toHaveAttribute("href", "https://github.com/Jamula/Travel/issues/new");
  await expect(dialog.getByLabel("Feedback title", { exact: true })).toHaveValue("Preserve this title");
  await dialog.getByRole("button", { name: "Submit feedback" }).click();
  await expect(dialog.getByText("Complete the spam prevention challenge before submitting.")).toBeVisible();
});

test("reopening feedback ignores an older pending availability request", async ({ page }) => {
  await setup(page);
  let release;
  let requests = 0;
  const pending = new Promise(resolve => { release = resolve; });
  await page.route("**/api/v1/feedback", async route => {
    requests++;
    if (requests === 1) await pending;
    await route.fulfill({ json: { enabled: true, siteKey: "synthetic-site-key" } });
  });
  await page.goto("/");
  await page.getByRole("button", { name: "Send feedback" }).click();
  await expect.poll(() => requests).toBe(1);
  const dialog = page.getByRole("dialog");
  await dialog.getByRole("button", { name: "Close" }).click();
  await page.getByRole("button", { name: "Send feedback" }).click();
  await expect.poll(() => requests).toBe(2);
  await dialog.getByLabel("Feedback title", { exact: true }).fill("Current opening");
  await dialog.getByLabel("Description and reproduction steps").fill("Current opening must remain usable.");
  await dialog.getByRole("checkbox").check();
  await expect(dialog.getByRole("button", { name: "Submit feedback" })).toBeEnabled();
  const stale = page.waitForResponse(response => response.url().endsWith("/api/v1/feedback") && response.request().method() === "GET");
  release();
  await stale;
  await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
  await expect(dialog.getByRole("button", { name: "Submit feedback" })).toBeEnabled();
  await expect(dialog.getByText(/In-app feedback is unavailable/)).toHaveCount(0);
});

test("an older submission cannot reset verification in a reopened dialog", async ({ page }) => {
  await setup(page);
  let release;
  let submissions = 0;
  const pending = new Promise(resolve => { release = resolve; });
  await page.route("**/api/v1/feedback", async route => {
    if (route.request().method() === "GET") return route.fulfill({ json: { enabled: true, siteKey: "synthetic-site-key" } });
    submissions++;
    if (submissions === 1) {
      await pending;
      return route.fulfill({ status: 502, json: { error: "Older submission failed." } });
    }
    return route.fulfill({ status: 201, json: { issueUrl: "https://github.com/Jamula/Travel/issues/43" } });
  });
  await page.goto("/");
  await page.getByRole("button", { name: "Send feedback" }).click();
  const dialog = page.getByRole("dialog");
  await dialog.getByLabel("Feedback title", { exact: true }).fill("Current opening");
  await dialog.getByLabel("Description and reproduction steps").fill("Current opening must keep its verification.");
  await dialog.getByRole("checkbox").check();
  await dialog.getByRole("button", { name: "Submit feedback" }).click();
  await expect.poll(() => submissions).toBe(1);
  await dialog.getByRole("button", { name: "Close" }).click();
  await page.getByRole("button", { name: "Send feedback" }).click();
  await expect.poll(() => page.evaluate(() => window.feedbackWidgetCount)).toBe(2);
  await expect(dialog.getByRole("button", { name: "Submit feedback" })).toBeEnabled();
  const stale = page.waitForResponse(response => response.url().endsWith("/api/v1/feedback") && response.request().method() === "POST");
  release();
  await stale;
  await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
  expect(await page.evaluate(() => window.feedbackResets)).not.toContain("widget-2");
  await expect(dialog.getByText("Older submission failed.")).toHaveCount(0);
  await dialog.getByRole("button", { name: "Submit feedback" }).click();
  await expect(dialog.getByRole("link", { name: "View created GitHub issue" })).toHaveAttribute("href", "https://github.com/Jamula/Travel/issues/43");
});
