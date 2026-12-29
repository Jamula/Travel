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
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: "http://localhost:6180/" } } }));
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

test("signed-in travelers can accept a targeted invitation without losing the token on a wrong account", async ({ page }) => {
  const origin = new URL(test.info().project.use.baseURL).origin;
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: origin + "/" } } }));
  await page.route("**/api/v1/auth/session", route => route.fulfill({ json: { userId: "synthetic", csrfToken: "synthetic-csrf", isOwner: false } }));
  await page.route("**/api/v1/auth/oidc", route => route.fulfill({ json: { enabled: false } }));
  let denied = true;
  const requests = [];
  await page.route("**/api/v1/auth/accept-invite", route => {
    requests.push({ body: route.request().postDataJSON(), csrf: route.request().headers()["x-travel-csrf"] });
    return denied ? route.fulfill({ status: 403, json: { error: { code: "invite_wrong_account", message: "This invitation belongs to another Travel account." } } }) :
      route.fulfill({ json: { userId: "synthetic", tripId: "trip" } });
  });
  await page.goto("/login#token=synthetic-token");
  await expect(page.getByRole("heading", { name: "Accept a trip invitation" })).toBeVisible();
  await expect(page.getByLabel("Invitation token")).toHaveValue("synthetic-token");
  await page.getByRole("button", { name: "Accept invitation" }).click();
  await expect(page.getByRole("alert")).toContainText("This invitation belongs to another Travel account");
  await expect(page.getByLabel("Invitation token")).toHaveValue("synthetic-token");
  expect(requests).toEqual([{ body: { token: "synthetic-token", displayName: null, consent: true }, csrf: "synthetic-csrf" }]);
  denied = false;
  const accepted = page.waitForResponse(response => response.url().endsWith("/api/v1/auth/accept-invite") && response.status() === 200);
  await page.getByRole("button", { name: "Accept invitation" }).click();
  await accepted;
  expect(requests).toHaveLength(2);
});

test("signed-out blank names reach targeted sign-in guidance and new accounts still require a display name", async ({ page }) => {
  const origin = new URL(test.info().project.use.baseURL).origin;
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: origin + "/" } } }));
  await page.route("**/api/v1/auth/session", route => route.fulfill({ status: 401, json: { error: { code: "unauthorized" } } }));
  await page.route("**/api/v1/auth/oidc", route => route.fulfill({ json: { enabled: false } }));
  const requests = [];
  await page.route("**/api/v1/auth/accept-invite", route => {
    const body = route.request().postDataJSON();
    requests.push(body);
    if (body.token === "synthetic-targeted") {
      return body.displayName == null ?
        route.fulfill({ status: 401, json: { error: { code: "unauthorized", message: "A valid session is required." } } }) :
        route.fulfill({ status: 400, json: { error: { code: "invalid_request", message: "The request is invalid." } } });
    }
    return body.displayName == null ?
      route.fulfill({ status: 400, json: { error: { code: "invalid_request", message: "The request is invalid." } } }) :
      route.fulfill({ json: { userId: "synthetic-new", tripId: "trip" } });
  });
  await page.goto("/login#token=synthetic-targeted");
  await expect(page.getByLabel("Invitation token")).toHaveValue("synthetic-targeted");
  await page.getByRole("button", { name: "Accept invitation" }).click();
  await expect(page.getByRole("alert")).toContainText("Sign in to the Travel account this invitation was sent to");
  await expect(page.getByLabel("Invitation token")).toHaveValue("synthetic-targeted");
  await page.getByLabel("Display name", { exact: true }).fill("   ");
  const whitespaceResponse = page.waitForResponse(response => response.url().endsWith("/api/v1/auth/accept-invite") && response.status() === 401);
  await page.getByRole("button", { name: "Accept invitation" }).click();
  await whitespaceResponse;
  await expect(page.getByRole("alert")).toContainText("Sign in to the Travel account this invitation was sent to");
  await page.getByLabel("Display name", { exact: true }).fill("");
  await page.getByLabel("Invitation token").fill("synthetic-new");
  await page.getByRole("button", { name: "Accept invitation" }).click();
  await expect(page.getByRole("alert")).toContainText("Enter a display name if this invitation creates a new account");
  await expect(page.getByLabel("Invitation token")).toHaveValue("synthetic-new");
  await page.getByLabel("Display name", { exact: true }).fill("Synthetic traveler");
  const accepted = page.waitForResponse(response => response.url().endsWith("/api/v1/auth/accept-invite") && response.status() === 200);
  await page.getByRole("button", { name: "Accept invitation" }).click();
  await accepted;
  expect(requests).toEqual([
    { token: "synthetic-targeted", displayName: null, consent: true },
    { token: "synthetic-targeted", displayName: null, consent: true },
    { token: "synthetic-new", displayName: null, consent: true },
    { token: "synthetic-new", displayName: "Synthetic traveler", consent: true },
  ]);
});

