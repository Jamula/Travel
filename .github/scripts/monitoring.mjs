import { appendFile, readFile, writeFile } from "node:fs/promises";
import { lstat, readdir, realpath } from "node:fs/promises";
import { dirname, isAbsolute, join, parse, resolve } from "node:path";
import { tmpdir } from "node:os";
import { pathToFileURL } from "node:url";

const revisionPattern = /^[0-9a-f]{64}$/i;
const tokenPattern = /^[A-Za-z0-9_-]{43}$/;
const uuidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const ownerPattern = /^[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?$/;
const repositoryPattern = /^[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+$/;
const defaultOrigin = "https://travel.jamula.net";
const productionOrigins = new Set([defaultOrigin, "https://blue-flower-061bd8910.5.azurestaticapps.net"]);
const defaultOwner = "cyrusjamula";
const alertTitle = "Travel operational monitoring alert";
const legacyAlertTitle = "M01 operational monitoring alert";
const alertMarker = "<!-- travel-monitoring-alert:v1 -->";
const retiredAlertMarker = "<!-- travel-monitoring-alert-retired:v1 -->";
const legacyRetirement = /^Duplicate monitoring alert closed\. (?:Recovery is recorded on|The owner-visible incident remains) #\d+\. No credentials or trip data are included\.$/;
const syntheticMarker = "<!-- travel-monitoring-synthetic -->";
const syntheticRunMarker = "travel-monitoring-synthetic-run:";
const trackingRequiredMarker = "travel-monitoring-tracking:";
const syntheticRunsMarker = "travel-monitoring-synthetic-runs:";
const requiredMarker = "travel-monitoring-required:";
const trackingIssue = 109;
const failedConclusions = new Set(["failure", "timed_out", "cancelled", "action_required", "startup_failure", "stale"]);
const statusNames = new Set(["passed", "failed", "skipped", "not-configured", "unavailable"]);
const publicCheckNames = new Set(["public", "pwa", "static-build", "api-live", "anonymous-auth", "anonymous-mcp", "build-match", "expected-revision"]);
const requiredPublicChecks = ["pwa", "static-build", "api-live", "anonymous-auth", "anonymous-mcp", "build-match"];
const historyRuns = 10;
const historyAttempts = 3;
const artifactNames = new Map([
  ["EVIDENCE_FILE", "monitoring-evidence.json"], ["REPORT_FILE", "monitoring-report.md"], ["REPORT_JSON", "monitoring-report.json"],
]);
const guid = "(?:[0-9a-f]{32}|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})";
const commandNames = new Map([
  ["GITHUB_STEP_SUMMARY", new RegExp(`^step_summary_${guid}(?:_${guid})?$`, "i")],
  ["GITHUB_OUTPUT", new RegExp(`^set_output_${guid}(?:_${guid})?$`, "i")],
]);
const gateText = {
  public: "Public liveness and build identity",
  authenticated: "Owner-approved synthetic authenticated readiness",
  otel: "Azure OTel collection and privacy-safe export",
  recovery: "Recovery and a verified production baseline",
  approvals: "Owner approvals, notification access and external gates",
};

const revision = value => typeof value === "string" && revisionPattern.test(value) ? value.toLowerCase() : null;
const timestamp = value => typeof value === "string" && !Number.isNaN(Date.parse(value)) ? new Date(value).toISOString() : null;
const positive = value => /^\d+$/.test(String(value ?? "")) && Number(value) > 0 && Number.isSafeInteger(Number(value)) ? Number(value) : null;
const result = (status, reason) => ({ status, reason });
const publicFailed = checks => Object.entries(checks ?? {}).some(([key, check]) => publicCheckNames.has(key) && check.status === "failed");
export const publicGate = checks => publicFailed(checks) ? "failed" :
  requiredPublicChecks.every(key => checks?.[key]?.status === "passed") ? "observed" : "not-verified";
const botAuthored = item => item?.user?.login === "github-actions[bot]" && (!item.user.type || item.user.type === "Bot");
const marked = (item, marker) => botAuthored(item) && typeof item.body === "string" && item.body.includes(marker);

async function noSymlinks(path, directory = false, stat = lstat) {
  const root = parse(path).root;
  for (let current = path; ; current = dirname(current)) {
    let entry;
    try { entry = await stat(current); }
    catch (error) {
      if (error.code === "ENOENT" && current === path && !directory) {
        if (current === root) throw error;
        continue;
      }
      throw error;
    }
    if (entry.isSymbolicLink()) throw new Error("Monitoring paths must not use symlinks");
    if (current === path && !directory && !entry.isFile()) throw new Error("Monitoring output paths must be regular files");
    if ((current !== path || directory) && !entry.isDirectory()) throw new Error("Monitoring path parent must be a directory");
    if (current === root) break;
  }
}

async function trustedRunnerRoot(value) {
  if (typeof value !== "string" || !isAbsolute(value)) throw new Error("Monitoring paths require an absolute runner temporary directory");
  const supplied = resolve(value);
  const hosted = ["/home/runner/work/_temp", "/Users/runner/work/_temp", "D:\\a\\_temp"];
  for (const candidate of hosted) if (isAbsolute(candidate) && resolve(candidate) === supplied) return candidate;
  const temporary = tmpdir();
  const names = await readdir(temporary, { withFileTypes: true });
  for (const entry of names) {
    if (entry.isDirectory() && /^travel-monitoring(?:-paths|-cli|-outside)?-[A-Za-z0-9-]+$/.test(entry.name)) {
      const candidate = join(temporary, entry.name);
      if (candidate === supplied) return candidate;
    }
  }
  throw new Error("Monitoring runner temporary directory is not trusted");
}

export async function runnerPath(env, key, { stat = lstat } = {}) {
  const supplied = env[key];
  if (!supplied) return null;
  if (typeof supplied !== "string" || !isAbsolute(supplied))
    throw new Error("Monitoring paths require an absolute runner temporary directory");
  const root = await trustedRunnerRoot(env.RUNNER_TEMP);
  await noSymlinks(root, true, stat);
  const actualRoot = await realpath(root);
  const fixed = artifactNames.get(key);
  let expected;
  if (fixed) expected = join(actualRoot, fixed);
  else {
    const pattern = commandNames.get(key);
    if (!pattern) throw new Error("Unknown monitoring path");
    const commandDirectory = join(actualRoot, "_runner_file_commands");
    const name = supplied.slice(Math.max(supplied.lastIndexOf("/"), supplied.lastIndexOf("\\")) + 1);
    if (!pattern.test(name)) throw new Error("Invalid GitHub command file");
    expected = join(commandDirectory, name);
  }
  if (resolve(supplied) !== expected) throw new Error("Monitoring path must match its trusted runner location");
  await noSymlinks(expected, false, stat);
  return expected;
}

async function monitoringPaths(env) {
  return Object.fromEntries(await Promise.all([...artifactNames.keys(), ...commandNames.keys()].map(async key => [key, await runnerPath(env, key)])));
}

export function publicOrigin(value = defaultOrigin) {
  let url;
  try { url = new URL(value); } catch { return null; }
  if (url.protocol !== "https:" || url.username || url.password || url.pathname !== "/" || url.search || url.hash) return null;
  return productionOrigins.has(url.origin) ? url.origin : null;
}

function safeFetch(fetchImpl, url, options) {
  return fetchImpl(url, { ...options, redirect: "manual", signal: AbortSignal.timeout(10000) });
}

export async function request(fetchImpl, origin, path, { method = "GET", headers = {}, body, json = true } = {}) {
  let response;
  try {
    response = await safeFetch(fetchImpl, `${origin}${path}`, { method, headers, ...(body === undefined ? {} : { body: JSON.stringify(body) }) });
  } catch { return { status: 0, data: null }; }
  if (!json) {
    try { await response.body?.cancel(); } catch { /* The public status is sufficient. */ }
    return { status: response.status, data: null };
  }
  let data = null;
  try { data = await response.json(); } catch { /* Only fixed outcome codes are published. */ }
  return { status: response.status, data };
}

function checkResponse(response, expected, label) {
  if (response.status !== expected)
    throw new Error(`${label}: ${response.status >= 100 && response.status <= 599 ? `HTTP ${response.status}` : "network or timeout"}`);
  return response.data;
}

function jsonCondition(value, label) {
  if (!value) throw new Error(`${label}: unexpected response`);
}

const rpc = (id, method, params) => ({ jsonrpc: "2.0", id, method, ...(params ? { params } : {}) });
const mcpHeaders = { "Content-Type": "application/json", Accept: "application/json" };

async function publicChecks(origin, fetchImpl, checks) {
  const probe = async (key, fn) => {
    try { await fn(); checks[key] = result("passed", "verified"); }
    catch (error) { checks[key] = result("failed", error.message); }
  };
  let staticBuild = null;
  let apiBuild = null;
  await probe("pwa", async () => {
    checkResponse(await request(fetchImpl, origin, "/", { json: false }), 200, "PWA");
  });
  await probe("static-build", async () => {
    const data = checkResponse(await request(fetchImpl, origin, "/build.json"), 200, "Static build");
    staticBuild = revision(data?.buildId);
    jsonCondition(staticBuild, "Static build identifier");
  });
  await probe("api-live", async () => {
    const data = checkResponse(await request(fetchImpl, origin, "/api/live"), 200, "API liveness");
    jsonCondition(data?.status === "alive", "API liveness");
    apiBuild = revision(data?.buildId);
    jsonCondition(apiBuild, "API build identifier");
  });
  await probe("anonymous-auth", async () => {
    checkResponse(await request(fetchImpl, origin, "/api/v1/auth/session"), 401, "Anonymous session");
  });
  await probe("anonymous-mcp", async () => {
    checkResponse(await request(fetchImpl, origin, "/api/mcp", { method: "POST", headers: mcpHeaders, body: rpc(1, "tools/list") }), 401, "Anonymous MCP");
  });
  if (staticBuild && apiBuild) {
    checks["build-match"] = staticBuild === apiBuild ? result("passed", "matching static and API revision") : result("failed", "static and API revisions differ");
  } else checks["build-match"] = result("failed", "one or both public revisions unavailable");
  return { staticBuild, apiBuild };
}

async function authenticatedChecks(origin, credentials, fetchImpl, required = false) {
  const { session, csrf, tripId } = credentials;
  if (!origin) return result("skipped", "approved public origin unavailable");
  if (!session && !csrf && !tripId && !required) return result("skipped", "owner approval and synthetic environment credentials not configured");
  if (!session || !csrf || !tripId) return result("failed", "owner-approved mode requires synthetic session, CSRF and trip ID");
  if (!tokenPattern.test(session) || !tokenPattern.test(csrf) || !uuidPattern.test(tripId))
    return result("failed", "invalid synthetic credential or trip ID format");
  const cookie = `__Host-travel_session=${session}; __Host-travel_csrf=${csrf}`;
  const cookieHeaders = { Cookie: cookie };
  const mutationHeaders = { ...cookieHeaders, ...mcpHeaders, Origin: origin, "X-Travel-CSRF": csrf };
  let grant = null;
  let failure = null;
  try {
    const account = checkResponse(await request(fetchImpl, origin, "/api/v1/auth/session", { headers: cookieHeaders }), 200, "Synthetic session");
    jsonCondition(typeof account?.userId === "string" && typeof account?.sessionId === "string" && account.csrfToken === csrf, "Synthetic session identity");
    jsonCondition(account.isOwner === false, "Synthetic session must not be the global owner");
    const readiness = checkResponse(await request(fetchImpl, origin, "/api/v1/health", { headers: cookieHeaders }), 200, "Persistence readiness");
    jsonCondition(readiness?.status === "ok", "Persistence readiness");
    const issued = checkResponse(await request(fetchImpl, origin, "/api/v1/mcp/authorizations", {
      method: "POST", headers: mutationHeaders, body: { tripId, scope: "read", expiresInSeconds: 300 },
    }), 201, "Synthetic MCP grant");
    if (typeof issued?.id === "string" && uuidPattern.test(issued.id)) grant = issued.id;
    jsonCondition(grant && typeof issued?.token === "string" && tokenPattern.test(issued.token) &&
      issued.tripId === tripId && issued.scope === "read", "Synthetic MCP grant");
    const bearer = { ...mcpHeaders, Authorization: `Bearer ${issued.token}` };
    const tools = checkResponse(await request(fetchImpl, origin, "/api/mcp", {
      method: "POST", headers: bearer, body: rpc(2, "tools/list"),
    }), 200, "Synthetic MCP tools");
    jsonCondition(tools?.jsonrpc === "2.0" && tools.id === 2 && !tools.error &&
      Array.isArray(tools.result?.tools) && tools.result.tools.some(tool => tool.name === "travel.get_trip"), "Synthetic MCP tools");
    const trip = checkResponse(await request(fetchImpl, origin, "/api/mcp", {
      method: "POST", headers: bearer, body: rpc(3, "tools/call", { name: "travel.get_trip", arguments: { tripId } }),
    }), 200, "Synthetic MCP trip");
    jsonCondition(trip?.jsonrpc === "2.0" && trip.id === 3 && !trip.error && trip.result?.isError === false &&
      trip.result?.structuredContent?.tripId === tripId, "Synthetic MCP trip");
  } catch (error) {
    failure = error.message;
  } finally {
    if (grant) {
      try {
        const revoked = checkResponse(await request(fetchImpl, origin, `/api/v1/mcp/authorizations/${grant}`, {
          method: "DELETE", headers: mutationHeaders,
        }), 200, "Synthetic MCP revocation");
        jsonCondition(revoked?.revoked === true && revoked.id === grant, "Synthetic MCP revocation");
      } catch (error) { failure = failure ? `${failure}; ${error.message}` : error.message; }
    }
  }
  return failure ? result("failed", failure) : result("passed", "synthetic session, persistence and read-only MCP verified");
}

export async function collectEvidence({
  origin = defaultOrigin, expectedRevision, authenticatedEnabled = false, session, csrf, tripId,
  syntheticFailure = false, runAttempt = 1, owner = defaultOwner, actor, workflowRevision, runId, event,
  now = new Date().toISOString(), fetchImpl = fetch,
}) {
  const root = publicOrigin(origin);
  const expected = revision(expectedRevision);
  const requested = syntheticFailure === true || syntheticFailure === "true";
  const attempt = positive(runAttempt) ?? 1;
  const evidence = {
    schema: 1, workflowRevision: revision(workflowRevision), runId: positive(runId), attempt, event: event === "schedule" ? "schedule" : "workflow_dispatch",
    observedAt: timestamp(now), origin: root, staticBuild: null, apiBuild: null, expectedRevision: expected,
    checks: {}, syntheticFailureRequested: requested, syntheticFailureTriggered: false, finalized: false, gates: {},
  };
  if (!root) {
    evidence.checks.public = result("failed", "public origin is not an approved HTTPS production origin");
  } else {
    const builds = await publicChecks(root, fetchImpl, evidence.checks);
    evidence.staticBuild = builds.staticBuild;
    evidence.apiBuild = builds.apiBuild;
  }
  const explicit = authenticatedEnabled === true || authenticatedEnabled === "true";
  const invalid = authenticatedEnabled && authenticatedEnabled !== true && authenticatedEnabled !== "true" && authenticatedEnabled !== "false";
  evidence.checks.authenticated = await authenticatedChecks(root, { session, csrf, tripId }, fetchImpl, explicit);
  if (invalid)
    evidence.checks.authenticated = result("failed", "authenticated enablement must be true or false");
  if (expected && evidence.staticBuild && evidence.apiBuild)
    evidence.checks["expected-revision"] = evidence.staticBuild === expected && evidence.apiBuild === expected ?
      result("passed", "matches the expected production revision") : result("failed", "public revision differs from expected production revision");
  else if (expected) evidence.checks["expected-revision"] = result("failed", "expected production revision cannot be compared");
  else if (expectedRevision) evidence.checks["expected-revision"] = result("failed", "configured expected revision is invalid");
  else evidence.checks["expected-revision"] = result("skipped", "no verified production baseline or explicit expected revision");
  if (requested && (!ownerPattern.test(owner) || owner.toLowerCase() !== defaultOwner ||
    typeof actor !== "string" || actor.toLowerCase() !== defaultOwner))
    evidence.checks.synthetic = result("failed", "synthetic failure requires owner dispatch approval");
  else if (requested && attempt === 1) {
    evidence.syntheticFailureTriggered = true;
    evidence.checks.synthetic = result("failed", "intentional synthetic failure; rerun this same run to clear it");
  } else if (requested)
    evidence.checks.synthetic = result("passed", "synthetic failure cleared by rerun");
  else evidence.checks.synthetic = result("skipped", "not requested");
  evidence.checks["synthetic-denied"] = requested && evidence.checks.synthetic.status === "failed" && evidence.syntheticFailureTriggered !== true ?
    result("failed", "synthetic dispatch was not owner-approved") : result("passed", "no rejected synthetic dispatch");
  evidence.status = Object.values(evidence.checks).some(check => check.status === "failed") ? "failed" : "passed";
  evidence.gates = {
    public: publicGate(evidence.checks),
    authenticated: evidence.checks.authenticated.status === "skipped" ? "owner-blocked" :
      evidence.checks.authenticated.status === "passed" ? "live-verified" : "failed",
    otel: "not-verified",
    recovery: "not-verified",
    approvals: "owner-action-required",
  };
  return evidence;
}

export class GitHub {
  constructor(repository, token, fetchImpl = fetch) {
    if (!repositoryPattern.test(repository ?? "") || !token) throw new Error("GitHub repository and token are required");
    this.repository = repository;
    this.token = token;
    this.fetch = fetchImpl;
  }
  async request(path, { method = "GET", body, allowNotFound = false } = {}) {
    let response;
    try {
      response = await safeFetch(this.fetch, `https://api.github.com/repos/${this.repository}${path}`, {
        method, headers: { Accept: "application/vnd.github+json", Authorization: `Bearer ${this.token}`,
          "X-GitHub-Api-Version": "2022-11-28", "User-Agent": "Travel-monitoring",
          ...(body === undefined ? {} : { "Content-Type": "application/json" }) },
        ...(body === undefined ? {} : { body: JSON.stringify(body) }),
      });
    } catch { throw new Error("GitHub API network or timeout"); }
    if (allowNotFound && response.status === 404) return null;
    if (!response.ok) throw new Error(`GitHub API HTTP ${response.status}`);
    if (response.status === 204) return null;
    try { return await response.json(); } catch { throw new Error("GitHub API invalid JSON"); }
  }
  async pages(path, key, max = 4) {
    const all = [];
    for (let page = 1; page <= max; page++) {
      const response = await this.request(`${path}${path.includes("?") ? "&" : "?"}per_page=100&page=${page}`);
      const values = Array.isArray(response) ? response : response?.[key];
      if (!Array.isArray(values)) throw new Error("GitHub API invalid list");
      all.push(...values);
      if (values.length < 100) break;
    }
    return all;
  }
}

function workflowRun(run) {
  return {
    id: positive(run?.id), attempt: positive(run?.run_attempt), revision: revision(run?.head_sha),
    event: run?.event, conclusion: typeof run?.conclusion === "string" ? run.conclusion : null,
    at: timestamp(run?.updated_at ?? run?.created_at), branch: typeof run?.head_branch === "string" ? run.head_branch : null,
  };
}

function uniqueRuns(runs) {
  return [...new Map(runs.filter(run => run.id).map(run => [`${run.id}:${run.attempt ?? 1}`, run])).values()]
    .sort((a, b) => (b.at ?? "").localeCompare(a.at ?? "") || b.id - a.id || (b.attempt ?? 1) - (a.attempt ?? 1));
}

export async function history(github, { branch = "main", currentId, attempt = 1 }) {
  const [scheduled, manual] = await Promise.all([
    github.pages(`/actions/workflows/monitoring.yml/runs?branch=${encodeURIComponent(branch)}&event=schedule`, "workflow_runs"),
    github.pages(`/actions/workflows/monitoring.yml/runs?branch=${encodeURIComponent(branch)}&event=workflow_dispatch`, "workflow_runs"),
  ]);
  const runs = uniqueRuns([...scheduled, ...manual].map(workflowRun).filter(run => run.id !== currentId && run.conclusion));
  const recent = [...new Map(runs.map(run => [run.id, run])).values()].slice(0, historyRuns);
  const previousAttempts = [];
  if (currentId && attempt > 1) recent.push({ id: currentId, attempt });
  const attempts = recent.flatMap(run => {
    const last = run.attempt ?? 1;
    const earlier = [];
    for (let prior = last - 1; prior >= Math.max(1, last - historyAttempts); prior--) earlier.push([run.id, prior]);
    return earlier;
  });
  for (let index = 0; index < attempts.length; index += 8) {
    const batch = attempts.slice(index, index + 8);
    const previous = await Promise.all(batch.map(([id, prior]) =>
      github.request(`/actions/runs/${id}/attempts/${prior}`, { allowNotFound: true })));
    for (const data of previous) {
      if (data?.conclusion) previousAttempts.push(workflowRun(data));
    }
  }
  const all = uniqueRuns([...runs, ...previousAttempts]);
  return {
    lastSuccess: all.find(run => run.conclusion === "success") ?? null,
    failures: all.filter(run => failedConclusions.has(run.conclusion)).slice(0, 5),
  };
}

async function tagRevision(github, ref) {
  const first = await github.request(`/git/ref/tags/${encodeURIComponent(ref)}`, { allowNotFound: true });
  if (!first?.object) return null;
  let object = first.object;
  for (let depth = 0; depth < 11; depth++) {
    if (object.type === "commit") return revision(object.sha);
    if (object.type !== "tag" || !revision(object.sha)) return null;
    const tag = await github.request(`/git/tags/${revision(object.sha)}`, { allowNotFound: true });
    if (!tag?.object) return null;
    object = tag.object;
  }
  return null;
}

export async function releaseRollout(github) {
  const states = await Promise.all(["in_progress", "queued"].map(status =>
    github.pages(`/actions/workflows/azure-deploy.yml/runs?event=workflow_dispatch&status=${status}`, "workflow_runs", 2)));
  const runs = uniqueRuns(states.flat().map(workflowRun));
  for (const run of runs) {
    if (!run.id || !(run.branch === "main" || (run.revision && /^v[0-9A-Za-z._-]+$/.test(run.branch ?? "") &&
      await tagRevision(github, run.branch) === run.revision))) continue;
    const jobs = await github.pages(`/actions/runs/${run.id}/jobs`, "jobs", 2);
    if (jobs.some(job => job.name === "production" && !job.conclusion &&
      ["queued", "in_progress", "waiting", "requested", "pending"].includes(job.status))) return true;
  }
  return false;
}

export async function releaseBaseline(github) {
  const runs = await github.pages("/actions/workflows/azure-deploy.yml/runs?event=workflow_dispatch&status=success", "workflow_runs", 3);
  const cutoff = Date.now() - 90 * 24 * 60 * 60 * 1000;
  const candidates = uniqueRuns(runs.map(workflowRun)).filter(run => run.id && run.attempt && run.revision &&
    (!run.at || Date.parse(run.at) >= cutoff) &&
    (run.conclusion === "success" || !run.conclusion) && (run.branch === "main" || /^v[0-9A-Za-z._-]+$/.test(run.branch ?? "")));
  const qualifying = [];
  for (let index = 0; index < candidates.length; index += 8) {
    const batch = candidates.slice(index, index + 8);
    const jobs = await Promise.all(batch.map(run => github.pages(`/actions/runs/${run.id}/jobs`, "jobs", 2)));
    const verified = [];
    for (const [index, run] of batch.entries()) {
      if (run.branch !== "main" && await tagRevision(github, run.branch) !== run.revision) continue;
      const production = jobs[index].find(job => job.name === "production" && job.conclusion === "success" &&
        (!job.run_attempt || positive(job.run_attempt) === run.attempt) && timestamp(job.completed_at) &&
        job.steps?.some(step => step.name === "Verify production Azure surface" && step.conclusion === "success") &&
        job.steps?.some(step => step.name === "Save verified production artifact for recovery" && step.conclusion === "success"));
      if (production) verified.push({ run, completedAt: timestamp(production.completed_at) });
    }
    const artifacts = await Promise.all(verified.map(({ run }) => github.pages(`/actions/runs/${run.id}/artifacts`, "artifacts", 2)));
    for (const [index, { run, completedAt }] of verified.entries()) {
      const name = `azure-production-known-good-${run.id}-${run.attempt}`;
      const found = artifacts[index].some(artifact => artifact.name === name && artifact.expired === false &&
        (!artifact.workflow_run?.id || positive(artifact.workflow_run.id) === run.id) &&
        (!artifact.expires_at || (timestamp(artifact.expires_at) && Date.parse(artifact.expires_at) > Date.now())));
      if (found) qualifying.push({ ...run, completedAt });
    }
  }
  qualifying.sort((a, b) => b.completedAt.localeCompare(a.completedAt) || b.id - a.id);
  return qualifying[0] ?? null;
}

export function applyBaseline(evidence, baseline, rollout = false) {
  if (!evidence || evidence.expectedRevision || !baseline?.revision || evidence.checks["expected-revision"]?.status !== "skipped") return evidence;
  evidence.expectedRevision = baseline.revision;
  if (evidence.staticBuild && evidence.apiBuild) {
    evidence.checks["expected-revision"] = evidence.staticBuild === baseline.revision && evidence.apiBuild === baseline.revision ?
      result("passed", "matches the latest verified production revision") : rollout ?
        result("skipped", "production rollout active; discovered baseline comparison pending") :
        result("failed", "public revision differs from latest verified production revision");
    if (evidence.checks["expected-revision"].status === "failed") evidence.status = "failed";
  }
  return evidence;
}

async function rememberAlertCandidates(issues, { knownNumber, candidateNumbers, recordCandidates }) {
  if (!candidateNumbers) return;
  const known = positive(knownNumber);
  const count = candidateNumbers.size;
  for (const issue of issues) {
    const number = positive(issue.number);
    if (number && number !== known) candidateNumbers.add(number);
  }
  if (candidateNumbers.size > count) await recordCandidates?.([...candidateNumbers]);
}

async function trustedAlerts(github, options = {}) {
  const issues = await github.pages("/issues?state=all&sort=created&direction=desc&creator=github-actions%5Bbot%5D", "issues", Infinity);
  const eligible = issue => issue && !issue.pull_request && [alertTitle, legacyAlertTitle].includes(issue.title) &&
    marked(issue, alertMarker) && !marked(issue, retiredAlertMarker);
  const matching = new Map(issues.filter(eligible).map(issue => [issue.number, issue]));
  const known = positive(options.knownNumber);
  const refresh = new Set(options.candidateNumbers);
  if (known && matching.get(known)?.state !== "open") refresh.add(known);
  await rememberAlertCandidates([...matching.values()].filter(issue => issue.state === "open"), options);
  for (const number of refresh) {
    const direct = await github.request(`/issues/${number}`, { allowNotFound: true });
    if (eligible(direct) && direct.number === number) matching.set(number, direct);
    else matching.delete(number);
  }
  const confirmed = await Promise.all([...matching.values()].map(async issue => {
    if (issue.state !== "open" || !await hasLegacyRetirement(github, issue)) return issue;
    // Older workflows posted the comment before closing, so confirm the close succeeded.
    const direct = await github.request(`/issues/${issue.number}`, { allowNotFound: true });
    return eligible(direct) && direct.state === "open" ? direct : null;
  }));
  return confirmed.filter(Boolean);
}

export async function openAlert(github, options = {}) {
  return mergedIncident(await trustedAlerts(github, options), options.knownNumber).issue;
}

async function hasLegacyRetirement(github, issue) {
  const comments = await github.pages(`/issues/${issue.number}/comments`, "comments", Infinity);
  return comments.some(comment => botAuthored(comment) && legacyRetirement.test(comment.body));
}

async function reusableAlert(github, alerts, options) {
  const reusable = alerts.filter(issue => issue.state === "closed" && issue.state_reason !== "duplicate");
  const known = reusable.findIndex(issue => issue.number === positive(options.knownNumber));
  if (known > 0) reusable.unshift(...reusable.splice(known, 1));
  await rememberAlertCandidates(reusable, options);
  for (const issue of reusable) {
    if (issue.state_reason === "completed" && await hasLegacyRetirement(github, issue)) continue;
    return issue;
  }
  return null;
}

async function retireDuplicates(github, primaryNumber, duplicates, cleared) {
  for (const extra of duplicates) {
    await github.request(`/issues/${extra.number}/comments`, { method: "POST", body: { body: cleared ?
      `Duplicate monitoring alert closed. Recovery is recorded on #${primaryNumber}. No credentials or trip data are included.` :
      `Duplicate monitoring alert closed. The owner-visible incident remains #${primaryNumber}. No credentials or trip data are included.` } });
    const body = `${extra.body}\n\n${retiredAlertMarker}`;
    await github.request(`/issues/${extra.number}`, { method: "PATCH", body: { title: alertTitle, body, state: "closed", state_reason: "completed" } });
  }
}

function actionUrl(repository, id, attempt) {
  return `https://github.com/${repository}/actions/runs/${id}${attempt ? `/attempts/${attempt}` : ""}`;
}

function safeText(value) {
  return typeof value === "string" && value.length <= 160 ? value.replace(/[`|<>\r\n]/g, "") : "unavailable";
}

function revisionLink(repository, value) {
  const hash = revision(value);
  return hash ? `[\`${hash}\`](https://github.com/${repository}/commit/${hash})` : "unavailable";
}

export function dashboard(evidence, { repository, baseline = null, lastSuccess = null, failures = [], alert = null, warnings = [] } = {}) {
  const known = evidence ?? { status: "failed", checks: {}, gates: {}, workflowRevision: null, staticBuild: null, apiBuild: null };
  const current = known.runId ? { id: known.runId, attempt: known.attempt, revision: known.workflowRevision, at: known.observedAt, conclusion: known.status === "passed" ? "checks-passed" : "failed" } : null;
  const allFailures = uniqueRuns([...failures, ...(known.status === "failed" && current ? [current] : [])]).slice(0, 5);
  const latestSuccess = known.status === "passed" && current ? current : lastSuccess;
  const expectedRevision = known.expectedRevision ?? baseline?.revision;
  const lines = [
    "# M01 operational monitoring",
    "",
    `Current checks: **${known.status === "passed" ? "passed" : "failed"}**. Refreshed: ${known.observedAt ?? "unavailable"}.`,
    "",
    "| Evidence | Value |",
    "| --- | --- |",
    `| Workflow revision | ${revisionLink(repository, known.workflowRevision)} |`,
    `| Public origin | ${known.origin ?? "unavailable"} |`,
    `| Public static revision | ${revisionLink(repository, known.staticBuild)} |`,
    `| Public API revision | ${revisionLink(repository, known.apiBuild)} |`,
    `| Expected production revision | ${expectedRevision ? revisionLink(repository, expectedRevision) : "unverified; public revisions must still match"} |`,
    `| Latest verified production baseline | ${baseline ? `[run ${baseline.id}](${actionUrl(repository, baseline.id, baseline.attempt)}) (${revisionLink(repository, baseline.revision)})` : "unverified; no saved baseline found"} |`,
    `| Production job completion | ${baseline?.completedAt ?? "unavailable"} |`,
    `| Last successful check | ${latestSuccess ? `[run ${latestSuccess.id}, attempt ${latestSuccess.attempt ?? 1}](${actionUrl(repository, latestSuccess.id, latestSuccess.attempt)}) (${latestSuccess.at ?? "unavailable"})` : "none observed in available GitHub history"} |`,
    `| Current workflow run | ${current ? `[run ${current.id}, attempt ${current.attempt}](${actionUrl(repository, current.id, current.attempt)})` : "unavailable"} |`,
    `| Native owner alert | ${alert ? `[issue #${alert.number}](https://github.com/${repository}/issues/${alert.number}) (open when checked${known.status === "passed" ? "; recovery closes it if notification succeeds" : ""})` : `none open when checked${known.status === "failed" ? "; failure notification follows if available" : ""}`} |`,
    "",
    "## Checks",
    "",
    "| Check | Outcome | Safe evidence |",
    "| --- | --- | --- |",
  ];
  for (const [key, value] of Object.entries(known.checks ?? {}))
    lines.push(`| ${safeText(key)} | ${statusNames.has(value.status) ? value.status : "unavailable"} | ${safeText(value.reason)} |`);
  if (!Object.keys(known.checks ?? {}).length) lines.push("| checks | unavailable | workflow evidence could not be collected |");
  lines.push("", "## Failures (latest five, GitHub history)", "", "History includes up to three prior attempts for the 10 most recent distinct runs and the current run when available.", "");
  if (allFailures.length) for (const failure of allFailures)
    lines.push(`- [Run ${failure.id}, attempt ${failure.attempt ?? 1}](${actionUrl(repository, failure.id, failure.attempt)}): ${safeText(failure.conclusion)} (${failure.at ?? "unavailable"}).`);
  else lines.push("- None observed in available GitHub history.");
  lines.push("", "## External gates", "", "| Gate | State |", "| --- | --- |");
  for (const [key, value] of Object.entries(gateText))
    lines.push(`| ${value} | ${safeText(known.gates?.[key] ?? "not-verified")} |`);
  lines.push("", "Public checks do not prove authenticated readiness, Azure OTel or recovery. Local tests are not live evidence.");
  lines.push("", "Refresh: every six hours at minute 17 UTC plus manual dispatch; GitHub scheduling can be delayed. Artifact retention: up to 14 days, capped by the repository's GitHub Actions retention policy. See the run's Artifacts for availability. GitHub issue history is separate. No Azure monitoring service, external collector or paid dashboard is used.");
  if (warnings.length) lines.push("", `Evidence lookup warnings: ${warnings.map(safeText).join("; ")}.`);
  lines.push("", `[Monitoring workflow](https://github.com/${repository}/actions/workflows/monitoring.yml) · [Monitoring documentation](https://github.com/${repository}/blob/main/docs/m01-monitoring.md) · [M01 evidence](https://github.com/${repository}/blob/main/docs/m01-evidence.md) · [#45](https://github.com/${repository}/issues/45) · [#109](https://github.com/${repository}/issues/109) · [#110](https://github.com/${repository}/issues/110)`);
  return lines.join("\n") + "\n";
}

function alertBody(evidence, repository, owner) {
  const failures = Object.entries(evidence.checks ?? {}).filter(([, check]) => check.status === "failed").map(([key]) => key);
  const lines = [alertMarker, "", "M01 operational monitoring detected a failure.", "",
    `Owner: @${owner}`, "", `Run: ${actionUrl(repository, evidence.runId, evidence.attempt)}`,
    `Observed: ${evidence.observedAt}`, `Failed checks: ${failures.join(", ") || "workflow evidence unavailable"}.`,
    "", "The synthetic failure, when requested, occurs only on attempt 1. Rerun the same workflow run to clear it if public and owner-approved checks pass.",
    "", "No credentials or trip data are published. [Monitoring dashboard](https://github.com/" + repository + "/actions/workflows/monitoring.yml)."];
  if (evidence.syntheticFailureTriggered === true) lines.push("", syntheticMarker, `<!-- ${syntheticRunMarker}${evidence.runId} -->`,
    `<!-- travel-monitoring-synthetic-run-id:${evidence.runId} -->`);
  for (const run of evidence.trackingRuns ?? []) lines.push("", `<!-- ${trackingRequiredMarker}${run} -->`);
  if (evidence.syntheticRuns) lines.push("", `<!-- ${syntheticRunsMarker}${evidence.syntheticRuns.join(",")} -->`);
  if (evidence.requiredChecks?.length) lines.push("", `<!-- ${requiredMarker}${evidence.requiredChecks.join(",")} -->`);
  return lines.join("\n");
}

const checkKey = /^[a-z][a-z0-9-]*$/;
const currentFailures = evidence => Object.entries(evidence?.checks ?? {}).filter(([, check]) => check.status === "failed")
  .map(([key]) => key === "synthetic" && evidence.syntheticFailureRequested && evidence.syntheticFailureTriggered !== true ? "synthetic-denied" : key);
const previousRequirements = issue => {
  const marker = issue?.body?.match(/<!-- travel-monitoring-required:([a-z0-9,-]+) -->/)?.[1];
  const legacy = issue?.body?.match(/Failed checks: ([a-z0-9, -]+)\./)?.[1];
  return [...new Set((marker ?? legacy ?? "").split(",").map(key => key.trim()).filter(key => checkKey.test(key)))];
};
const satisfied = (key, evidence) => key === "public" ? publicGate(evidence.checks) === "observed" :
  evidence.checks?.[key]?.status === "passed";
const outstanding = (issue, evidence) => issue?.state === "open" ?
  previousRequirements(issue).filter(key => !satisfied(key, evidence)) : [];
const trackingRuns = issue => {
  if (issue?.state !== "open" || !marked(issue, alertMarker)) return [];
  const explicit = issue.body.match(/<!-- travel-monitoring-synthetic-runs:([\d,]*) -->/);
  const own = [...issue.body.matchAll(/<!-- travel-monitoring-tracking:(\d+) -->/g)].map(match => positive(match[1]));
  if (explicit) return [...new Set(explicit[1].split(",").map(positive).filter(Boolean))];
  return [...new Set(own.filter(Boolean))];
};
const originRuns = issue => {
  if (issue?.state === "closed" || !marked(issue, syntheticMarker)) return [];
  const ours = [...issue.body.matchAll(/<!-- travel-monitoring-synthetic-run:(\d+) -->/g)].map(match => positive(match[1]));
  const main = positive(issue.body.match(/<!-- travel-monitoring-synthetic-run-id:(\d+) -->/)?.[1]);
  return [...new Set([...ours, main].filter(Boolean))];
};

function setRequirements(body, requirements) {
  const marker = `<!-- ${requiredMarker}${requirements.join(",")} -->`;
  return /<!-- travel-monitoring-required:[a-z0-9,-]+ -->/.test(body) ?
    body.replace(/<!-- travel-monitoring-required:[a-z0-9,-]+ -->/, marker) : `${body}\n\n${marker}`;
}

function setSyntheticRuns(body, runs) {
  const marker = `<!-- ${syntheticRunsMarker}${runs.join(",")} -->`;
  const normalized = body.replace(/<!-- travel-monitoring-tracking:\d+ -->\n?/g, "");
  const withList = /<!-- travel-monitoring-synthetic-runs:[\d,]* -->/.test(normalized) ?
    normalized.replace(/<!-- travel-monitoring-synthetic-runs:[\d,]* -->/, marker) : `${normalized}\n${marker}`;
  return withList + runs.map(run => `\n<!-- ${trackingRequiredMarker}${run} -->`).join("");
}

function mergedIncident(alerts, knownNumber) {
  const open = alerts.filter(issue => issue.state === "open").sort((a, b) => a.number - b.number);
  const stored = open.find(issue => issue.number === positive(knownNumber)) ?? open[0] ?? null;
  if (!stored || open.length < 2) return { issue: stored, open, stored };
  const requirements = [...new Set(open.flatMap(previousRequirements))];
  const tracking = [...new Set(open.flatMap(trackingRuns))];
  const origins = [...new Set(open.flatMap(originRuns))];
  let body = stored.body ?? "";
  if (open.some(item => marked(item, syntheticMarker)) && !body.includes(syntheticMarker)) body += `\n\n${syntheticMarker}`;
  for (const run of origins) {
    if (!body.includes(`<!-- ${syntheticRunMarker}${run} -->`)) body += `\n<!-- ${syntheticRunMarker}${run} -->`;
    if (!body.includes(`<!-- travel-monitoring-synthetic-run-id:${run} -->`)) body += `\n<!-- travel-monitoring-synthetic-run-id:${run} -->`;
  }
  if (requirements.length) body = setRequirements(body, requirements);
  if (tracking.length || open.some(item => /travel-monitoring-synthetic-runs:/.test(item.body ?? ""))) body = setSyntheticRuns(body, tracking);
  return { issue: { ...stored, body }, open, stored };
}

export async function notify(github, evidence, options = {}) {
  const { owner = defaultOwner, knownNumber, finalizeRecovery = true, recordAlert } = options;
  if (!ownerPattern.test(owner)) throw new Error("MONITORING_OWNER must be a GitHub username");
  if (!evidence?.runId || !evidence.observedAt) throw new Error("Monitoring run identity and evidence are required");
  const alerts = await trustedAlerts(github, options);
  const { issue: active, open, stored } = mergedIncident(alerts, knownNumber);
  const issue = active ?? (evidence.status === "failed" ? await reusableAlert(github, alerts, options) : null);
  if (issue) await recordAlert?.(issue.number);
  if (stored && issue?.state === "open" && issue.body !== stored.body)
    await github.request(`/issues/${issue.number}`, { method: "PATCH", body: { title: alertTitle, body: issue.body } });
  const finish = async result => {
    if (result?.number) await retireDuplicates(github, result.number, open.filter(item => item.number !== result.number), result.action === "closed");
    return result;
  };
  const previous = issue?.state === "open" ? previousRequirements(issue) : [];
  const required = [...new Set([...(evidence.status === "failed" ? previous : outstanding(issue, evidence)), ...currentFailures(evidence)])];
  evidence.requiredChecks = required;
  const priorTracking = trackingRuns(issue);
  const priorOrigins = originRuns(issue);
  let tracking = [...new Set([...priorTracking, ...(evidence.syntheticFailureTriggered === true ? [evidence.runId] : []),
    ...(Array.isArray(evidence.trackingRuns) ? evidence.trackingRuns.filter(positive) : [])])];
  const delivered = [...(evidence.trackingDeliveredRuns ?? []), ...(evidence.checks?.["notification-tracking"]?.status === "passed" ? [evidence.runId] : [])];
  if (evidence.status === "passed" && evidence.attempt > 1 && evidence.checks?.synthetic?.status === "passed")
    tracking = tracking.filter(run => !delivered.includes(run));
  if (tracking.length && !required.includes("synthetic")) required.push("synthetic");
  else if (!tracking.length && required.includes("synthetic") && previous.includes("synthetic") && evidence.status === "passed" &&
    evidence.attempt > 1 && evidence.checks?.synthetic?.status === "passed" && delivered.includes(evidence.runId))
    required.splice(required.indexOf("synthetic"), 1);
  if (evidence.status === "failed" && previous.includes("synthetic") && !required.includes("synthetic")) required.push("synthetic");
  evidence.trackingRuns = tracking;
  if (tracking.length || /travel-monitoring-synthetic-runs:/.test(issue?.body ?? "")) evidence.syntheticRuns = tracking;
  if (evidence.status === "passed") {
    if (issue?.state === "open") {
      const remaining = required.filter(key => key === "synthetic" && tracking.length ? true : !satisfied(key, evidence));
      if (tracking.length && Array.isArray(evidence.trackingDeliveredRuns) && !remaining.includes("notification-tracking"))
        remaining.push("notification-tracking");
      if (remaining.length) {
        let body = setRequirements(issue.body, remaining.filter(key => key !== "notification-tracking"));
        if (tracking.length || /travel-monitoring-synthetic-runs:/.test(body)) body = setSyntheticRuns(body, tracking);
        if (issue.title !== alertTitle || body !== issue.body) await github.request(`/issues/${issue.number}`, { method: "PATCH", body: { title: alertTitle, body } });
        return finish({ action: "pending", number: issue.number, remaining });
      }
      if (!finalizeRecovery) return finish({ action: "pending", number: issue.number, remaining });
      await github.request(`/issues/${issue.number}/comments`, { method: "POST", body: {
        body: `Recovery verified: [run ${evidence.runId}, attempt ${evidence.attempt}](${actionUrl(github.repository, evidence.runId, evidence.attempt)}). @${owner}, this alert is cleared. No trip data or credentials are included.`,
      } });
      await github.request(`/issues/${issue.number}`, { method: "PATCH", body: { title: alertTitle, state: "closed", state_reason: "completed" } });
      return finish({ action: "closed", number: issue.number });
    }
    return finish({ action: "none" });
  }
  const historicalSynthetic = issue?.state === "open" && marked(issue, syntheticMarker);
  let body = alertBody(evidence, github.repository, owner);
  if (historicalSynthetic && !body.includes(syntheticMarker)) {
    body += `\n\n${syntheticMarker}`;
  }
  for (const run of priorOrigins) {
    if (!body.includes(`<!-- ${syntheticRunMarker}${run} -->`)) body += `\n<!-- ${syntheticRunMarker}${run} -->`;
    if (!body.includes(`<!-- travel-monitoring-synthetic-run-id:${run} -->`)) body += `\n<!-- travel-monitoring-synthetic-run-id:${run} -->`;
  }
  for (const run of tracking) if (!body.includes(`<!-- ${trackingRequiredMarker}${run} -->`)) body += `\n<!-- ${trackingRequiredMarker}${run} -->`;
  if (tracking.length || /travel-monitoring-synthetic-runs:/.test(issue?.body ?? "")) body = setSyntheticRuns(body, tracking);
  if (issue?.state === "open") {
    const changedSynthetic = issue.body.includes(syntheticMarker) !== (evidence.syntheticFailureTriggered === true || historicalSynthetic);
    if (changedSynthetic || !issue.body.includes(actionUrl(github.repository, evidence.runId, evidence.attempt))) {
      await github.request(`/issues/${issue.number}/comments`, { method: "POST", body: {
        body: `Monitoring failure remains active: [run ${evidence.runId}, attempt ${evidence.attempt}](${actionUrl(github.repository, evidence.runId, evidence.attempt)}). ${evidence.syntheticFailureTriggered === true ? "This is an intentional synthetic failure." : "See the workflow dashboard for safe failure categories."}`,
      } });
    }
    await github.request(`/issues/${issue.number}`, { method: "PATCH", body: { title: alertTitle, body } });
    return finish({ action: "updated", number: issue.number });
  }
  if (issue?.state === "closed") {
    await github.request(`/issues/${issue.number}`, { method: "PATCH", body: { title: alertTitle, body, state: "open", assignees: [owner] } });
    await github.request(`/issues/${issue.number}/comments`, { method: "POST", body: {
      body: `Monitoring failure reopened this alert: [run ${evidence.runId}, attempt ${evidence.attempt}](${actionUrl(github.repository, evidence.runId, evidence.attempt)}). @${owner}`,
    } });
    return finish({ action: "reopened", number: issue.number });
  }
  const created = await github.request("/issues", { method: "POST", body: { title: alertTitle, body, assignees: [owner] } });
  const number = positive(created?.number);
  if (!number) throw new Error("GitHub alert creation returned no issue number");
  await recordAlert?.(number);
  return finish({ action: "created", number });
}

export async function notifyTrackingIssue(github, evidence, owner = defaultOwner, incident = null) {
  if (!ownerPattern.test(owner)) throw new Error("MONITORING_OWNER must be a GitHub username");
  if (!evidence?.runId || !evidence.syntheticFailureRequested) return { action: "none" };
  const failureMarker = `<!-- travel-monitoring-synthetic-run:${evidence.runId}:failure -->`;
  const recoveryMarker = `<!-- travel-monitoring-synthetic-run:${evidence.runId}:recovery -->`;
  const failure = evidence.attempt === 1 && evidence.syntheticFailureTriggered === true && evidence.checks?.synthetic?.status === "failed";
  const recovery = evidence.attempt > 1 && evidence.status === "passed" && evidence.checks?.synthetic?.status === "passed";
  if (!failure && !recovery) return { action: "none" };
  const comments = await github.pages(`/issues/${trackingIssue}/comments`, "comments", Infinity);
  if (failure && comments.some(comment => marked(comment, failureMarker))) return { action: "none" };
  if (recovery && comments.some(comment => marked(comment, recoveryMarker))) return { action: "none" };
  if (recovery && !comments.some(comment => marked(comment, failureMarker))) {
    if (!originRuns(incident).includes(evidence.runId)) return { action: "missing-failure", number: trackingIssue };
    await github.request(`/issues/${trackingIssue}/comments`, { method: "POST", body: { body:
      `${failureMarker}\n@${owner}: the trusted native incident confirms the owner-approved synthetic failure on attempt 1 of [run ${evidence.runId}](${actionUrl(github.repository, evidence.runId, 1)}). This retries the earlier tracking notification; no credentials or trip data are included.`,
    } });
  }
  const url = actionUrl(github.repository, evidence.verifyingRunId ?? evidence.runId, evidence.verifyingAttempt ?? evidence.attempt);
  const body = failure ?
    `${failureMarker}\n@${owner}: owner-approved synthetic monitoring failure on [run ${evidence.runId}, attempt ${evidence.attempt}](${url}). The real checks are reported separately. Rerun this same workflow run to verify recovery. No credentials or trip data are included.` :
    `${recoveryMarker}\n@${owner}: synthetic monitoring recovery for originating run ${evidence.runId} verified on [run ${evidence.verifyingRunId ?? evidence.runId}, attempt ${evidence.verifyingAttempt ?? evidence.attempt}](${url}). The real checks passed and the native monitoring alert is cleared if notification succeeds. No credentials or trip data are included.`;
  await github.request(`/issues/${trackingIssue}/comments`, { method: "POST", body: { body } });
  return { action: failure ? "failure-commented" : "recovery-commented", number: trackingIssue };
}

async function load(path) {
  if (!path) return null;
  try { return JSON.parse(await readFile(path, "utf8")); }
  catch (error) { if (error.code === "ENOENT" || error instanceof SyntaxError) return null; throw new Error("Monitoring evidence is invalid"); }
}

async function main() {
  const mode = process.argv[2];
  const env = process.env;
  const paths = await monitoringPaths(env);
  if (mode === "check") {
    const evidence = await collectEvidence({
      origin: env.MONITORING_ORIGIN || defaultOrigin, expectedRevision: env.MONITORING_EXPECTED_REVISION,
      session: env.MONITORING_SESSION, csrf: env.MONITORING_CSRF,
      tripId: env.MONITORING_TRIP_ID, syntheticFailure: env.SYNTHETIC_FAILURE, runAttempt: env.GITHUB_RUN_ATTEMPT,
      owner: env.MONITORING_OWNER || "cyrusjamula", actor: env.SYNTHETIC_ACTOR,
      workflowRevision: env.GITHUB_SHA, runId: env.GITHUB_RUN_ID, event: env.GITHUB_EVENT_NAME,
    });
    if (!paths.EVIDENCE_FILE) throw new Error("EVIDENCE_FILE is required");
    await writeFile(paths.EVIDENCE_FILE, JSON.stringify(evidence, null, 2) + "\n", { mode: 0o600 });
    if (evidence.status !== "passed") process.exitCode = 1;
    return;
  }
  const github = new GitHub(env.GITHUB_REPOSITORY, env.GH_TOKEN);
  if (mode === "report") {
    const stored = await load(paths.EVIDENCE_FILE);
    const evidence = stored ?? {
      schema: 1, workflowRevision: revision(env.GITHUB_SHA), runId: positive(env.GITHUB_RUN_ID),
      attempt: positive(env.GITHUB_RUN_ATTEMPT) ?? 1, observedAt: timestamp(new Date().toISOString()),
      status: "failed", checks: {}, gates: {},
    };
    const warnings = [];
    const lookup = async (name, fn) => {
      try { return await fn(); } catch { warnings.push(`${name} lookup unavailable`); return null; }
    };
    const candidateNumbers = new Set();
    const [past, baseline, alert, rollout] = await Promise.all([
      lookup("workflow history", () => history(github, { branch: env.GITHUB_REF_NAME ?? "main", currentId: positive(env.GITHUB_RUN_ID), attempt: positive(env.GITHUB_RUN_ATTEMPT) ?? 1 })),
      lookup("release baseline", () => releaseBaseline(github)),
      lookup("owner alert", async () => {
        const incident = await openAlert(github, { candidateNumbers });
        candidateNumbers.clear();
        return incident;
      }),
      lookup("release rollout", () => releaseRollout(github)),
    ]);
    applyBaseline(evidence, baseline, rollout === true);
    if (evidence && (warnings.length || env.CHECKS_OUTCOME !== "success" || env.TESTS_OUTCOME !== "success")) evidence.status = "failed";
    if (evidence) evidence.checks["evidence-lookup"] = warnings.length ? result("failed", warnings.join("; ")) : result("passed", "GitHub evidence lookups available");
    if (evidence) {
      evidence.checks.workflow = env.TESTS_OUTCOME === "success" && env.CHECKS_OUTCOME === "success" ?
        result("passed", "monitoring tests and public checks completed") : result("failed", "monitoring workflow did not complete its checks");
      evidence.checks.report = result("passed", "monitoring evidence report finalized");
    }
    if (evidence && !stored) {
      evidence.checks.workflow = result("failed", env.TESTS_OUTCOME === "failure" ?
        "monitoring tests failed; public checks did not run" : "public checks did not produce evidence");
    }
    if (evidence) {
      evidence.gates.public = publicGate(evidence.checks);
      evidence.gates.recovery = baseline ? "baseline-verified; owner recovery unverified" : "not-verified";
    }
    const content = dashboard(evidence, { repository: github.repository, baseline, lastSuccess: past?.lastSuccess, failures: past?.failures, alert, warnings });
    if (!paths.REPORT_FILE || !paths.REPORT_JSON) throw new Error("REPORT_FILE and REPORT_JSON are required");
    const report = { evidence, baseline, history: past, alert: alert ? { number: alert.number } : null, warnings };
    if (candidateNumbers.size) report.alertCandidates = [...candidateNumbers];
    await writeFile(paths.REPORT_JSON, JSON.stringify(report, null, 2) + "\n", { mode: 0o600 });
    await writeFile(paths.REPORT_FILE, content, { mode: 0o600 });
    if (paths.GITHUB_STEP_SUMMARY && env.PUBLISH_REPORT_SUMMARY !== "false") await appendFile(paths.GITHUB_STEP_SUMMARY, content);
    if (paths.GITHUB_OUTPUT) await appendFile(paths.GITHUB_OUTPUT, "evidence_ready=true\n");
    if (evidence && paths.EVIDENCE_FILE) {
      evidence.finalized = true;
      await writeFile(paths.REPORT_JSON, JSON.stringify(report, null, 2) + "\n", { mode: 0o600 });
      await writeFile(paths.EVIDENCE_FILE, JSON.stringify(evidence, null, 2) + "\n", { mode: 0o600 });
    }
    if (evidence.status !== "passed") process.exitCode = 1;
    return;
  }
  if (mode === "notify") {
    const report = await load(paths.REPORT_JSON) ?? {};
    const alertAtCheck = report.alert;
    const stored = await load(paths.EVIDENCE_FILE);
    const knownNumber = positive(stored?.alertNumber) || positive(alertAtCheck?.number);
    const evidence = stored ?? {
      runId: positive(env.GITHUB_RUN_ID), attempt: positive(env.GITHUB_RUN_ATTEMPT) ?? 1,
      observedAt: timestamp(new Date().toISOString()), status: "failed", checks: {}, gates: {},
    };
    const incomplete = evidence.finalized !== true;
    if (incomplete) {
      evidence.status = "failed";
      evidence.checks ??= {};
      evidence.checks.report = result("failed", "monitoring report did not finalize evidence");
    }
    if (env.ARTIFACT_OUTCOME && env.ARTIFACT_OUTCOME !== "success") {
      evidence.status = "failed";
      evidence.checks.artifact = result("failed", "sanitized dashboard artifact upload failed");
    }
    else if (env.ARTIFACT_OUTCOME === "success") evidence.checks.artifact = result("passed", "sanitized dashboard artifact uploaded");
    if (env.ARTIFACT_OUTCOME === "failure" && evidence.syntheticFailureTriggered === true) evidence.trackingRun = evidence.runId;
    const owner = env.MONITORING_OWNER || defaultOwner;
    const recovery = evidence.status === "passed";
    const finalizeRecovery = env.FINALIZE_RECOVERY !== "false";
    let reportWriteFailed = false;
    const saveReport = async () => {
      if (!paths.REPORT_JSON) return;
      const content = JSON.stringify(report, null, 2) + "\n";
      try {
        await writeFile(paths.REPORT_JSON, content, { mode: 0o600 });
      } catch {
        if (!reportWriteFailed) console.error("Monitoring report: could not persist sanitized report");
        reportWriteFailed = true;
      }
    };
    const recordAlert = async number => {
      if (report.alert?.number === number) return;
      report.alert = { number };
      await saveReport();
    };
    const candidateNumbers = new Set(Array.isArray(report.alertCandidates) ? report.alertCandidates.map(positive).filter(Boolean) : []);
    const alertOptions = {
      owner, knownNumber, finalizeRecovery, recordAlert, candidateNumbers,
      recordCandidates: async numbers => {
        report.alertCandidates = numbers;
        await saveReport();
      },
    };
    let alertResult;
    let trackingResult;
    if (recovery) {
      const [lookup] = await Promise.allSettled([openAlert(github, alertOptions)]);
      if (lookup.status === "rejected") {
        [trackingResult] = [{ status: "rejected", reason: lookup.reason }];
        [alertResult] = [{ status: "rejected", reason: lookup.reason }];
      } else {
      const incident = lookup.value;
      if (incident) {
        alertOptions.knownNumber = incident.number;
        await recordAlert(incident.number);
      }
      const remaining = outstanding(incident, evidence).filter(key => key !== "notification-tracking");
      const tracking = trackingRuns(incident);
      const candidates = [...new Set([...tracking, ...(evidence.syntheticFailureRequested && evidence.attempt > 1 ? [evidence.runId] : [])])];
      evidence.trackingRuns = candidates;
      const results = remaining.length || (!finalizeRecovery && candidates.length) ? [{ status: "fulfilled", value: { action: "pending", remaining } }] :
        await Promise.allSettled(candidates.map(run => {
          const data = run === evidence.runId ? evidence : { ...evidence, runId: run, verifyingRunId: evidence.runId,
            verifyingAttempt: evidence.attempt, attempt: 2, syntheticFailureRequested: true,
            checks: { ...evidence.checks, synthetic: result("passed", "originating synthetic run recovered") } };
          return notifyTrackingIssue(github, data, owner, incident);
        }));
      const missing = results.some(item => item.status === "fulfilled" && item.value.action === "missing-failure");
      const failedTracking = results.find(item => item.status === "rejected" || item.value.action === "missing-failure");
      [trackingResult] = [failedTracking ?? results[0] ?? { status: "fulfilled", value: { action: "none" } }];
      evidence.trackingDeliveredRuns = candidates.filter((run, index) => results[index]?.status === "fulfilled" &&
        !["pending", "missing-failure"].includes(results[index].value.action));
      if (trackingResult.status === "fulfilled" && !missing && trackingResult.value.action !== "pending")
        evidence.checks["notification-tracking"] = result("passed", "tracking notification delivered");
      const alertEvidence = trackingResult.status === "rejected" || missing ? { ...evidence, status: "failed", checks: {
        ...evidence.checks, "notification-tracking": result("failed", "tracking notification failed; alert remains open"),
      } } : evidence;
      [alertResult] = await Promise.allSettled([notify(github, alertEvidence, alertOptions)]);
      }
    } else {
      [alertResult, trackingResult] = await Promise.allSettled([
        notify(github, evidence, alertOptions), notifyTrackingIssue(github, evidence, owner),
      ]);
    }
    const failed = alertResult.status === "rejected" || trackingResult.status === "rejected" ||
      trackingResult.value?.action === "missing-failure";
    if (failed) {
      if (alertResult.status === "rejected") console.error(`Native alert: ${alertResult.reason.message}`);
      if (trackingResult.status === "rejected") console.error(`Tracking issue: ${trackingResult.reason.message}`);
      if (trackingResult.value?.action === "missing-failure") console.error("Tracking issue: trusted failure notification is missing");
    }
    evidence.checks.notification = failed ? result("failed", "owner notification could not be completed") : result("passed", "owner notification completed");
    if (failed) evidence.status = "failed";
    const change = alertResult.status === "fulfilled" ? alertResult.value : { action: "failed" };
    console.log(`Monitoring owner alert: ${change.action}${change.number ? ` #${change.number}` : ""}`);
    const tracking = trackingResult.status === "fulfilled" ? trackingResult.value : { action: "failed" };
    const line = `\nNative alert update: ${change.action}${change.number ? ` #${change.number}` : ""}.${tracking.number ? ` Tracking issue #${tracking.number}: ${tracking.action}.` : ""} Notification: ${evidence.checks.notification.status}.\n`;
    if (change.number) report.alert = { number: change.number, state: change.action === "closed" ? "closed" : "open" };
    else if (change.action === "none") report.alert = null;
    if (alertResult.status === "fulfilled") delete report.alertCandidates;
    report.evidence = evidence;
    await saveReport();
    const content = dashboard(evidence, { repository: github.repository, baseline: report.baseline, lastSuccess: report.history?.lastSuccess,
      failures: report.history?.failures, alert: alertAtCheck, warnings: report.warnings }) + line +
      (reportWriteFailed ? "\nSanitized report persistence failed.\n" : "");
    if (paths.REPORT_FILE) await writeFile(paths.REPORT_FILE, content, { mode: 0o600 });
    if (paths.GITHUB_STEP_SUMMARY) await writeFile(paths.GITHUB_STEP_SUMMARY, content);
    if (incomplete || failed || reportWriteFailed || evidence.checks.artifact?.status === "failed") process.exitCode = 1;
    return;
  }
  throw new Error("Monitoring mode must be check, report or notify");
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  await main().catch(error => { console.error(error.message); process.exitCode = 1; });
}
