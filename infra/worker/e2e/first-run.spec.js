import { test, expect } from "@playwright/test";
import { appendFile, readFile } from "node:fs/promises";

const key = "synthetic-playwright-bootstrap-key-0001";
const api = "http://localhost:5180";
const origin = "http://localhost:5181";
let recoveryToken;
let owner;
let mcp;

test.describe.configure({ mode: "serial" });

function sessionFrom(response, body) {
  const cookie = response.headers()["set-cookie"] ?? "";
  const session = cookie.match(/__Host-travel_session=([^;]+)/)?.[1];
  return { body, cookie: session ? `__Host-travel_session=${session}; __Host-travel_csrf=${body.csrfToken}` : "" };
}

function sessionHeaders(session) {
  return { Cookie: session.cookie, Origin: origin, "X-Travel-CSRF": session.body.csrfToken };
}

async function getOwner(playwright) {
  if (owner) return owner;
  const context = await playwright.request.newContext({ baseURL: api });
  mcp = await playwright.request.newContext({ baseURL: api });
  let response = await context.post("/api/v1/auth/bootstrap", {
    headers: { Origin: origin, "X-Travel-Bootstrap-Key": key },
    data: { displayName: "Release gate owner", tripTitle: "Release gate trip", tripSlug: "release-gate" },
  });
  if (response.status() === 409 && recoveryToken) {
    response = await context.post("/api/v1/auth/recovery", { headers: { Origin: origin }, data: { token: recoveryToken } });
  }
  expect(response.ok()).toBeTruthy();
  const body = await response.json();
  recoveryToken = body.recoveryToken;
  owner = { context, mcp, session: sessionFrom(response, body) };
  if (!owner.session.body.tripId) {
    const trips = await context.get("/api/v1/trips", { headers: sessionHeaders(owner.session) });
    expect(trips.ok()).toBeTruthy();
    owner.session.body.tripId = (await trips.json()).trips[0].id;
  }
  return owner;
}

async function grant(context, owner, tripId, scope) {
  const response = await context.post("/api/v1/mcp/authorizations", {
    headers: sessionHeaders(owner.session), data: { tripId, scope, expiresInSeconds: 3600 },
  });
  expect(response.status(), await response.text()).toBe(201);
  return (await response.json()).token;
}

async function rpc(context, method, params = {}, token, id = 1) {
  return (token && mcp ? mcp : context).post("/mcp", {
    headers: { Accept: "application/json", ...(token ? { Authorization: `Bearer ${token}` } : {}) },
    data: { jsonrpc: "2.0", id, method, params },
  });
}

async function tool(context, token, name, args) {
  return rpc(context, "tools/call", { name, arguments: args }, token);
}

async function measure(action, samples, warmup) {
  for (let index = 0; index < warmup; index++) expect((await action()).status()).toBeLessThan(400);
  const durations = [];
  for (let index = 0; index < samples; index++) {
    const start = performance.now();
    const response = await action();
    durations.push(performance.now() - start);
    expect(response.status()).toBeLessThan(400);
  }
  durations.sort((left, right) => left - right);
  return durations[Math.ceil(durations.length * 0.95) - 1];
}