test("signed-in untargeted invitation explains sign-out and keeps its token for anonymous account creation", async ({ page }) => {
  const origin = new URL(test.info().project.use.baseURL).origin;
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: origin + "/" } } }));
  let signedIn = true;
  const requests = [];
  await page.route("**/api/v1/auth/session", route => signedIn ?
    route.fulfill({ json: { userId: "synthetic", csrfToken: "synthetic-csrf", isOwner: false } }) :
    route.fulfill({ status: 401, json: { error: { code: "unauthorized" } } }));
  await page.route("**/api/v1/auth/oidc", route => route.fulfill({ json: { enabled: false } }));
  await page.route("**/api/v1/auth/logout", route => {
    signedIn = false;
    return route.fulfill({ json: { revoked: true } });
  });
  await page.route("**/api/v1/auth/accept-invite", route => {
    requests.push(route.request().postDataJSON());
    return signedIn ? route.fulfill({ status: 400, json: { error: { code: "invalid_request", message: "The request is invalid." } } }) :
      route.fulfill({ json: { userId: "synthetic-new", tripId: "trip" } });
  });
  await page.goto("/login#token=synthetic-token");
  await expect(page.getByText("If this invitation creates a new account, sign out and enter a display name.", { exact: false })).toBeVisible();
  await page.getByRole("button", { name: "Accept invitation" }).click();
  await expect(page.getByRole("alert")).toContainText("sign out and enter a display name");
  await expect(page.getByLabel("Invitation token")).toHaveValue("synthetic-token");
  await page.getByRole("button", { name: "Sign out" }).click();
  await expect(page.getByLabel("Invitation token")).toHaveValue("synthetic-token");
  await expect(page.getByText("Enter a display name for a new account.", { exact: false })).toBeVisible();
  await page.getByLabel("Display name", { exact: true }).fill("Synthetic traveler");
  const accepted = page.waitForResponse(response => response.url().endsWith("/api/v1/auth/accept-invite") && response.status() === 200);
  await page.getByRole("button", { name: "Accept invitation" }).click();
  await accepted;
  expect(requests).toEqual([{ token: "synthetic-token", displayName: null, consent: true },
    { token: "synthetic-token", displayName: "Synthetic traveler", consent: true }]);
});

test("unavailable invitation gives neutral guidance and tab-local token survives external navigation but clears after acceptance", async ({ page }) => {
  const origin = new URL(test.info().project.use.baseURL).origin;
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: origin + "/" } } }));
  let signedIn = false;
  await page.route("**/api/v1/auth/session", route => signedIn ?
    route.fulfill({ json: { userId: "synthetic", csrfToken: "synthetic-csrf", isOwner: false } }) :
    route.fulfill({ status: 401, json: { error: { code: "unauthorized" } } }));
  await page.route("**/api/v1/auth/oidc", route => route.fulfill({ json: { enabled: true, provider: "oidc" } }));
  await page.route("**/api/v1/auth/external-identities", route => route.fulfill({ json: { identities: [] } }));
  await page.route("**/api/v1/auth/oidc/signin/oidc", route => {
    expect(new URL(route.request().url()).search).toBe("");
    return route.fulfill({ contentType: "text/html", body: "<h1>Synthetic external</h1>" });
  });
  let unavailable = true;
  await page.route("**/api/v1/auth/accept-invite", route => unavailable ?
    route.fulfill({ status: 403, json: { error: { code: "invite_unavailable", message: "This invitation is unavailable." } } }) :
    route.fulfill({ json: { userId: "synthetic", tripId: "trip" } }));
  await page.goto("/login#token=synthetic-token");
  await expect(page.getByLabel("Invitation token")).toHaveValue("synthetic-token");
  await page.getByRole("link", { name: "Sign in with an external account" }).click();
  await expect(page.getByRole("heading", { name: "Synthetic external" })).toBeVisible();
  signedIn = true;
  await page.goto("/login?oidc=signed-in");
  await expect(page.getByLabel("Invitation token")).toHaveValue("synthetic-token");
  await page.getByRole("button", { name: "Accept invitation" }).click();
  await expect(page.getByRole("alert")).toContainText("This invitation is unavailable, expired, already accepted or revoked");
  await expect(page.getByLabel("Invitation token")).toHaveValue("synthetic-token");
  expect(await page.evaluate(() => sessionStorage.getItem("travel.invitation"))).toBe("synthetic-token");
  unavailable = false;
  const accepted = page.waitForResponse(response => response.url().endsWith("/api/v1/auth/accept-invite") && response.status() === 200);
  await page.getByRole("button", { name: "Accept invitation" }).click();
  await accepted;
  await expect(page).toHaveURL(/\/trips\/trip$/);
  await page.waitForLoadState("domcontentloaded");
  await expect.poll(() => page.evaluate(() => sessionStorage.getItem("travel.invitation"))).toBeNull();
  await page.goto("/login");
  await expect(page.getByLabel("Invitation token")).toHaveValue("");
});

