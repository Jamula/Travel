import { resolve } from "node:path";
import { pathToFileURL } from "node:url";

const mcp = (id, method, params = {}) => ({ jsonrpc: "2.0", id, method, params });

export async function verify({
  origin, previewOrigin, session, csrf, tripId, mcpToken, requireApi = true, fetchImpl = fetch,
  sleep = ms => new Promise(resolve => setTimeout(resolve, ms)), log = console,
}) {
  requireApi = requireApi !== false && requireApi !== "false";
  if (typeof origin !== "string" || !origin) throw new Error("The Azure public origin is required");
  const publicUrl = new URL(origin);
  if (publicUrl.protocol !== "https:" || publicUrl.username || publicUrl.password || publicUrl.pathname !== "/" ||
    publicUrl.search || publicUrl.hash) throw new Error("The Azure public origin must be HTTPS without a path, query or fragment");
  if (previewOrigin && new URL(previewOrigin).origin === publicUrl.origin)
    throw new Error("Production and preview must have distinct Azure public origins");
  if (requireApi && (!session || !csrf || !tripId || !mcpToken))
    throw new Error("Authenticated Azure verification requires RELEASE_SESSION, RELEASE_CSRF, RELEASE_TRIP_ID and RELEASE_MCP_TOKEN");

  const root = publicUrl.origin;
  const cookie = `__Host-travel_session=${session}; __Host-travel_csrf=${csrf}`;
  const auth = { Cookie: cookie };
  const mcpHeaders = { "Content-Type": "application/json", Accept: "application/json" };
  const bearer = { ...mcpHeaders, Authorization: `Bearer ${mcpToken}` };
  const call = async (path, options = {}) => {
    const response = await fetchImpl(`${root}${path}`, { ...options, redirect: "manual", signal: AbortSignal.timeout(10000) });
    const text = await response.text();
    let body;
    try { body = JSON.parse(text); } catch { /* HTML is valid for the PWA root, not for API checks. */ }
    return { status: response.status, body };
  };
  const expected = (condition, message) => { if (!condition) throw new Error(message); };
  const status = (response, code, label) => expected(response.status === code, `${label}: expected HTTP ${code}, got ${response.status}`);
  const rpc = (response, id, label) => {
    status(response, 200, label);
    expected(response.body?.jsonrpc === "2.0" && response.body.id === id && !response.body.error && response.body.result, `${label}: invalid JSON-RPC success`);
    return response.body.result;
  };
  const once = async () => {
    const home = await call("/");
    status(home, 200, "PWA");
    const live = await call("/api/live");
    status(live, 200, "Azure liveness");
    expected(live.body?.status === "alive", "Azure liveness: expected status alive");
    if (!requireApi) return;
    status(await call("/api/v1/auth/session"), 401, "Anonymous auth");
    status(await call("/api/mcp", { method: "POST", headers: mcpHeaders,
      body: JSON.stringify(mcp(1, "tools/list")) }), 401, "Anonymous MCP");
    const sessionResult = await call("/api/v1/auth/session", { headers: auth });
    status(sessionResult, 200, "Authenticated session");
    expected(typeof sessionResult.body?.userId === "string" && typeof sessionResult.body?.sessionId === "string" &&
      sessionResult.body.csrfToken === csrf, "Authenticated session: expected matching session and CSRF");
    const readiness = await call("/api/v1/health", { headers: auth });
    status(readiness, 200, "Persistence readiness");
    expected(readiness.body?.status === "ok", "Persistence readiness: expected status ok");
    const tools = rpc(await call("/api/mcp", { method: "POST", headers: bearer, body: JSON.stringify(mcp(2, "tools/list")) }), 2, "Authenticated MCP tools");
    expected(Array.isArray(tools.tools) && tools.tools.some(tool => tool.name === "travel.get_trip"), "Authenticated MCP tools: travel.get_trip missing");
    expected(tools.tools.some(tool => tool.name === "travel.send_feedback"), "Authenticated MCP tools: travel.send_feedback missing");
    const trip = rpc(await call("/api/mcp", { method: "POST", headers: bearer,
      body: JSON.stringify(mcp(3, "tools/call", { name: "travel.get_trip", arguments: { tripId } })) }), 3, "Authenticated MCP trip");
    expected(trip.isError === false && trip.structuredContent?.tripId === tripId, "Authenticated MCP trip: expected the configured synthetic trip");
  };

  for (let attempt = 1; attempt <= 18; attempt++) {
    try {
      await once();
      log.log(`Azure ${requireApi ? "API and persistence" : "liveness"} verification passed on attempt ${attempt}`);
      return;
    } catch (error) {
      log.error(`Azure verification attempt ${attempt}: ${error.message}`);
      if (attempt === 18) throw error;
      await sleep(5000);
    }
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  await verify({
    origin: process.env.PUBLIC_ORIGIN,
    previewOrigin: process.env.RELEASE_ENVIRONMENT === "production" ? process.env.PREVIEW_ORIGIN : undefined,
    session: process.env.RELEASE_SESSION,
    csrf: process.env.RELEASE_CSRF,
    tripId: process.env.RELEASE_TRIP_ID,
    mcpToken: process.env.RELEASE_MCP_TOKEN,
    requireApi: process.env.REQUIRE_TRAVEL_API,
  }).catch(error => { console.error(error.message); process.exitCode = 1; });
}