test("first owner can bootstrap, create a trip and invite a traveler", async ({ browser }) => {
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
  await expect(page.getByRole("heading", { name: "Traveler access" })).toBeVisible();
  await page.getByText("First owner setup").click();
  await page.getByLabel("Owner display name").fill("Playwright owner");
  await page.getByLabel("Bootstrap key").fill(key);
  await page.getByRole("button", { name: "Bootstrap owner" }).click();
  await expect(page.getByText("Save this recovery token now in a secure location. It is shown only once.")).toBeVisible();
  recoveryToken = (await page.locator("code").first().textContent()).trim();
  await expect(page.getByText("You are signed in.")).toBeVisible();
  await page.getByRole("link", { name: "View your trips" }).click();
  await expect(page.getByRole("heading", { name: "Your trips" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Unscheduled (1)" })).toBeVisible();
  await expect(page.locator(".trip-list a")).toHaveCount(1);
  await page.getByText("Create a trip", { exact: true }).click();
  await page.getByLabel("Title", { exact: true }).fill("Playwright trip");
  await page.getByLabel("Short link slug").fill("playwright-trip");
  await page.getByLabel("Start date", { exact: true }).fill("2027-04-02");
  await page.getByLabel("End date", { exact: true }).fill("2027-04-04");
  await page.getByRole("button", { name: "Create trip" }).click();
  await expect(page.getByRole("link", { name: "Playwright trip" })).toBeVisible();

  await page.getByRole("link", { name: "Traveler access" }).click();
  await expect(page.getByText("You are signed in.")).toBeVisible();
  await page.getByLabel("Trip", { exact: true }).selectOption({ label: "Playwright trip" });
  await page.getByRole("button", { name: "Create invitation" }).click();
  await expect(page.getByText("Share this invitation only with the intended traveler. It is single-use.")).toBeVisible();
  const invitation = await page.getByRole("link", { name: "Invitation link" }).getAttribute("href");
  expect(invitation).toBeTruthy();

  await member.goto(invitation);
  await expect(member.getByRole("heading", { name: "Traveler access" })).toBeVisible();
  await member.getByLabel("Display name", { exact: true }).fill("Playwright guest");
  await member.getByRole("button", { name: "Accept invitation" }).click();
  await expect(member.getByRole("heading", { name: "Playwright trip" })).toBeVisible();
  await expect(member.getByText("Your trip role: viewer")).toBeVisible();
  expect(failures).toEqual([]);
  await owner.close();
  await guest.close();
});

test("MCP release contract, role boundaries and consequential approval are stable", async ({ playwright }) => {
  const current = await getOwner(playwright);
  const tripId = current.session.body.tripId;
  const read = await grant(current.context, current, tripId, "read");
  const write = await grant(current.context, current, tripId, "write");
  const anonymous = await playwright.request.newContext({ baseURL: api });
  expect((await rpc(anonymous, "tools/list")).status()).toBe(401);
  for (const protocolVersion of ["2025-03-26", "2025-06-18", "2025-11-25"]) {
    const response = await rpc(current.context, "initialize", {
      protocolVersion, capabilities: {}, clientInfo: { name: "release-gate", version: "1" },
    }, read);
    expect(response.status()).toBe(200);
    expect((await response.json()).result.protocolVersion).toBe(protocolVersion);
  }
  const list = await rpc(current.context, "tools/list", {}, read);
  expect(list.status()).toBe(200);
  const tools = (await list.json()).result.tools;
  expect(tools.map(tool => tool.name).sort()).toEqual([
    "travel.approve_action", "travel.external_action", "travel.get_trip", "travel.send_feedback", "travel.suggest_itinerary", "travel.update_trip",
  ]);
  for (const tool of tools) {
    expect(tool.inputSchema.type).toBe("object");
    expect(tool.inputSchema.additionalProperties).toBe(false);
    if (tool.name !== "travel.send_feedback") expect(tool.inputSchema.required).toContain("tripId");
  }
  expect(tools.find(tool => tool.name === "travel.external_action").inputSchema.required).toEqual(
    expect.arrayContaining(["tripId", "action", "target", "approvalId", "idempotencyKey"]));
  expect(tools.find(tool => tool.name === "travel.external_action").annotations.destructiveHint).toBe(true);
  const feedback = tools.find(tool => tool.name === "travel.send_feedback");
  expect(feedback.inputSchema.required).toEqual(["kind", "title", "details", "publish"]);
  expect(feedback.inputSchema.properties).not.toHaveProperty("tripId");
  expect(feedback.inputSchema.properties.publish.const).toBe(true);
  expect(feedback.annotations).toMatchObject({ destructiveHint: true, openWorldHint: true, idempotentHint: false });
  const feedbackArgs = { kind: "General", title: "Synthetic feedback", details: "Synthetic public feedback details.", publish: false };
  const noConsent = await tool(current.context, read, "travel.send_feedback", feedbackArgs);
  expect(noConsent.status()).toBe(400);
  expect((await noConsent.json()).error.message).toContain("publish=true");
  const privateData = await tool(current.context, read, "travel.send_feedback", { ...feedbackArgs, publish: true, tripId });
  expect(privateData.status()).toBe(400);

  const trip = await tool(current.context, read, "travel.get_trip", { tripId });
  expect(trip.status()).toBe(200);
  const revision = (await trip.json()).result.structuredContent.revision;
  expect((await tool(current.context, read, "travel.update_trip", { tripId, title: "Denied", revision, idempotencyKey: "read-only" })).status()).toBe(403);
  const updated = await tool(current.context, write, "travel.update_trip", { tripId, title: "Release gate trip", revision, idempotencyKey: "release-update" });
  expect(updated.status()).toBe(200);
  expect((await tool(current.context, write, "travel.update_trip", { tripId, title: "Release gate trip", revision, idempotencyKey: "release-update" })).status()).toBe(200);
  expect((await tool(current.context, write, "travel.update_trip", { tripId, title: "Stale", revision, idempotencyKey: "stale" })).status()).toBe(409);

  const other = await current.context.post("/api/v1/trips", {
    headers: sessionHeaders(current.session), data: { title: "Other release trip", slug: `release-other-${Date.now()}` },
  });
  expect(other.status()).toBe(201);
  const otherId = (await other.json()).id;
  expect((await tool(current.context, read, "travel.get_trip", { tripId: otherId })).status()).toBe(403);

  const invitation = await current.context.post("/api/v1/auth/invites", {
    headers: sessionHeaders(current.session), data: { tripId, role: "viewer" },
  });
  expect(invitation.status()).toBe(201);
  const inviteToken = (await invitation.json()).token;
  const viewerContext = await playwright.request.newContext({ baseURL: api });
  const accepted = await viewerContext.post("/api/v1/auth/accept-invite", {
    headers: { Origin: origin }, data: { token: inviteToken, displayName: "Release viewer" },
  });
  expect(accepted.status()).toBe(200);
  const viewer = { session: sessionFrom(accepted, await accepted.json()) };
  const viewerWrite = await grant(viewerContext, viewer, tripId, "write");
  expect((await tool(viewerContext, viewerWrite, "travel.update_trip", { tripId, title: "Denied", revision: revision + 1, idempotencyKey: "viewer" })).status()).toBe(403);

  const approval = await tool(current.context, write, "travel.approve_action", {
    tripId, action: "booking", target: "release-hotel", idempotencyKey: "release-approval",
  });
  expect(approval.status()).toBe(200);
  const approvalId = (await approval.json()).result.structuredContent.approvalId;
  expect((await tool(current.context, write, "travel.external_action", {
    tripId, action: "booking", target: "different-hotel", approvalId, idempotencyKey: "wrong-target",
  })).status()).toBe(403);
  const effect = await tool(current.context, write, "travel.external_action", {
    tripId, action: "booking", target: "release-hotel", approvalId, idempotencyKey: "release-effect",
  });
  expect(effect.status()).toBe(200);
  expect((await effect.json()).result.structuredContent.simulated).toBe(true);
  await anonymous.dispose();
  await viewerContext.dispose();
});

test("release latency ceilings protect health and MCP operations", async ({ playwright }) => {
  const current = await getOwner(playwright);
  const tripId = current.session.body.tripId;
  const read = await grant(current.context, current, tripId, "read");
  const baseline = JSON.parse(await readFile(new URL("./release-baselines.json", import.meta.url), "utf8"));
  const health = await measure(() => current.context.get("/healthz"), baseline.samples, baseline.warmupRequests);
  const list = await measure(() => rpc(current.context, "tools/list", {}, read), baseline.samples, baseline.warmupRequests);
  const get = await measure(() => tool(current.context, read, "travel.get_trip", { tripId }), baseline.samples, baseline.warmupRequests);
  expect(baseline.maxFailures).toBe(0);
  const ceiling = name => Math.min(baseline.p95[name], Math.max(baseline.minimumRegressionBudgetMs[name], baseline.referenceP95Ms[name] * baseline.regressionMultiplier));
  const healthCeiling = ceiling("healthMs"), listCeiling = ceiling("mcpListMs"), getCeiling = ceiling("mcpGetTripMs");
  expect(health).toBeLessThanOrEqual(healthCeiling);
  expect(list).toBeLessThanOrEqual(listCeiling);
  expect(get).toBeLessThanOrEqual(getCeiling);
  const summary = `| Gate | p95 ms | Ceiling ms |\n| --- | ---: | ---: |\n| Health | ${health.toFixed(1)} | ${healthCeiling} |\n| MCP list | ${list.toFixed(1)} | ${listCeiling} |\n| MCP get trip | ${get.toFixed(1)} | ${getCeiling} |`;
  if (process.env.GITHUB_STEP_SUMMARY) await appendFile(process.env.GITHUB_STEP_SUMMARY, `\n${summary}\n`);
  console.log(summary);
});