test("trip member invitations are cleared for another trip and a failed new attempt", async ({ page }) => {
  const origin = new URL(test.info().project.use.baseURL).origin;
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: origin + "/" } } }));
  await page.route("**/api/v1/auth/session", route => route.fulfill({ json: { userId: "synthetic", csrfToken: "synthetic-csrf", isOwner: false } }));
  const trip = (id, title) => ({ id, slug: id, title, revision: 1, role: "owner", state: "unscheduled" });
  const a = trip("trip-a", "Trip A"); const b = trip("trip-b", "Trip B");
  let fail = false;
  const requests = [];
  await page.route("**/api/v1/trips/**", route => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith("/members") && route.request().method() === "POST") {
      requests.push({ path, body: route.request().postDataJSON() });
      return fail ? route.fulfill({ status: 409, json: { error: { code: "conflict", message: "Already a member." } } }) :
        route.fulfill({ status: 202, json: { token: "synthetic-invitation", tripId: "trip-a", role: "editor" } });
    }
    if (path.endsWith("/members")) return route.fulfill({ json: { members: [] } });
    if (path === "/api/v1/trips/dashboard") return route.fulfill({ json: { trips: [a, b], upcoming: [], active: [], archived: [], unscheduled: [a, b], past: [] } });
    return route.fulfill({ json: path === "/api/v1/trips/trip-a" ? a : b });
  });
  await page.goto("/trips");
  await page.getByRole("button", { name: "Manage" }).nth(0).click();
  await expect(page.getByRole("heading", { name: "Manage Trip A" })).toBeVisible();
  await page.getByLabel("Existing user ID").fill("target-a");
  await page.getByRole("button", { name: "Invite member" }).click();
  await expect(page.getByText("synthetic-invitation", { exact: true })).toBeVisible();
  await expect(page.getByRole("link", { name: "Invitation link" })).toHaveAttribute("href", "/login#token=synthetic-invitation");
  await page.getByLabel("Existing user ID").fill("target-b");
  fail = true;
  await page.getByRole("button", { name: "Invite member" }).click();
  await expect(page.getByRole("alert")).toHaveText("Already a member.");
  await expect(page.getByText("synthetic-invitation", { exact: true })).toHaveCount(0);
  fail = false;
  await page.getByRole("button", { name: "Invite member" }).click();
  await expect(page.getByText("synthetic-invitation", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Manage" }).nth(1).click();
  await expect(page.getByRole("heading", { name: "Manage Trip B" })).toBeVisible();
  await expect(page.getByText("synthetic-invitation", { exact: true })).toHaveCount(0);
  await expect(page.getByRole("link", { name: "Invitation link" })).toHaveCount(0);
  expect(requests.map(item => item.path)).toEqual(Array(3).fill("/api/v1/trips/trip-a/members"));
});

test("an old invitation response cannot override a newer trip selection while its fetch is pending", async ({ page }) => {
  const origin = new URL(test.info().project.use.baseURL).origin;
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: origin + "/" } } }));
  await page.route("**/api/v1/auth/session", route => route.fulfill({ json: { userId: "synthetic", csrfToken: "synthetic-csrf", isOwner: false } }));
  const trip = (id, title) => ({ id, slug: id, title, revision: 1, role: "owner", state: "unscheduled" });
  const a = trip("trip-a", "Trip A"); const b = trip("trip-b", "Trip B");
  let releaseAdd, releaseTrip, addStarted = false, tripStarted = false;
  const addGate = new Promise(resolve => { releaseAdd = resolve; });
  const tripGate = new Promise(resolve => { releaseTrip = resolve; });
  await page.route("**/api/v1/trips/**", async route => {
    const path = new URL(route.request().url()).pathname;
    if (path === "/api/v1/trips/dashboard") return route.fulfill({ json: { trips: [a, b], upcoming: [], active: [], archived: [], unscheduled: [a, b], past: [] } });
    if (path.endsWith("/members") && route.request().method() === "POST") {
      addStarted = true; await addGate;
      return route.fulfill({ status: 202, json: { token: "old-token", tripId: "trip-a", role: "editor" } });
    }
    if (path.endsWith("/members")) return route.fulfill({ json: { members: [] } });
    if (path === "/api/v1/trips/trip-b") { tripStarted = true; await tripGate; }
    return route.fulfill({ json: path === "/api/v1/trips/trip-a" ? a : b });
  });
  await page.goto("/trips");
  await page.getByRole("button", { name: "Manage" }).nth(0).click();
  await expect(page.getByRole("heading", { name: "Manage Trip A" })).toBeVisible();
  await page.getByLabel("Existing user ID").fill("target-a");
  await page.getByRole("button", { name: "Invite member" }).click();
  await expect.poll(() => addStarted).toBe(true);
  await page.getByRole("button", { name: "Manage" }).nth(1).click();
  await expect.poll(() => tripStarted).toBe(true);
  const oldResponse = page.waitForResponse(response => response.url().endsWith("/api/v1/trips/trip-a/members") && response.status() === 202);
  releaseAdd();
  await oldResponse;
  await expect(page.getByText("old-token", { exact: true })).toHaveCount(0);
  releaseTrip();
  await expect(page.getByRole("heading", { name: "Manage Trip B" })).toBeVisible();
  await expect(page.getByText("old-token", { exact: true })).toHaveCount(0);
});

test("multiple external providers are selectable without exposing provider secrets", async ({ page }) => {
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: "http://localhost:6180/" } } }));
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
  await page.route("**/appsettings.Development.json", route => route.fulfill({ json: { Travel: { ApiUrl: "http://localhost:6180/" } } }));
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

async function googleLogin(page, options = {}) {
  const origin = new URL(test.info().project.use.baseURL).origin;
  const state = { completions: [], callbacks: [], linked: false };
  await page.route("**/appsettings.Development.json", route => route.fulfill({
    json: { Travel: { ApiUrl: origin + "/" } },
  }));
  await page.route("**/api/v1/**", async route => {
    const request = route.request();
    const url = new URL(request.url());
    if (url.pathname === "/api/v1/auth/session") {
      return route.fulfill({ json: { userId: "synthetic-google-viewer", sessionId: "synthetic-session", isOwner: false, csrfToken: "synthetic-csrf" } });
    }
    if (url.pathname === "/api/v1/auth/oidc") {
      return route.fulfill({ json: { enabled: true, providers: [{ id: "google", name: "Google / Gmail" }] } });
    }
    if (url.pathname === "/api/v1/auth/external-identities") {
      return route.fulfill({ json: { identities: state.linked ? [{ provider: "google" }] : [] } });
    }
    if (url.pathname === "/api/v1/auth/oidc/callback/google") {
      const headers = await request.allHeaders();
      state.callbacks.push({ method: request.method(), cookie: headers.cookie ?? "", body: request.postData() });
      return route.fulfill({
        status: 302,
        headers: {
          location: `${origin}/login?oidc=continue&provider=google&flow=synthetic-browser-flow`,
          "set-cookie": ".Travel.Oidc.Link.google.synthetic-browser-flow=synthetic-proof; Path=/api/v1/auth/oidc; Secure; HttpOnly; SameSite=Strict",
        },
      });
    }
    if (url.pathname.startsWith("/api/v1/auth/oidc/complete/")) {
      const headers = await request.allHeaders();
      state.completions.push({ method: request.method(), path: url.pathname, flow: url.searchParams.get("flow"), csrf: headers["x-travel-csrf"], cookie: headers.cookie ?? "" });
      if (options.status && options.status !== 200) {
        if (options.status === 409) return route.fulfill({ status: options.status, json: { outcome: options.outcome } });
        return route.fulfill({ status: options.status, json: { error: { code: "forbidden", message: "Synthetic continuation failed." } } });
      }
      const outcome = options.outcome ?? "linked";
      if (outcome === "linked") state.linked = true;
      return route.fulfill({ json: { outcome } });
    }
    return route.fulfill({ status: 404, json: { error: { code: "not_found", message: "Synthetic route unavailable." } } });
  });
  return { origin, state };
}

for (const scenario of [
  { name: "linked", outcome: "linked", message: "External sign-in linked. Your trip access is unchanged." },
  { name: "legacy 200 conflict", status: 200, outcome: "conflict", message: "This external account is already linked to another Travel account, or this provider is already linked to a different external account." },
  { name: "409 conflict", status: 409, outcome: "conflict", message: "This external account is already linked to another Travel account, or this provider is already linked to a different external account." },
  { name: "unsuccessful response", status: 403, outcome: "failed", message: "External sign-in could not be completed. Try again or use your invitation." },
  { name: "unsuccessful outcome", outcome: "failed", message: "External sign-in could not be completed. Try again or use your invitation." },
]) {
  test(`Google continuation shows the ${scenario.name} result`, async ({ page }) => {
    const { origin, state } = await googleLogin(page, scenario);
    await page.goto("/login?oidc=continue&provider=google&flow=synthetic-flow");
    await expect(page).toHaveURL(`${origin}/login?oidc=${scenario.outcome}`);
    await expect(page.getByRole("alert")).toHaveText(scenario.message);
    expect(state.completions).toEqual([{
      method: "POST", path: "/api/v1/auth/oidc/complete/google", flow: "synthetic-flow",
      csrf: "synthetic-csrf", cookie: "",
    }]);
    if (scenario.outcome === "linked") await expect(page.getByText("Google / Gmail is linked.")).toBeVisible();
  });
}

test("Google continuation with no provider shows failure and sends no completion POST", async ({ page }) => {
  const { origin, state } = await googleLogin(page);
  await page.goto("/login?oidc=continue&flow=synthetic-flow");
  await expect(page).toHaveURL(`${origin}/login?oidc=failed`);
  await expect(page.getByRole("alert")).toHaveText("External sign-in could not be completed. Try again or use your invitation.");
  expect(state.completions).toEqual([]);
});

test("Google continuation completes automatically after a synthetic cross-site callback with Strict cookies", async ({ page, context }) => {
  const { origin, state } = await googleLogin(page);
  await context.addCookies([
    { name: "__Host-travel_session", value: "synthetic-session", domain: "localhost", path: "/", secure: true, httpOnly: true, sameSite: "Strict" },
    { name: "__Host-travel_csrf", value: "synthetic-csrf", domain: "localhost", path: "/", secure: true, httpOnly: false, sameSite: "Strict" },
  ]);
  const cookies = await context.cookies(origin);
  expect(cookies).toEqual(expect.arrayContaining([
    expect.objectContaining({ name: "__Host-travel_session", sameSite: "Strict", secure: true, httpOnly: true }),
    expect.objectContaining({ name: "__Host-travel_csrf", sameSite: "Strict", secure: true }),
  ]));
  await page.route("https://id.travel.test/**", route => route.fulfill({
    contentType: "text/html",
    body: `<form method="post" action="${origin}/api/v1/auth/oidc/callback/google"><input name="state" value="synthetic-state"><input name="code" value="synthetic-code"><button>Continue to Travel</button></form>`,
  }));
  await page.goto("https://id.travel.test/authorize");
  await expect(page).toHaveURL("https://id.travel.test/authorize");
  await page.getByRole("button", { name: "Continue to Travel" }).click();
  await expect(page).toHaveURL(`${origin}/login?oidc=linked`);
  await expect(page.getByRole("alert")).toHaveText("External sign-in linked. Your trip access is unchanged.");
  await expect(page.getByText("Google / Gmail is linked.")).toBeVisible();
  expect(state.callbacks).toEqual([{
    method: "POST", cookie: "", body: "state=synthetic-state&code=synthetic-code",
  }]);
  expect(state.completions).toEqual([{
    method: "POST", path: "/api/v1/auth/oidc/complete/google", flow: "synthetic-browser-flow", csrf: "synthetic-csrf",
    cookie: expect.stringContaining("__Host-travel_session=synthetic-session"),
  }]);
  expect(state.completions[0].cookie).toContain("__Host-travel_csrf=synthetic-csrf");
  expect(state.completions[0].cookie).toContain(".Travel.Oidc.Link.google.synthetic-browser-flow=synthetic-proof");
  expect((await context.cookies(`${origin}/api/v1/auth/oidc/complete/google`)).some(cookie => cookie.name === ".Travel.Oidc.Link.google.synthetic-browser-flow")).toBe(true);
});
