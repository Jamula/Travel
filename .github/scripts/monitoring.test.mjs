import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { lstat, mkdir, mkdtemp, readFile, rm, symlink, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { applyBaseline, collectEvidence, dashboard, GitHub, history, notify, notifyTrackingIssue, openAlert, publicGate, publicOrigin, releaseBaseline, releaseRollout, runnerPath } from "./monitoring.mjs";

const repository = "Jamula/Travel";
const origin = "https://travel.jamula.net";
const revision = "a".repeat(64);
const otherRevision = "b".repeat(64);
const tripId = "8dce2a42-eaad-4f36-a883-0bccdd1d3b1c";
const session = "s".repeat(43);
const csrf = "c".repeat(43);
const bearer = "t".repeat(43);
const grant = "d6e38115-6ef3-4cbd-abd3-89be7d0c63ba";
const now = "2026-12-22T20:00:00Z";
const options = { origin, workflowRevision: revision, runId: 123, runAttempt: 1, event: "schedule", now, actor: "cyrusjamula" };
const bot = { login: "github-actions[bot]", type: "Bot" };
const untrusted = { login: "untrusted-user", type: "User" };

function response(status, body) {
  return new Response(body === undefined ? undefined : JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
}

function fixture({ staticBuild = revision, apiBuild = revision, anonymous = 401, health = 200, trip = tripId, revoke = 200, owner = false } = {}) {
  const calls = [];
  const fetchImpl = async (url, init) => {
    const path = new URL(url).pathname;
    const call = { path, ...init };
    calls.push(call);
    if (path === "/") return new Response("private HTML sentinel", { status: 200 });
    if (path === "/build.json") return response(200, { buildId: staticBuild, privateField: "private static sentinel" });
    if (path === "/api/live") return response(200, { status: "alive", buildId: apiBuild, privateField: "private live sentinel" });
    if (path === "/api/v1/auth/session") return init.headers.Cookie ?
      response(200, { userId: "private user sentinel", sessionId: "private session sentinel", csrfToken: csrf, ...(owner === "missing" ? {} : { isOwner: owner }), privateField: "private session sentinel" }) :
      response(anonymous, { privateField: "private anonymous sentinel" });
    if (path === "/api/v1/health") return response(health, { status: health === 200 ? "ok" : "unavailable", privateField: "private health sentinel" });
    if (path === "/api/v1/mcp/authorizations") return response(201, { id: grant, token: bearer, tripId, scope: "read", privateField: "private grant sentinel" });
    if (path === `/api/v1/mcp/authorizations/${grant}`) return response(revoke, { id: grant, revoked: revoke === 200 });
    if (path === "/api/mcp") {
      if (!init.headers.Authorization) return response(anonymous, { privateField: "private anonymous sentinel" });
      const data = JSON.parse(init.body);
      if (data.method === "tools/list") return response(200, { jsonrpc: "2.0", id: data.id, result: { tools: [{ name: "travel.get_trip" }] } });
      return response(200, { jsonrpc: "2.0", id: data.id, result: { isError: false, structuredContent: { tripId: trip, bookingReference: "private booking sentinel", traveler: "private traveler sentinel" } } });
    }
    throw new Error("Unexpected mock URL");
  };
  return { calls, fetchImpl };
}

test("public checks validate exact identities and anonymous boundaries without publishing payloads", async () => {
  const { calls, fetchImpl } = fixture();
  const evidence = await collectEvidence({ ...options, fetchImpl, expectedRevision: revision.toUpperCase() });
  assert.equal(evidence.status, "passed");
  assert.equal(evidence.staticBuild, revision);
  assert.equal(evidence.apiBuild, revision);
  assert.equal(evidence.expectedRevision, revision);
  assert.equal(evidence.checks["build-match"].status, "passed");
  assert.equal(evidence.checks.authenticated.status, "skipped");
  assert.equal(evidence.gates.authenticated, "owner-blocked");
  assert.equal(evidence.gates.otel, "not-verified");
  assert.equal(evidence.gates.recovery, "not-verified");
  assert.equal(calls.length, 5);
  assert.equal(calls.every(call => call.redirect === "manual" && call.signal), true);
  assert.doesNotMatch(JSON.stringify(evidence), /sentinel|private/);
});

test("public failures are explicit and never inferred from local green checks", async () => {
  const mismatch = await collectEvidence({ ...options, fetchImpl: fixture({ apiBuild: otherRevision }).fetchImpl, expectedRevision: revision });
  assert.equal(mismatch.status, "failed");
  assert.equal(mismatch.checks["build-match"].status, "failed");
  assert.equal(mismatch.checks["expected-revision"].status, "failed");
  const anonymous = await collectEvidence({ ...options, fetchImpl: fixture({ anonymous: 200 }).fetchImpl });
  assert.equal(anonymous.checks["anonymous-auth"].status, "failed");
  assert.equal(anonymous.checks["anonymous-mcp"].status, "failed");
  const unavailable = await collectEvidence({ ...options, fetchImpl: async () => { throw new Error("private network sentinel"); } });
  assert.equal(unavailable.status, "failed");
  assert.doesNotMatch(JSON.stringify(unavailable), /network sentinel/);
  assert.match(unavailable.checks.pwa.reason, /network or timeout/);
});

test("origin allowlist rejects credentials, private hosts and redirects", async () => {
  assert.equal(publicOrigin(origin), origin);
  assert.equal(publicOrigin("https://blue-flower-061bd8910.5.azurestaticapps.net"), "https://blue-flower-061bd8910.5.azurestaticapps.net");
  for (const value of ["https://evil.test", "http://travel.jamula.net", "https://travel.jamula.net/a", "https://travel.jamula.net?secret=sentinel", "https://user:password@travel.jamula.net", "http://localhost", "https://travel.jamula.net#sentinel", "not a URL"])
    assert.equal(publicOrigin(value), null);
  let called = false;
  const evidence = await collectEvidence({ ...options, origin: "https://evil.test", authenticatedEnabled: true, session, csrf, tripId,
    fetchImpl: async () => { called = true; throw new Error("not called"); } });
  assert.equal(called, false);
  assert.equal(evidence.status, "failed");
  assert.equal(evidence.checks.authenticated.status, "skipped");
  const redirected = await collectEvidence({ ...options, fetchImpl: async () => response(302, { location: "https://evil.test" }) });
  assert.equal(redirected.status, "failed");
  assert.equal(redirected.checks.pwa.reason, "PWA: HTTP 302");
});

test("synthetic authentication is opt-in, read-only, trip-scoped and revokes its token", async () => {
  const { calls, fetchImpl } = fixture();
  const evidence = await collectEvidence({ ...options, authenticatedEnabled: true, session, csrf, tripId, fetchImpl });
  assert.equal(evidence.status, "passed");
  assert.equal(evidence.checks.authenticated.status, "passed");
  assert.equal(evidence.gates.authenticated, "live-verified");
  const grantCall = calls.find(call => call.path === "/api/v1/mcp/authorizations");
  assert.equal(grantCall.headers.Cookie, `__Host-travel_session=${session}; __Host-travel_csrf=${csrf}`);
  assert.equal(grantCall.headers.Origin, origin);
  assert.equal(grantCall.headers["X-Travel-CSRF"], csrf);
  assert.deepEqual(JSON.parse(grantCall.body), { tripId, scope: "read", expiresInSeconds: 300 });
  const mcp = calls.filter(call => call.path === "/api/mcp");
  assert.equal(mcp[0].headers.Authorization, undefined);
  assert.equal(mcp[1].headers.Authorization, `Bearer ${bearer}`);
  assert.deepEqual(JSON.parse(mcp[2].body).params, { name: "travel.get_trip", arguments: { tripId } });
  const revokeCall = calls.find(call => call.method === "DELETE");
  assert.equal(revokeCall.path, `/api/v1/mcp/authorizations/${grant}`);
  assert.equal(revokeCall.headers.Cookie, grantCall.headers.Cookie);
  assert.doesNotMatch(JSON.stringify(evidence), new RegExp(`${session}|${csrf}|${bearer}|${tripId}|${grant}|sentinel`));
  const report = dashboard(evidence, { repository });
  assert.doesNotMatch(report, new RegExp(`${session}|${csrf}|${bearer}|${tripId}|${grant}|sentinel`));
  assert.match(report, /live-verified/);
});

test("partial or invalid owner-approved configuration fails closed and cleanup failures surface", async () => {
  const { fetchImpl } = fixture();
  const missing = await collectEvidence({ ...options, authenticatedEnabled: true, session, fetchImpl });
  assert.equal(missing.checks.authenticated.status, "failed");
  assert.match(missing.checks.authenticated.reason, /requires synthetic/);
  const invalid = await collectEvidence({ ...options, authenticatedEnabled: "invalid", fetchImpl });
  assert.equal(invalid.checks.authenticated.status, "failed");
  const cannotBypass = await collectEvidence({ ...options, authenticatedEnabled: false, session, csrf, tripId, fetchImpl });
  assert.equal(cannotBypass.checks.authenticated.status, "passed");
  const wrongTrip = await collectEvidence({ ...options, authenticatedEnabled: true, session, csrf, tripId, fetchImpl: fixture({ trip: grant }).fetchImpl });
  assert.equal(wrongTrip.checks.authenticated.status, "failed");
  const cleanup = await collectEvidence({ ...options, authenticatedEnabled: true, session, csrf, tripId, fetchImpl: fixture({ revoke: 503 }).fetchImpl });
  assert.equal(cleanup.checks.authenticated.status, "failed");
  assert.match(cleanup.checks.authenticated.reason, /revocation: HTTP 503/);
  const persistence = await collectEvidence({ ...options, authenticatedEnabled: true, session, csrf, tripId, fetchImpl: fixture({ health: 503 }).fetchImpl });
  assert.equal(persistence.gates.public, "observed");
  assert.equal(persistence.gates.authenticated, "failed");
});

test("authenticated probes reject a global owner or missing ownership flag before health or grants", async () => {
  for (const owner of [true, "missing", null, "false"]) {
    const { calls, fetchImpl } = fixture({ owner });
    const evidence = await collectEvidence({ ...options, authenticatedEnabled: true, session, csrf, tripId, fetchImpl });
    assert.equal(evidence.checks.authenticated.status, "failed");
    assert.match(evidence.checks.authenticated.reason, /must not be the global owner/);
    assert.equal(calls.some(call => call.path === "/api/v1/health" || call.path === "/api/v1/mcp/authorizations"), false);
  }
});

test("synthetic failure occurs only on attempt one and a successful rerun clears it", async () => {
  const { fetchImpl } = fixture();
  const failed = await collectEvidence({ ...options, syntheticFailure: true, fetchImpl });
  assert.equal(failed.status, "failed");
  assert.equal(failed.checks.synthetic.status, "failed");
  assert.equal(failed.checks.pwa.status, "passed");
  const rerun = await collectEvidence({ ...options, syntheticFailure: true, runAttempt: 2, fetchImpl });
  assert.equal(rerun.status, "passed");
  assert.equal(rerun.checks.synthetic.status, "passed");
  assert.match(rerun.checks.synthetic.reason, /cleared by rerun/);
  const stillFailed = await collectEvidence({ ...options, syntheticFailure: true, runAttempt: 2, fetchImpl: fixture({ anonymous: 200 }).fetchImpl });
  assert.equal(stillFailed.status, "failed");
  assert.equal(stillFailed.checks.synthetic.status, "passed");
});

test("synthetic failure is explicitly owner-approved and #109 receives idempotent failure and recovery mentions", async () => {
  const calls = [];
  const comments = [];
  const github = githubMock(async (path, init) => {
    assert.equal(path, "/repos/Jamula/Travel/issues/109/comments");
    if (init.method === "GET") return response(200, comments);
    const data = JSON.parse(init.body);
    calls.push(data);
    comments.push({ ...data, user: bot });
    return response(201, {});
  });
  const { fetchImpl } = fixture();
  const denied = await collectEvidence({ ...options, syntheticFailure: true, owner: "cyrusjamula", actor: "another-user", fetchImpl });
  assert.equal(denied.status, "failed");
  assert.equal(denied.syntheticFailureTriggered, false);
  assert.match(denied.checks.synthetic.reason, /owner dispatch approval/);
  assert.deepEqual(await notifyTrackingIssue(github, denied), { action: "none" });
  const absent = await collectEvidence({ ...options, actor: undefined, syntheticFailure: true, fetchImpl });
  assert.equal(absent.syntheticFailureTriggered, false);
  assert.match(absent.checks.synthetic.reason, /owner dispatch approval/);
  const deniedRerun = await collectEvidence({ ...options, actor: "another-user", runAttempt: 2, syntheticFailure: true, fetchImpl });
  assert.equal(deniedRerun.status, "failed");
  assert.equal(deniedRerun.checks["synthetic-denied"].status, "failed");
  const failed = await collectEvidence({ ...options, syntheticFailure: true, owner: "cyrusjamula", actor: "CyrusJamula", fetchImpl });
  assert.equal(failed.syntheticFailureTriggered, true);
  assert.deepEqual(await notifyTrackingIssue(github, failed), { action: "failure-commented", number: 109 });
  assert.deepEqual(await notifyTrackingIssue(github, failed), { action: "none" });
  assert.match(calls[0].body, /@cyrusjamula: owner-approved synthetic monitoring failure/);
  assert.match(calls[0].body, /actions\/runs\/123\/attempts\/1/);
  const realFailure = await collectEvidence({ ...options, syntheticFailure: true, runAttempt: 2, fetchImpl: fixture({ anonymous: 200 }).fetchImpl });
  assert.deepEqual(await notifyTrackingIssue(github, realFailure), { action: "none" });
  const recovered = await collectEvidence({ ...options, syntheticFailure: true, runAttempt: 2, fetchImpl });
  assert.deepEqual(await notifyTrackingIssue(github, recovered), { action: "recovery-commented", number: 109 });
  assert.deepEqual(await notifyTrackingIssue(github, recovered), { action: "none" });
  assert.match(calls[1].body, /@cyrusjamula: synthetic monitoring recovery for originating run 123 verified/);
  assert.match(calls[1].body, /actions\/runs\/123\/attempts\/2/);
  assert.doesNotMatch(JSON.stringify(calls), new RegExp(`${session}|${csrf}|${bearer}|${tripId}|sentinel|private`));
});

test("tracking issue ignores spoofed bot markers and requires a trusted failure before recovery", async () => {
  const comments = [];
  const calls = [];
  const github = githubMock(async (path, init) => {
    if (init.method === "GET") return response(200, comments);
    const data = JSON.parse(init.body);
    calls.push(data);
    comments.push({ ...data, user: bot });
    return response(201, {});
  });
  const { fetchImpl } = fixture();
  const failed = await collectEvidence({ ...options, syntheticFailure: true, fetchImpl });
  const recovered = await collectEvidence({ ...options, syntheticFailure: true, runAttempt: 2, fetchImpl });
  comments.push({ body: "<!-- travel-monitoring-synthetic-run:123:failure -->", user: untrusted });
  comments.push({ body: "<!-- travel-monitoring-synthetic-run:123:failure -->", user: { login: "github-actions[bot]", type: "User" } });
  assert.deepEqual(await notifyTrackingIssue(github, recovered), { action: "missing-failure", number: 109 });
  assert.deepEqual(await notifyTrackingIssue(github, failed), { action: "failure-commented", number: 109 });
  comments.push({ body: "<!-- travel-monitoring-synthetic-run:123:recovery -->", user: untrusted });
  assert.deepEqual(await notifyTrackingIssue(github, recovered), { action: "recovery-commented", number: 109 });
  assert.equal(calls.length, 2);
});

test("dashboard reports exact evidence, previous attempts, external gates and safe failure categories", async () => {
  const evidence = await collectEvidence({ ...options, syntheticFailure: true, fetchImpl: fixture().fetchImpl });
  const report = dashboard(evidence, { repository, baseline: { id: 321, attempt: 1, revision: otherRevision },
    lastSuccess: { id: 120, attempt: 3, at: now }, failures: [{ id: 121, attempt: 2, at: now, conclusion: "failure" }],
    alert: { number: 333 } });
  const commit = hash => `[\`${hash}\`](https://github.com/${repository}/commit/${hash})`;
  for (const label of ["Workflow revision", "Public static revision", "Public API revision"])
    assert.ok(report.includes(`| ${label} | ${commit(revision)} |`), label);
  assert.ok(report.includes(`| Expected production revision | ${commit(otherRevision)} |`));
  assert.ok(report.includes(`[run 321](https://github.com/${repository}/actions/runs/321/attempts/1) (${commit(otherRevision)})`));
  assert.match(report, /run 120, attempt 3/);
  assert.match(report, /Run 121, attempt 2/);
  assert.match(report, /Run 123, attempt 1/);
  assert.match(report, /issues\/333/);
  assert.match(report, /Azure OTel collection/);
  assert.match(report, /Recovery and a verified production baseline/);
  assert.match(report, /Owner approvals/);
  assert.match(report, /Local tests are not live evidence/);
  assert.match(report, /Artifact retention: up to 14 days, capped by the repository's GitHub Actions retention policy/);
  assert.match(report, /10 most recent distinct runs/);
  assert.doesNotMatch(report, /sentinel|private trip data/);
});

test("owner navigation and report distinguish checkout from deployed revisions and disclose access limits", async () => {
  const readme = await readFile(new URL("../../README.md", import.meta.url), "utf8");
  const documentation = await readFile(new URL("../../docs/m01-monitoring.md", import.meta.url), "utf8");
  assert.match(readme, /\[Open the latest M01 monitoring report\]\(https:\/\/github\.com\/Jamula\/Travel\/actions\/workflows\/monitoring\.yml\)/);
  assert.match(readme, /\[report and access guide\]\(docs\/m01-monitoring\.md\)/);
  assert.match(documentation, /Sign in to GitHub to view the `monitor` job summary or download the report/);
  assert.match(documentation, /`Workflow revision` is the exact monitoring checkout; `Public static revision` and `Public API revision` are the deployed build identities/);
  const report = dashboard({ status: "failed", workflowRevision: "unsafe-revision", staticBuild: null, apiBuild: null, checks: {}, gates: {} }, { repository });
  assert.match(report, /\| Workflow revision \| unavailable \|/);
  assert.match(report, /\| Public static revision \| unavailable \|/);
  assert.match(report, /\| Public API revision \| unavailable \|/);
  assert.match(report, /\| Expected production revision \| unverified; public revisions must still match \|/);
  assert.match(report, /\| Latest verified production baseline \| unverified; no saved baseline found \|/);
  assert.doesNotMatch(report, /unsafe-revision|\/commit\/null/);
});

function githubMock(handler) {
  return new GitHub(repository, "github-token-sentinel", async (url, init) => handler(new URL(url).pathname, init, new URL(url).searchParams));
}

test("GitHub history retains distinct rerun attempts and reports prior failure/success", async () => {
  const seen = [];
  const github = githubMock(async (path, init, params) => {
    seen.push(path);
    if (path.endsWith("/runs")) {
      if (params.get("event") === "schedule") return response(200, { workflow_runs: [
        { id: 123, run_attempt: 2, conclusion: null, head_sha: revision },
        { id: 120, run_attempt: 1, conclusion: "success", head_sha: revision, updated_at: now },
      ] });
      return response(200, { workflow_runs: [{ id: 121, run_attempt: 1, conclusion: "failure", head_sha: revision, updated_at: now }] });
    }
    if (path.endsWith("/attempts/1")) return response(200, { id: 123, run_attempt: 1, conclusion: "failure", head_sha: revision, updated_at: now });
    throw new Error("Unexpected GitHub path");
  });
  const result = await history(github, { currentId: 123, attempt: 2 });
  assert.equal(result.lastSuccess.id, 120);
  assert.deepEqual(result.failures.map(run => [run.id, run.attempt]), [[123, 1], [121, 1]]);
  assert.equal(seen.filter(path => path.endsWith("/attempts/1")).length, 1);
});

test("history fetches only bounded previous attempts for recent historical reruns and current reruns", async () => {
  const requests = [];
  const github = githubMock(async (path, init, params) => {
    requests.push(path);
    if (path.endsWith("/runs")) return response(200, { workflow_runs: params.get("event") === "schedule" ? [
      ...Array.from({ length: 11 }, (_, index) => ({ id: 200 - index, run_attempt: 4, conclusion: "success", head_sha: revision, updated_at: `2026-12-${22 - index}T20:00:00Z` })),
      { id: 300, run_attempt: 2, conclusion: null, head_sha: revision },
    ] : [] });
    const match = path.match(/\/(\d+)\/attempts\/(\d+)$/);
    if (match) return response(200, { id: Number(match[1]), run_attempt: Number(match[2]), conclusion: match[1] === "197" || match[2] !== "2" ? "success" : "failure", head_sha: revision, updated_at: now });
    throw new Error("Unexpected GitHub path");
  });
  const result = await history(github, { currentId: 300, attempt: 4 });
  for (const id of [200, 199, 198, 197, 196, 195, 194, 193, 192, 191, 300])
    for (const attempt of [1, 2, 3]) assert.equal(requests.includes(`/repos/Jamula/Travel/actions/runs/${id}/attempts/${attempt}`), true);
  assert.equal(requests.some(path => path.includes("/190/")), false);
  assert.equal(requests.filter(path => path.includes("/attempts/")).length, 33);
  assert.equal(result.failures.length, 5);
  assert.equal(result.failures.every(run => run.conclusion === "failure" && run.attempt === 2), true);
});

test("release baseline requires a real production verification and saved recovery artifact", async () => {
  const artifacts = [];
  const github = githubMock(async path => {
    if (path.endsWith("/runs")) return response(200, { workflow_runs: [
      { id: 1, run_attempt: 1, head_branch: "main", head_sha: revision },
      { id: 2, run_attempt: 1, head_branch: "feature", head_sha: revision },
      { id: 3, run_attempt: 2, head_branch: "v1", head_sha: revision },
    ] });
    if (path.endsWith("/1/jobs")) return response(200, { jobs: [{ name: "production", conclusion: "success", completed_at: now, steps: [
      { name: "Verify production Azure surface", conclusion: "success" }, { name: "Save verified production artifact for recovery", conclusion: "skipped" },
    ] }] });
    if (path.endsWith("/3/jobs")) return response(200, { jobs: [{ name: "production", conclusion: "success", run_attempt: 2, completed_at: now, steps: [
      { name: "Verify production Azure surface", conclusion: "success" }, { name: "Save verified production artifact for recovery", conclusion: "success" },
    ] }] });
    if (path.endsWith("/3/artifacts")) {
      artifacts.push(path);
      return response(200, { artifacts: [{ name: "azure-production-known-good-3-2", expired: false, workflow_run: { id: 3 } }] });
    }
    if (path.endsWith("/git/ref/tags/v1")) return response(200, { object: { type: "commit", sha: revision } });
    throw new Error("Unexpected GitHub path");
  });
  const baseline = await releaseBaseline(github);
  assert.equal(baseline.id, 3);
  assert.equal(baseline.completedAt, "2026-12-22T20:00:00.000Z");
  assert.equal(artifacts.length, 1);
});

test("release baseline selects job completion order and rejects absent, expired, wrong-attempt and expired-date artifacts", async () => {
  const artifactRequests = [];
  const recent = Date.now();
  const date = offset => new Date(recent - offset * 86400000).toISOString();
  const github = githubMock(async path => {
    if (path.endsWith("/runs")) return response(200, { workflow_runs: [
      { id: 90, run_attempt: 1, head_branch: "main", head_sha: revision, created_at: date(1) },
      { id: 10, run_attempt: 3, head_branch: "main", head_sha: otherRevision, created_at: date(3) },
      { id: 80, run_attempt: 1, head_branch: "main", head_sha: revision },
      { id: 70, run_attempt: 2, head_branch: "main", head_sha: revision },
      { id: 60, run_attempt: 1, head_branch: "main", head_sha: revision },
      { id: 50, run_attempt: 1, head_branch: "main", head_sha: revision },
    ] });
    const job = path.match(/\/(\d+)\/jobs$/);
    if (job) {
      const id = Number(job[1]);
      return response(200, { jobs: [{ name: "production", conclusion: "success", completed_at: id === 10 ? "2026-12-22T21:00:00Z" : `2026-12-22T${id === 90 ? "20" : "23"}:00:00Z`, steps: [
        { name: "Verify production Azure surface", conclusion: "success" }, { name: "Save verified production artifact for recovery", conclusion: "success" },
      ] }] });
    }
    const artifact = path.match(/\/(\d+)\/artifacts$/);
    if (artifact) {
      artifactRequests.push(Number(artifact[1]));
      const id = Number(artifact[1]);
      const artifacts = id === 80 ? [] : id === 70 ? [{ name: "azure-production-known-good-70-2", expired: true }] :
        id === 60 ? [{ name: "azure-production-known-good-60-2", expired: false }] :
        id === 50 ? [{ name: "azure-production-known-good-50-1", expired: false, expires_at: "2020-01-01T00:00:00Z" }] :
        [{ name: `azure-production-known-good-${id}-${id === 10 ? 3 : 1}`, expired: false, expires_at: "2099-01-01T00:00:00Z", workflow_run: { id } }];
      return response(200, { artifacts });
    }
    throw new Error("Unexpected GitHub path");
  });
  const baseline = await releaseBaseline(github);
  assert.equal(baseline.id, 10);
  assert.equal(baseline.attempt, 3);
  assert.equal(baseline.revision, otherRevision);
  assert.deepEqual(artifactRequests.sort((a, b) => a - b), [10, 50, 60, 70, 80, 90]);
});

test("release baseline skips historical runs outside artifact retention", async () => {
  const calls = [];
  const github = githubMock(async path => {
    calls.push(path);
    if (path.endsWith("/runs")) return response(200, { workflow_runs: [
      { id: 1, run_attempt: 1, head_branch: "main", head_sha: revision, updated_at: "2020-01-01T00:00:00Z" },
      { id: 2, run_attempt: 1, head_branch: "main", head_sha: revision, updated_at: new Date().toISOString() },
    ] });
    if (path.endsWith("/2/jobs")) return response(200, { jobs: [] });
    throw new Error("Unexpected GitHub path");
  });
  assert.equal(await releaseBaseline(github), null);
  assert.equal(calls.some(path => path.includes("/1/jobs") || path.includes("/1/artifacts")), false);
});

test("a discovered production baseline mismatch fails the workflow, and an invalid explicit override is not ignored", async () => {
  const evidence = await collectEvidence({ ...options, fetchImpl: fixture().fetchImpl });
  assert.equal(evidence.status, "passed");
  assert.equal(applyBaseline(evidence, { revision: otherRevision }).status, "failed");
  assert.equal(evidence.checks["expected-revision"].status, "failed");
  const invalid = await collectEvidence({ ...options, expectedRevision: "invalid", fetchImpl: fixture().fetchImpl });
  assert.equal(invalid.status, "failed");
  assert.match(invalid.checks["expected-revision"].reason, /invalid/);
  applyBaseline(invalid, { revision });
  assert.equal(invalid.expectedRevision, null);
});

test("release baseline ignores branch-only v refs and peels trusted annotated tags", async () => {
  const github = githubMock(async path => {
    if (path.endsWith("/runs")) return response(200, { workflow_runs: [
      { id: 1, run_attempt: 1, head_branch: "vbranch", head_sha: revision },
      { id: 2, run_attempt: 1, head_branch: "vtag", head_sha: revision },
    ] });
    if (path.endsWith("/git/ref/tags/vbranch")) return response(404);
    if (path.endsWith("/git/ref/tags/vtag")) return response(200, { object: { type: "tag", sha: otherRevision } });
    if (path.endsWith(`/git/tags/${otherRevision}`)) return response(200, { object: { type: "commit", sha: revision } });
    if (path.endsWith("/2/jobs")) return response(200, { jobs: [{ name: "production", conclusion: "success", completed_at: now, steps: [
      { name: "Verify production Azure surface", conclusion: "success" }, { name: "Save verified production artifact for recovery", conclusion: "success" },
    ] }] });
    if (path.endsWith("/2/artifacts")) return response(200, { artifacts: [{ name: "azure-production-known-good-2-1", expired: false }] });
    if (path.endsWith("/1/jobs")) return response(200, { jobs: [] });
    throw new Error("Unexpected GitHub path");
  });
  assert.equal((await releaseBaseline(github)).id, 2);
});

test("discovered baseline mismatch is pending during active rollout but explicit override remains strict", async () => {
  const evidence = await collectEvidence({ ...options, fetchImpl: fixture().fetchImpl });
  applyBaseline(evidence, { revision: otherRevision }, true);
  assert.equal(evidence.status, "passed");
  assert.equal(evidence.checks["expected-revision"].status, "skipped");
  assert.match(evidence.checks["expected-revision"].reason, /rollout active/);
  const explicit = await collectEvidence({ ...options, expectedRevision: otherRevision, fetchImpl: fixture().fetchImpl });
  applyBaseline(explicit, { revision: otherRevision }, true);
  assert.equal(explicit.status, "failed");
  const github = githubMock(async (path, init, params) => {
    if (path.endsWith("/runs") && params.get("status") === "in_progress") return response(200, { workflow_runs: [{ id: 7, head_branch: "main", run_attempt: 1 }] });
    if (path.endsWith("/7/jobs")) return response(200, { jobs: [{ name: "production", status: "in_progress", conclusion: null }] });
    return response(200, { workflow_runs: [] });
  });
  assert.equal(await releaseRollout(github), true);
  const preview = githubMock(async (path, init, params) => {
    if (path.endsWith("/runs") && params.get("status") === "in_progress") return response(200, { workflow_runs: [{ id: 7, head_branch: "main", run_attempt: 1 }] });
    if (path.endsWith("/7/jobs")) return response(200, { jobs: [{ name: "production", status: "completed", conclusion: "skipped" }] });
    return response(200, { workflow_runs: [] });
  });
  assert.equal(await releaseRollout(preview), false);
});

test("skipping a previously failed check cannot close an alert; a positive check can", async () => {
  let issue = null;
  const github = githubMock(async (path, init) => {
    if (init.method === "GET") return response(200, issue ? [issue] : []);
    const data = JSON.parse(init.body);
    if (path.endsWith("/issues") && init.method === "POST") {
      issue = { number: 333, state: "open", title: data.title, body: data.body, user: bot };
      return response(201, issue);
    }
    if (path.endsWith("/issues/333") && init.method === "PATCH") { issue = { ...issue, ...data }; return response(200, issue); }
    return response(201, {});
  });
  const failed = await collectEvidence({ ...options, authenticatedEnabled: true, session, fetchImpl: fixture().fetchImpl });
  await notify(github, failed);
  assert.match(issue.body, /travel-monitoring-required:authenticated/);
  const skipped = await collectEvidence({ ...options, fetchImpl: fixture().fetchImpl });
  assert.deepEqual(await notify(github, skipped), { action: "pending", number: 333, remaining: ["authenticated"] });
  assert.equal(issue.state, "open");
  const passed = await collectEvidence({ ...options, authenticatedEnabled: true, session, csrf, tripId, fetchImpl: fixture().fetchImpl });
  assert.deepEqual(await notify(github, passed), { action: "closed", number: 333 });
});

test("open incidents persist reduced requirements and closed incidents do not carry them into new failures", async () => {
  let issue = { number: 333, state: "open", title: "Travel operational monitoring alert", body: "<!-- travel-monitoring-alert:v1 -->\n<!-- travel-monitoring-required:synthetic,authenticated -->", user: bot };
  const github = githubMock(async (path, init) => {
    if (init.method === "GET") return response(200, [issue]);
    const data = JSON.parse(init.body);
    if (init.method === "PATCH") { issue = { ...issue, ...data }; return response(200, issue); }
    return response(201, {});
  });

  const partial = await collectEvidence({ ...options, syntheticFailure: true, runAttempt: 2, fetchImpl: fixture().fetchImpl });
  assert.deepEqual(await notify(github, partial), { action: "pending", number: 333, remaining: ["authenticated"] });
  assert.match(issue.body, /travel-monitoring-required:authenticated -->/);
  assert.doesNotMatch(issue.body, /synthetic,authenticated/);
  issue.state = "closed";
  const failed = await collectEvidence({ ...options, fetchImpl: fixture({ anonymous: 200 }).fetchImpl });
  await notify(github, failed);
  assert.doesNotMatch(issue.body, /required:.*authenticated/);
});

test("missing failure tracking supplied by a rerun is persisted by incident updates", async () => {
  let issue = { number: 333, state: "open", title: "Travel operational monitoring alert", body: "<!-- travel-monitoring-alert:v1 -->", user: bot };
  const github = githubMock(async (path, init) => {
    if (init.method === "GET") return response(200, [issue]);
    const data = JSON.parse(init.body);
    if (init.method === "PATCH") { issue = { ...issue, ...data }; return response(200, issue); }
    return response(201, {});
  });
  const failed = await collectEvidence({ ...options, runId: 124, fetchImpl: fixture({ anonymous: 200 }).fetchImpl });
  failed.trackingRuns = [123];
  await notify(github, failed);
  assert.match(issue.body, /travel-monitoring-tracking:123/);
});

test("synthetic tracking provenance survives scheduled failures and cannot reconstruct a different run", async () => {
  let issue = null;
  const mutations = [];
  const github = githubMock(async (path, init) => {
    if (init.method === "GET") return response(200, issue ? [issue] : []);
    const data = JSON.parse(init.body);
    mutations.push(data);
    if (path.endsWith("/issues") && init.method === "POST") { issue = { ...data, number: 333, state: "open", user: bot }; return response(201, issue); }
    if (path.endsWith("/issues/333") && init.method === "PATCH") { issue = { ...issue, ...data }; return response(200, issue); }
    return response(201, {});
  });
  const injected = await collectEvidence({ ...options, syntheticFailure: true, fetchImpl: fixture().fetchImpl });
  await notify(github, injected);
  assert.match(issue.body, /travel-monitoring-synthetic-run:123/);
  assert.match(issue.body, /travel-monitoring-tracking:123/);
  const scheduled = await collectEvidence({ ...options, runId: 124, fetchImpl: fixture({ anonymous: 200 }).fetchImpl });
  await notify(github, scheduled);
  assert.match(issue.body, /travel-monitoring-synthetic-run:123/);
  assert.match(issue.body, /travel-monitoring-tracking:123/);
  const different = await collectEvidence({ ...options, runId: 125, runAttempt: 2, syntheticFailure: true, fetchImpl: fixture().fetchImpl });
  assert.deepEqual(await notifyTrackingIssue(github, different, "cyrusjamula", issue), { action: "missing-failure", number: 109 });
  assert.equal(mutations.some(data => data.body?.includes("125:failure")), false);
});

test("closed tracking is not inherited and overlapping injections retain independent tracking runs", async () => {
  let issue = null;
  const github = githubMock(async (path, init) => {
    if (init.method === "GET") return response(200, issue ? [issue] : []);
    const data = JSON.parse(init.body);
    if (path.endsWith("/issues") && init.method === "POST") { issue = { ...data, number: 333, state: "open", user: bot }; return response(201, issue); }
    if (path.endsWith("/issues/333") && init.method === "PATCH") { issue = { ...issue, ...data }; return response(200, issue); }
    return response(201, {});
  });
  const first = await collectEvidence({ ...options, syntheticFailure: true, fetchImpl: fixture().fetchImpl });
  await notify(github, first);
  const second = await collectEvidence({ ...options, runId: 124, syntheticFailure: true, fetchImpl: fixture().fetchImpl });
  await notify(github, second);
  assert.match(issue.body, /travel-monitoring-tracking:123/);
  assert.match(issue.body, /travel-monitoring-tracking:124/);
  assert.match(issue.body, /travel-monitoring-synthetic-run:123/);
  assert.match(issue.body, /travel-monitoring-synthetic-run:124/);
  const healthy = await collectEvidence({ ...options, runId: 125, fetchImpl: fixture().fetchImpl });
  assert.deepEqual(await notify(github, { ...healthy, trackingDeliveredRuns: [123] }), { action: "pending", number: 333, remaining: ["synthetic", "notification-tracking"] });
  issue.state = "closed";
  const third = await collectEvidence({ ...options, runId: 126, syntheticFailure: true, fetchImpl: fixture().fetchImpl });
  await notify(github, third);
  assert.doesNotMatch(issue.body, /travel-monitoring-tracking:123/);
  assert.match(issue.body, /travel-monitoring-tracking:126/);
});

test("cross-run synthetic recovery comments link the actual verifier while preserving origin markers", async () => {
  const posts = [];
  const issue = { state: "open", body: "<!-- travel-monitoring-alert:v1 -->\n<!-- travel-monitoring-synthetic -->\n<!-- travel-monitoring-synthetic-run:123 -->", user: bot };
  const github = githubMock(async (path, init) => {
    if (init.method === "GET") return response(200, [{ body: "<!-- travel-monitoring-synthetic-run:123:failure -->", user: bot }]);
    posts.push(JSON.parse(init.body));
    return response(201, {});
  });
  const evidence = { ...await collectEvidence({ ...options, runId: 123, runAttempt: 2, syntheticFailure: true, fetchImpl: fixture().fetchImpl }),
    verifyingRunId: 126, verifyingAttempt: 4 };
  await notifyTrackingIssue(github, evidence, "cyrusjamula", issue);
  assert.match(posts[0].body, /travel-monitoring-synthetic-run:123:recovery/);
  assert.match(posts[0].body, /actions\/runs\/126\/attempts\/4/);
  assert.doesNotMatch(posts[0].body, /actions\/runs\/123\/attempts\/2/);
});

test("current rerun tracking is reconciled from trusted comments even when incident IDs differ", async () => {
  const issue = { state: "open", body: "<!-- travel-monitoring-alert:v1 -->\n<!-- travel-monitoring-tracking:122 -->", user: bot };
  const github = githubMock(async (path, init) => {
    if (init.method === "GET") return response(200, path.endsWith("/109/comments") ?
      [{ body: "<!-- travel-monitoring-synthetic-run:123:failure -->", user: bot }] : [issue]);
    return response(201, {});
  });
  const data = { ...await collectEvidence({ ...options, runAttempt: 2, syntheticFailure: true, fetchImpl: fixture().fetchImpl }), finalized: true };
  assert.deepEqual(await notifyTrackingIssue(github, data, "cyrusjamula", issue), { action: "recovery-commented", number: 109 });
});

test("synthetic recovery and backfill require the matching incident run", async () => {
  let issue = null;
  const github = githubMock(async (path, init) => {
    if (init.method === "GET") return response(200, issue ? [issue] : []);
    const data = JSON.parse(init.body);
    if (path.endsWith("/issues") && init.method === "POST") {
      issue = { number: 333, state: "open", title: data.title, body: data.body, user: bot };
      return response(201, issue);
    }
    if (path.endsWith("/issues/333") && init.method === "PATCH") { issue = { ...issue, ...data }; return response(200, issue); }
    return response(201, {});
  });
  const failed = await collectEvidence({ ...options, runId: 123, syntheticFailure: true, fetchImpl: fixture().fetchImpl });
  await notify(github, failed);
  assert.match(issue.body, /travel-monitoring-synthetic-run-id:123/);
  const ordinary = await collectEvidence({ ...options, runId: 124, fetchImpl: fixture({ anonymous: 200 }).fetchImpl });
  await notify(github, ordinary);
  assert.match(issue.body, /travel-monitoring-synthetic-run-id:123/);
  const older = await collectEvidence({ ...options, runId: 122, runAttempt: 2, syntheticFailure: true, fetchImpl: fixture().fetchImpl });
  assert.deepEqual(await notify(github, older), { action: "pending", number: 333, remaining: ["synthetic"] });
  assert.equal(issue.state, "open");
  const matching = await collectEvidence({ ...options, runId: 123, runAttempt: 2, syntheticFailure: true, fetchImpl: fixture().fetchImpl });
  matching.checks["notification-tracking"] = { status: "passed" };
  assert.deepEqual(await notify(github, matching), { action: "closed", number: 333 });
});

test("synthetic requirements persist across failed reruns and multiple failed runs", async () => {
  let issue = null;
  const github = githubMock(async (path, init) => {
    if (init.method === "GET") return response(200, issue ? [issue] : []);
    const data = JSON.parse(init.body);
    if (path.endsWith("/issues") && init.method === "POST") {
      issue = { number: 333, state: "open", title: data.title, body: data.body, user: bot };
      return response(201, issue);
    }
    if (path.endsWith("/issues/333") && init.method === "PATCH") { issue = { ...issue, ...data }; return response(200, issue); }
    return response(201, {});
  });
  const failed = await collectEvidence({ ...options, runId: 123, syntheticFailure: true, fetchImpl: fixture().fetchImpl });
  await notify(github, failed);
  const failedRerun = await collectEvidence({ ...options, runId: 123, runAttempt: 2, syntheticFailure: true, fetchImpl: fixture({ anonymous: 200 }).fetchImpl });
  await notify(github, failedRerun);
  assert.match(issue.body, /travel-monitoring-required:synthetic/);
  const second = await collectEvidence({ ...options, runId: 124, syntheticFailure: true, fetchImpl: fixture().fetchImpl });
  await notify(github, second);
  assert.match(issue.body, /travel-monitoring-synthetic-runs:123,124/);
  const scheduled = await collectEvidence({ ...options, runId: 125, fetchImpl: fixture().fetchImpl });
  assert.deepEqual(await notify(github, scheduled), { action: "pending", number: 333, remaining: ["synthetic"] });
  const recovered123 = await collectEvidence({ ...options, runId: 123, runAttempt: 3, syntheticFailure: true, fetchImpl: fixture().fetchImpl });
  recovered123.checks["notification-tracking"] = { status: "passed" };
  assert.deepEqual(await notify(github, recovered123), { action: "pending", number: 333, remaining: ["synthetic"] });
  assert.match(issue.body, /travel-monitoring-synthetic-runs:124/);
  const recovered124 = await collectEvidence({ ...options, runId: 124, runAttempt: 2, syntheticFailure: true, fetchImpl: fixture().fetchImpl });
  recovered124.checks["notification-tracking"] = { status: "passed" };
  assert.deepEqual(await notify(github, recovered124), { action: "closed", number: 333 });
});

test("legacy incident checks parse spaces and closed incidents do not leak synthetic runs", async () => {
  let issue = { number: 333, state: "open", title: "Travel operational monitoring alert",
    body: "<!-- travel-monitoring-alert:v1 -->\nFailed checks: synthetic, authenticated.", user: bot };
  const github = githubMock(async (path, init) => {
    if (init.method === "GET") return response(200, [issue]);
    const data = JSON.parse(init.body);
    if (init.method === "PATCH") { issue = { ...issue, ...data }; return response(200, issue); }
    return response(201, {});
  });
  const scheduled = await collectEvidence({ ...options, runId: 125, fetchImpl: fixture().fetchImpl });
  assert.deepEqual(await notify(github, scheduled), { action: "pending", number: 333, remaining: ["synthetic", "authenticated"] });
  issue.state = "closed";
  issue.body += "\n<!-- travel-monitoring-synthetic -->\n<!-- travel-monitoring-synthetic-run-id:123 -->";
  const ordinary = await collectEvidence({ ...options, runId: 124, fetchImpl: fixture({ anonymous: 200 }).fetchImpl });
  await notify(github, ordinary);
  assert.doesNotMatch(issue.body, /travel-monitoring-synthetic-runs/);
});

test("an explicit empty synthetic list is authoritative and survives unrelated pending checks", async () => {
  let issue = { number: 333, state: "open", title: "Travel operational monitoring alert",
    body: "<!-- travel-monitoring-alert:v1 -->\n<!-- travel-monitoring-synthetic -->\n<!-- travel-monitoring-synthetic-run-id:123 -->\n<!-- travel-monitoring-synthetic-runs: -->\n<!-- travel-monitoring-required:authenticated -->", user: bot };
  const github = githubMock(async (path, init) => {
    if (init.method === "GET") return response(200, [issue]);
    const data = JSON.parse(init.body);
    if (init.method === "PATCH") { issue = { ...issue, ...data }; return response(200, issue); }
    return response(201, {});
  });
  const scheduled = await collectEvidence({ ...options, runId: 125, fetchImpl: fixture().fetchImpl });
  assert.deepEqual(await notify(github, scheduled), { action: "pending", number: 333, remaining: ["authenticated"] });
  assert.match(issue.body, /travel-monitoring-synthetic-runs: -->/);
});

test("tracking never backfills failure from a different trusted incident", async () => {
  const github = githubMock(async () => response(200, []));
  const recovered = await collectEvidence({ ...options, runId: 124, runAttempt: 2, syntheticFailure: true, fetchImpl: fixture().fetchImpl });
  const incident = { body: "<!-- travel-monitoring-alert:v1 -->\n<!-- travel-monitoring-synthetic -->\n<!-- travel-monitoring-synthetic-run-id:123 -->", user: bot };
  assert.deepEqual(await notifyTrackingIssue(github, recovered, "cyrusjamula", incident), { action: "missing-failure", number: 109 });
});

test("lookup failures add a named check and revocation failures preserve primary probe errors", async () => {
  const { fetchImpl } = fixture({ revoke: 503 });
  const calls = [];
  const evidence = await collectEvidence({ ...options, authenticatedEnabled: true, session, csrf, tripId, fetchImpl: async (url, init) => {
    calls.push(new URL(url).pathname);
    if (new URL(url).pathname === "/api/mcp" && init.headers.Authorization) return response(503);
    return fetchImpl(url, init);
  } });
  assert.match(evidence.checks.authenticated.reason, /Synthetic MCP tools: HTTP 503; Synthetic MCP revocation: HTTP 503/);
  assert.equal(calls.includes(`/api/v1/mcp/authorizations/${grant}`), true);
});

test("report CLI writes dashboard, summary and evidence before failing for a discovered baseline mismatch or skipped checks", async t => {
  const directory = await mkdtemp(join(tmpdir(), "travel-monitoring-"));
  t.after(() => rm(directory, { recursive: true, force: true }));
  const commandDirectory = join(directory, "_runner_file_commands");
  await mkdir(commandDirectory);
  const evidenceFile = join(directory, "monitoring-evidence.json");
  const reportFile = join(directory, "monitoring-report.md");
  const reportJson = join(directory, "monitoring-report.json");
  const summary = join(commandDirectory, `step_summary_${"a".repeat(32)}`);
  const output = join(commandDirectory, `set_output_${"b".repeat(32)}_${"c".repeat(32)}`);
  await writeFile(summary, "");
  const preload = `
    import fs from "node:fs";
    import { syncBuiltinESMExports } from "node:module";
    const append = fs.promises.appendFile;
    fs.promises.appendFile = async (path, ...args) => {
      if (process.env.MOCK_OUTPUT_FAILURE === "true" && String(path).includes("set_output_")) throw new Error("fixture output failure");
      return append(path, ...args);
    };
    syncBuiltinESMExports();
    globalThis.fetch = async (url) => {
      const path = new URL(url).pathname;
      const json = (value, status = 200) => new Response(JSON.stringify(value), { status, headers: { "Content-Type": "application/json" } });
      if (path.endsWith("/monitoring.yml/runs")) return process.env.MOCK_LOOKUP_FAILURE === "true" ? json({ message: "unavailable" }, 503) : json({ workflow_runs: [] });
      if (path.endsWith("/azure-deploy.yml/runs")) return json({ workflow_runs: new URL(url).searchParams.get("status") === "success" ? [{ id: 321, run_attempt: 1, head_branch: "main", head_sha: process.env.MOCK_BASELINE, conclusion: "success" }] : [] });
      if (path.endsWith("/321/jobs")) return json({ jobs: [{ name: "production", conclusion: "success", completed_at: "2026-12-22T20:00:00Z", steps: [
        { name: "Verify production Azure surface", conclusion: "success" }, { name: "Save verified production artifact for recovery", conclusion: "success" }
      ] }] });
      if (path.endsWith("/321/artifacts")) return json({ artifacts: [{ name: "azure-production-known-good-321-1", expired: false, workflow_run: { id: 321 } }] });
      if (path.endsWith("/issues")) return json([]);
      throw new Error("Unexpected GitHub fixture path: " + path);
    };
  `;
  const script = fileURLToPath(new URL("./monitoring.mjs", import.meta.url));
  const cli = (checks, tests, baseline, lookup = "false", outputFailure = "false") => spawnSync(process.execPath, ["--import", `data:text/javascript,${encodeURIComponent(preload)}`, script, "report"], {
    env: { ...process.env, GITHUB_REPOSITORY: repository, GH_TOKEN: "test-token", GITHUB_RUN_ID: "123", GITHUB_RUN_ATTEMPT: "1",
      GITHUB_SHA: revision, GITHUB_REF_NAME: "main", RUNNER_TEMP: directory, EVIDENCE_FILE: evidenceFile, REPORT_FILE: reportFile, REPORT_JSON: reportJson,
      GITHUB_STEP_SUMMARY: summary, GITHUB_OUTPUT: output, CHECKS_OUTCOME: checks, TESTS_OUTCOME: tests, MOCK_BASELINE: baseline, MOCK_LOOKUP_FAILURE: lookup, MOCK_OUTPUT_FAILURE: outputFailure, PUBLISH_REPORT_SUMMARY: "false" },
    encoding: "utf8",
  });
  const run = await collectEvidence({ ...options, fetchImpl: fixture().fetchImpl });
  assert.equal(run.checks["build-match"].status, "passed");
  assert.equal(run.checks["expected-revision"].status, "skipped");
  await writeFile(evidenceFile, JSON.stringify(run));
  const mismatch = cli("success", "success", otherRevision);
  assert.equal(mismatch.status, 1, mismatch.stderr);
  const failed = JSON.parse(await readFile(evidenceFile, "utf8"));
  assert.equal(failed.status, "failed");
  assert.equal(failed.checks["expected-revision"].status, "failed");
  assert.equal(failed.gates.public, "failed");
  const markdown = await readFile(reportFile, "utf8");
  assert.equal(await readFile(summary, "utf8"), "");
  assert.match(markdown, /public revision differs from latest verified production revision/);
  assert.equal(JSON.parse(await readFile(reportJson, "utf8")).evidence.status, "failed");
  assert.match(await readFile(output, "utf8"), /evidence_ready=true/);

  await writeFile(evidenceFile, JSON.stringify(run));
  await writeFile(summary, "");
  await writeFile(output, "");
  const matching = cli("success", "success", revision);
  assert.equal(matching.status, 0, matching.stderr);
  assert.equal(JSON.parse(await readFile(evidenceFile, "utf8")).status, "passed");
  assert.equal(await readFile(summary, "utf8"), "");

  await rm(evidenceFile);
  await writeFile(summary, "");
  await writeFile(output, "");
  const skipped = cli("skipped", "failure", revision);
  assert.equal(skipped.status, 1, skipped.stderr);
  const fallback = JSON.parse(await readFile(evidenceFile, "utf8"));
  assert.equal(fallback.status, "failed");
  assert.equal(fallback.gates.public, "not-verified");
  assert.match(fallback.checks.workflow.reason, /monitoring tests failed; public checks did not run/);
  assert.equal(await readFile(summary, "utf8"), "");
  assert.match(await readFile(output, "utf8"), /evidence_ready=true/);

  await writeFile(evidenceFile, JSON.stringify(run));
  const lookupFailure = cli("success", "success", revision, "true");
  assert.equal(lookupFailure.status, 1, lookupFailure.stderr);
  assert.equal(JSON.parse(await readFile(evidenceFile, "utf8")).checks["evidence-lookup"].status, "failed");
  await writeFile(evidenceFile, JSON.stringify(run));
  const outputFailure = cli("success", "success", revision, "false", "true");
  assert.equal(outputFailure.status, 1, outputFailure.stderr);
  assert.equal(JSON.parse(await readFile(evidenceFile, "utf8")).finalized, false);
});

test("runner paths accept only fixed artifacts and exact GitHub files and reject traversal or symlink escape", async t => {
  const directory = await mkdtemp(join(tmpdir(), "travel-monitoring-paths-"));
  const outside = await mkdtemp(join(tmpdir(), "travel-monitoring-outside-"));
  t.after(async () => { await rm(directory, { recursive: true, force: true }); await rm(outside, { recursive: true, force: true }); });
  const commandDirectory = join(directory, "_runner_file_commands");
  await mkdir(commandDirectory);
  const evidence = join(directory, "monitoring-evidence.json");
  const summary = join(commandDirectory, `step_summary_${"d".repeat(32)}`);
  const output = join(commandDirectory, `set_output_${"e".repeat(32)}_${"f".repeat(32)}`);
  assert.equal(await runnerPath({ RUNNER_TEMP: directory, EVIDENCE_FILE: evidence }, "EVIDENCE_FILE"), evidence);
  assert.equal(await runnerPath({ RUNNER_TEMP: directory, GITHUB_STEP_SUMMARY: summary }, "GITHUB_STEP_SUMMARY"), summary);
  assert.equal(await runnerPath({ RUNNER_TEMP: directory, GITHUB_OUTPUT: output }, "GITHUB_OUTPUT"), output);
  assert.equal(await runnerPath({ RUNNER_TEMP: directory }, "REPORT_JSON"), null);
  for (const path of [join(outside, "monitoring-evidence.json"), join(directory, "evil.json"), join(directory, "..", "outside.json")])
    await assert.rejects(runnerPath({ RUNNER_TEMP: directory, EVIDENCE_FILE: path }, "EVIDENCE_FILE"), /trusted runner location/);
  await assert.rejects(runnerPath({ RUNNER_TEMP: directory, GITHUB_OUTPUT: join(commandDirectory, "set_output_evil") }, "GITHUB_OUTPUT"), /Invalid GitHub command file/);
  await assert.rejects(runnerPath({ RUNNER_TEMP: directory, GITHUB_STEP_SUMMARY: join(directory, `step_summary_${"a".repeat(32)}`) }, "GITHUB_STEP_SUMMARY"), /trusted runner location/);
  const target = join(outside, "private.json");
  await writeFile(target, "private");
  const simulated = path => async current => current === path ? { isSymbolicLink: () => true } : lstat(current);
  await assert.rejects(runnerPath({ RUNNER_TEMP: directory, EVIDENCE_FILE: evidence }, "EVIDENCE_FILE", { stat: simulated(evidence) }), /symlinks/);
  await assert.rejects(runnerPath({ RUNNER_TEMP: directory, GITHUB_STEP_SUMMARY: summary }, "GITHUB_STEP_SUMMARY", { stat: simulated(commandDirectory) }), /symlinks/);
  if (process.platform !== "win32") {
    await symlink(target, evidence, "file");
    await assert.rejects(runnerPath({ RUNNER_TEMP: directory, EVIDENCE_FILE: evidence }, "EVIDENCE_FILE"), /symlinks/);
    await rm(evidence);
    await rm(commandDirectory, { recursive: true });
    await symlink(outside, commandDirectory, "dir");
    await assert.rejects(runnerPath({ RUNNER_TEMP: directory, GITHUB_STEP_SUMMARY: summary }, "GITHUB_STEP_SUMMARY"), /symlinks/);
  }
});

test("check and notify CLI preserve failure and coordinate tracking before native recovery", async t => {
  const directory = await mkdtemp(join(tmpdir(), "travel-monitoring-cli-"));
  t.after(() => rm(directory, { recursive: true, force: true }));
  const command = join(directory, "_runner_file_commands");
  await mkdir(command);
  const evidence = join(directory, "monitoring-evidence.json");
  const report = join(directory, "monitoring-report.md");
  const json = join(directory, "monitoring-report.json");
  const summary = join(command, `step_summary_${"a".repeat(32)}`);
  const state = join(directory, "github-state.json");
  const preload = `
    import { readFileSync, writeFileSync } from "node:fs";
    globalThis.fetch = async (url, options = {}) => {
      const u = new URL(url), path = u.pathname, method = options.method ?? "GET";
      const respond = (value, status = 200) => new Response(JSON.stringify(value), { status, headers: { "Content-Type": "application/json" } });
      if (u.hostname === "travel.jamula.net") {
        if (path === "/") return new Response("public", { status: 200 });
        if (path === "/build.json" || path === "/api/live") return respond({ status: "alive", buildId: process.env.MOCK_REVISION });
        return respond({}, 401);
      }
      const state = JSON.parse(readFileSync(process.env.MOCK_STATE, "utf8"));
      const save = () => writeFileSync(process.env.MOCK_STATE, JSON.stringify(state));
      if (path.endsWith("/issues") && method === "GET") return process.env.MOCK_LOOKUP_FAIL === "true" ? respond({}, 503) : respond(state.issue ? [state.issue] : []);
      if (path.endsWith("/issues") && method === "POST") {
        state.issue = { ...JSON.parse(options.body), number: 333, state: "open", user: { login: "github-actions[bot]", type: "Bot" } }; save(); return respond(state.issue, 201);
      }
      if (path.endsWith("/issues/333") && method === "GET") return state.issue ? respond(state.issue) : respond({}, 404);
      if (path.endsWith("/issues/333") && method === "PATCH") {
        state.issue = { ...state.issue, ...JSON.parse(options.body) }; save(); return respond(state.issue);
      }
      if (path.endsWith("/comments") && method === "GET") return respond(state.comments);
      if (path.endsWith("/comments") && method === "POST") {
        const body = JSON.parse(options.body);
        if (path.endsWith("/109/comments")) {
          if (process.env.MOCK_TRACKING_FAIL === "true") return respond({}, 503);
          state.comments.push({ ...body, user: { login: "github-actions[bot]", type: "Bot" } });
        }
        state.events.push(path); save(); return respond({}, 201);
      }
      throw new Error("Unexpected path " + path);
    };
  `;
  const script = fileURLToPath(new URL("./monitoring.mjs", import.meta.url));
  const cli = (mode, extra = {}) => spawnSync(process.execPath, ["--import", `data:text/javascript,${encodeURIComponent(preload)}`, script, mode], {
    env: { ...process.env, GITHUB_REPOSITORY: repository, GH_TOKEN: "test-token", GITHUB_RUN_ID: "123", GITHUB_RUN_ATTEMPT: "1",
      GITHUB_SHA: revision, GITHUB_REF_NAME: "main", RUNNER_TEMP: directory, EVIDENCE_FILE: evidence, REPORT_FILE: report, REPORT_JSON: json,
      GITHUB_STEP_SUMMARY: summary, GITHUB_OUTPUT: "", MOCK_STATE: state, MOCK_REVISION: revision, ...extra }, encoding: "utf8",
  });
  await writeFile(state, JSON.stringify({ issue: null, comments: [], events: [] }));
  const checked = cli("check");
  assert.equal(checked.status, 0, checked.stderr);
  assert.equal(JSON.parse(await readFile(evidence, "utf8")).finalized, false);
  assert.equal(cli("check", { SYNTHETIC_FAILURE: "true", SYNTHETIC_ACTOR: "cyrusjamula" }).status, 1);
  assert.equal(JSON.parse(await readFile(evidence, "utf8")).syntheticFailureTriggered, true);
  await writeFile(json, JSON.stringify({}));
  await writeFile(report, "");
  await writeFile(summary, "");
  await rm(evidence);
  assert.equal(cli("notify").status, 1);
  assert.equal(JSON.parse(await readFile(state, "utf8")).issue.state, "open");
  await t.test("ordinary recovery waits for the final artifact", async () => {
    const healthy = await collectEvidence({ ...options, fetchImpl: fixture().fetchImpl });
    healthy.checks.report = { status: "passed", reason: "report finalized" };
    await writeFile(evidence, JSON.stringify({ ...healthy, finalized: true }));
    const prefinal = cli("notify", { ARTIFACT_OUTCOME: "success", FINALIZE_RECOVERY: "false" });
    assert.equal(prefinal.status, 0, prefinal.stderr);
    assert.equal(JSON.parse(await readFile(state, "utf8")).issue.state, "open");
    assert.deepEqual(JSON.parse(await readFile(state, "utf8")).events, []);
    const artifactFailure = cli("notify", { ARTIFACT_OUTCOME: "failure" });
    assert.equal(artifactFailure.status, 1, artifactFailure.stderr);
    assert.equal(JSON.parse(await readFile(state, "utf8")).issue.state, "open");
    assert.equal(JSON.parse(await readFile(json, "utf8")).alert.number, 333);
    const final = cli("notify", { ARTIFACT_OUTCOME: "success" });
    assert.equal(final.status, 0, final.stderr);
    assert.equal(JSON.parse(await readFile(state, "utf8")).issue.state, "closed");
  });
  const prior = await collectEvidence({ ...options, syntheticFailure: true, fetchImpl: fixture().fetchImpl });
  const recovered = { ...await collectEvidence({ ...options, runAttempt: 2, syntheticFailure: true, fetchImpl: fixture().fetchImpl }), finalized: true };
  await writeFile(state, JSON.stringify({ issue: { number: 333, state: "open", title: "Travel operational monitoring alert", body: `<!-- travel-monitoring-alert:v1 -->\nFailed checks: synthetic.\n<!-- travel-monitoring-synthetic -->\n<!-- travel-monitoring-synthetic-run:123 -->\n<!-- travel-monitoring-tracking:123 -->`, user: bot }, comments: [{ body: "<!-- travel-monitoring-synthetic-run:123:failure -->", user: bot }], events: [] }));
  await writeFile(evidence, JSON.stringify(recovered));
  const failedTracking = cli("notify", { GITHUB_RUN_ATTEMPT: "2", MOCK_TRACKING_FAIL: "true" });
  assert.equal(failedTracking.status, 1, failedTracking.stderr);
  assert.equal(JSON.parse(await readFile(state, "utf8")).issue.state, "open");
  assert.match(await readFile(report, "utf8"), /Current checks: \*\*failed\*\*/);
  assert.equal(JSON.parse(await readFile(json, "utf8")).evidence.checks.notification.status, "failed");
  const prefinal = cli("notify", { GITHUB_RUN_ATTEMPT: "2", FINALIZE_RECOVERY: "false" });
  assert.equal(prefinal.status, 0, prefinal.stderr);
  assert.equal(JSON.parse(await readFile(state, "utf8")).issue.state, "open");
  assert.equal(JSON.parse(await readFile(state, "utf8")).comments.some(comment => comment.body.includes(":recovery")), false);
  const artifactFailure = cli("notify", { GITHUB_RUN_ATTEMPT: "2", ARTIFACT_OUTCOME: "failure" });
  assert.equal(artifactFailure.status, 1, artifactFailure.stderr);
  assert.equal(JSON.parse(await readFile(json, "utf8")).evidence.checks.artifact.status, "failed");
  const artifactState = JSON.parse(await readFile(state, "utf8"));
  artifactState.issue.body = artifactState.issue.body.replace(/<!-- travel-monitoring-required:[a-z0-9,-]+ -->/, "");
  await writeFile(state, JSON.stringify(artifactState));
  const lookupFailure = cli("notify", { GITHUB_RUN_ATTEMPT: "2", MOCK_LOOKUP_FAIL: "true" });
  assert.equal(lookupFailure.status, 1, lookupFailure.stderr);
  assert.match(await readFile(report, "utf8"), /Current checks: \*\*failed\*\*/);
  assert.equal(JSON.parse(await readFile(json, "utf8")).evidence.checks.notification.status, "failed");
  const retryState = JSON.parse(await readFile(state, "utf8"));
  retryState.comments = [];
  await writeFile(state, JSON.stringify(retryState));
  const successful = cli("notify", { GITHUB_RUN_ATTEMPT: "2", ARTIFACT_OUTCOME: "success" });
  assert.equal(successful.status, 0, successful.stderr);
  assert.equal(JSON.parse(await readFile(state, "utf8")).issue.state, "closed");
  assert.equal(JSON.parse(await readFile(state, "utf8")).comments.length, 2);
  assert.match(await readFile(summary, "utf8"), /Tracking issue #109/);
  assert.equal(JSON.parse(await readFile(json, "utf8")).alert.state, "closed");
  const stateData = JSON.parse(await readFile(state, "utf8"));
  stateData.comments = [];
  await writeFile(state, JSON.stringify(stateData));
  await writeFile(evidence, JSON.stringify({ ...prior, finalized: true }));
  assert.equal(cli("notify", { MOCK_TRACKING_FAIL: "true" }).status, 1);
});

test("alert and tracking lookups paginate beyond 1,000 and legacy alert title is migrated", async () => {
  const issue = { number: 333, title: "M01 operational monitoring alert", body: "<!-- travel-monitoring-alert:v1 -->", state: "open", user: bot };
  const github = githubMock(async (path, init, params) => {
    if (path.endsWith("/issues")) {
      const page = Number(params.get("page"));
      if (page <= 10) return response(200, Array.from({ length: 100 }, (_, i) => ({ number: (page - 1) * 100 + i + 1 })));
      if (page === 11) return response(200, [issue]);
    }
    if (path.endsWith("/109/comments")) {
      if (Number(params.get("page")) <= 10) return response(200, Array.from({ length: 100 }, () => ({ body: "unrelated", user: untrusted })));
      return response(200, [{ body: "<!-- travel-monitoring-synthetic-run:123:failure -->", user: bot }]);
    }
    if (path.endsWith("/issues/333/comments") && init.method === "GET") return response(200, []);
    if (path.endsWith("/issues/333") && init.method === "PATCH") {
      assert.equal(JSON.parse(init.body).title, "Travel operational monitoring alert");
      return response(200, {});
    }
    return response(201, {});
  });
  const evidence = await collectEvidence({ ...options, syntheticFailure: true, fetchImpl: fixture().fetchImpl });
  assert.deepEqual(await notify(github, evidence), { action: "updated", number: 333 });
  const recovered = { ...await collectEvidence({ ...options, syntheticFailure: true, runAttempt: 2, fetchImpl: fixture().fetchImpl }), finalized: true };
  assert.deepEqual(await notifyTrackingIssue(github, recovered), { action: "recovery-commented", number: 109 });
});

test("native owner alert is created, retained for repeated failures and closed on recovery", async () => {
  let issue = null;
  const mutations = [];
  const github = githubMock(async (path, init) => {
    if (init.method === "GET") return response(200, issue ? [issue] : []);
    const body = JSON.parse(init.body);
    mutations.push({ path, body });
    if (path.endsWith("/issues") && init.method === "POST") {
      issue = { number: 333, state: "open", title: body.title, body: body.body, user: bot };
      return response(201, issue);
    }
    if (path.endsWith("/issues/333") && init.method === "PATCH") {
      issue = { ...issue, ...body };
      return response(200, issue);
    }
    if (path.endsWith("/comments")) return response(201, {});
    throw new Error("Unexpected GitHub mutation");
  });
  const evidence = await collectEvidence({ ...options, syntheticFailure: true, fetchImpl: fixture().fetchImpl });
  assert.deepEqual(await notify(github, evidence, { owner: "cyrusjamula" }), { action: "created", number: 333 });
  assert.deepEqual(mutations[0].body.assignees, ["cyrusjamula"]);
  assert.match(mutations[0].body.body, /@cyrusjamula/);
  assert.match(mutations[0].body.body, /synthetic failure/);
  assert.doesNotMatch(JSON.stringify(mutations), /sentinel|private|bookingReference/);
  await notify(github, evidence, { owner: "cyrusjamula" });
  assert.equal(mutations.filter(item => item.path.endsWith("/comments")).length, 0);
  const recovered = await collectEvidence({ ...options, syntheticFailure: true, runAttempt: 2, fetchImpl: fixture().fetchImpl });
  assert.deepEqual(await notify(github, { ...recovered, trackingDeliveredRuns: [recovered.runId] }, { owner: "cyrusjamula" }), { action: "closed", number: 333 });
  assert.match(mutations.find(item => item.path.endsWith("/comments")).body.body, /Recovery verified/);
  assert.equal(mutations.find(item => item.body.state === "closed").body.state_reason, "completed");
  assert.deepEqual(await notify(github, recovered, { owner: "cyrusjamula" }), { action: "none" });
  assert.deepEqual(await notify(github, evidence, { owner: "cyrusjamula" }), { action: "reopened", number: 333 });
  assert.equal(mutations.find(item => item.body.state === "open").body.assignees[0], "cyrusjamula");
  assert.match(mutations.filter(item => item.path.endsWith("/comments")).at(-1).body.body, /@cyrusjamula/);
});

test("alert retries reuse the recorded primary and never reopen retired duplicates", async () => {
  const marker = "<!-- travel-monitoring-alert:v1 -->";
  const issues = [
    { number: 1, title: "Travel operational monitoring alert", state: "open", body: marker, user: untrusted },
    { number: 220, title: "Travel operational monitoring alert", state: "open", body: marker, user: bot },
    { number: 219, title: "Travel operational monitoring alert", state: "open", body: marker, user: bot },
  ];
  const mutations = [];
  const github = githubMock(async (path, init) => {
    if (!init.method || init.method === "GET") {
      if (path.endsWith("/issues/219")) return response(200, issues.find(item => item.number === 219));
      return response(200, path.endsWith("/issues") ? [] : []);
    }
    const body = JSON.parse(init.body);
    mutations.push({ path, method: init.method, body });
    const match = path.match(/\/issues\/(\d+)$/);
    if (match && init.method === "PATCH") {
      const issue = issues.find(item => item.number === Number(match[1]));
      if (!issue) throw new Error("Unexpected issue " + match[1]);
      Object.assign(issue, body);
      return response(200, issue);
    }
    if (path.endsWith("/comments") && init.method === "POST") return response(201, {});
    if (path.endsWith("/issues") && init.method === "POST") throw new Error("Duplicate alert created");
    throw new Error("Unexpected " + init.method + " " + path);
  });
  const evidence = await collectEvidence({ ...options, syntheticFailure: true, fetchImpl: fixture().fetchImpl });
  assert.deepEqual(await notify(github, evidence, { owner: "cyrusjamula", knownNumber: 219 }), { action: "updated", number: 219 });
  assert.equal(issues.find(item => item.number === 1).state, "open");
  assert.equal(mutations.some(item => item.path.endsWith("/issues/1")), false);

  const legacyClosure = "Duplicate monitoring alert closed. The owner-visible incident remains #219. No credentials or trip data are included.";
  let staleOpen;
  const visible = githubMock(async (path, init) => {
    if (!init.method || init.method === "GET") {
      if (path.endsWith("/issues/223/comments")) return response(200, [{ user: bot, body: legacyClosure }]);
      if (path.endsWith("/issues/219/comments")) return response(200, [{ user: untrusted, body: legacyClosure }]);
      const direct = issues.find(item => path.endsWith(`/issues/${item.number}`));
      if (direct) return response(200, direct);
      return response(200, path.endsWith("/issues") ? issues.map(item => item.number === staleOpen ? { ...item, state: "open" } : item) : []);
    }
    const body = JSON.parse(init.body);
    const match = path.match(/\/issues\/(\d+)$/);
    if (match && init.method === "PATCH") {
      Object.assign(issues.find(item => item.number === Number(match[1])), body);
      return response(200, {});
    }
    if (path.endsWith("/comments")) return response(201, {});
    throw new Error("Unexpected " + path);
  });
  assert.deepEqual(await notify(visible, evidence, { owner: "cyrusjamula" }), { action: "updated", number: 219 });
  assert.equal(issues.find(item => item.number === 220).state, "closed");
  assert.equal(issues.find(item => item.number === 220).state_reason, "completed");
  assert.equal(issues.find(item => item.number === 1).state, "open");

  const older = { number: 218, title: "Travel operational monitoring alert", state: "closed", body: marker, user: bot };
  issues.push(older);
  staleOpen = older.number;
  assert.deepEqual(await notify(visible, evidence, { knownNumber: 219 }), { action: "updated", number: 219 });
  assert.equal(issues.find(item => item.number === 219).state, "open");
  assert.equal(older.state, "closed");
  staleOpen = undefined;
  issues.pop();

  const recovered = await collectEvidence({ ...options, syntheticFailure: true, runAttempt: 2, fetchImpl: fixture().fetchImpl });
  issues.push({ number: 221, title: "Travel operational monitoring alert", state: "open", body: marker, user: bot });
  assert.deepEqual(await notify(visible, { ...recovered, trackingDeliveredRuns: [recovered.runId] }, { owner: "cyrusjamula" }), { action: "closed", number: 219 });
  assert.equal(issues.filter(item => item.user === bot).every(item => item.state === "closed"), true);
  assert.equal(issues.find(item => item.number === 1).state, "open");

  issues.unshift({ number: 222, title: "Travel operational monitoring alert", state: "closed", body: marker, user: bot });
  assert.deepEqual(await notify(visible, evidence, { knownNumber: 219 }), { action: "reopened", number: 219 });
  assert.equal(issues.find(item => item.number === 222).state, "closed");

  issues[0].state_reason = "duplicate";
  issues.find(item => item.number === 219).state = "closed";
  assert.deepEqual(await notify(visible, evidence, { knownNumber: 220 }), { action: "reopened", number: 219 });
  assert.equal(issues.find(item => item.number === 220).state, "closed");
  assert.equal(issues.find(item => item.number === 221).state, "closed");
  assert.equal(issues[0].state, "closed");

  issues.find(item => item.number === 219).state = "closed";
  const legacy = { number: 223, title: "Travel operational monitoring alert", state: "closed", state_reason: "completed", body: marker, user: bot };
  issues.unshift(legacy);
  assert.deepEqual(await notify(visible, evidence), { action: "reopened", number: 219 });
  assert.equal(legacy.state, "closed");

  issues.find(item => item.number === 219).state = "closed";
  staleOpen = legacy.number;
  assert.deepEqual(await notify(visible, evidence), { action: "reopened", number: 219 });
  assert.equal(legacy.state, "closed");

  staleOpen = undefined;
  legacy.state = "open";
  assert.deepEqual(await notify(visible, evidence, { knownNumber: 219 }), { action: "updated", number: 219 });
  assert.equal(legacy.state, "closed");
  assert.match(legacy.body, /travel-monitoring-alert-retired:v1/);
});

test("a stale issue list cannot replace the reopened primary or select a marked duplicate", async t => {
  const marker = "<!-- travel-monitoring-alert:v1 -->";
  const alert = (number, body = marker) => ({ number, title: "Travel operational monitoring alert", state: "open", body, user: bot });
  const evidence = await collectEvidence({ ...options, syntheticFailure: true, fetchImpl: fixture().fetchImpl });
  const checkPrimary = async (listed, knownNumber) => {
    const primary = alert(219);
    const github = githubMock(async (path, init) => {
      if (init.method === "GET") {
        if (path.endsWith("/issues")) return response(200, listed);
        if (path.endsWith("/issues/219")) return response(200, primary);
        if (path.endsWith("/comments")) return response(200, []);
      }
      if (init.method === "POST" && path.endsWith("/comments")) return response(201, {});
      if (init.method === "PATCH") {
        if (path.endsWith("/issues/219")) Object.assign(primary, JSON.parse(init.body));
        return response(200, {});
      }
      throw new Error("Unexpected " + init.method + " " + path);
    });
    assert.deepEqual(await notify(github, structuredClone(evidence), { knownNumber }), { action: "updated", number: 219 });
    assert.equal(primary.state, "open");
  };
  await t.test("refreshes a recorded primary listed as closed", async () => {
    await checkPrimary([alert(220), { ...alert(219), state: "closed" }], 219);
  });
  await t.test("ignores a marked duplicate still listed as open", async () => {
    await checkPrimary([alert(219), alert(218, `${marker}\n<!-- travel-monitoring-alert-retired:v1 -->`)], null);
  });
});

test("duplicate alerts keep every requirement and synthetic run on the retained incident", async () => {
  const marker = "<!-- travel-monitoring-alert:v1 -->";
  const issues = [
    { number: 219, state: "open", title: "Travel operational monitoring alert", user: bot, body: `${marker}\n<!-- travel-monitoring-required:workflow -->` },
    { number: 220, state: "open", title: "Travel operational monitoring alert", user: bot, body: `${marker}\n<!-- travel-monitoring-synthetic -->\n<!-- travel-monitoring-synthetic-run:456 -->\n<!-- travel-monitoring-synthetic-run-id:456 -->\n<!-- travel-monitoring-required:authenticated -->\n<!-- travel-monitoring-tracking:456 -->` },
  ];
  const github = githubMock(async (path, init) => {
    if (!init.method || init.method === "GET") return response(200, path.endsWith("/issues") ? issues : []);
    const body = JSON.parse(init.body);
    const match = path.match(/\/issues\/(\d+)$/);
    if (match && init.method === "PATCH") {
      Object.assign(issues.find(item => item.number === Number(match[1])), body);
      return response(200, {});
    }
    if (path.endsWith("/comments")) return response(201, {});
    throw new Error("Unexpected " + path);
  });
  const visible = await openAlert(github);
  assert.match(visible.body, /authenticated/);
  assert.match(visible.body, /travel-monitoring-tracking:456/);
  const recovered = await collectEvidence({ ...options, syntheticFailure: true, runAttempt: 2, fetchImpl: fixture().fetchImpl });
  recovered.checks.workflow = { status: "passed", reason: "verified" };
  recovered.checks.authenticated = { status: "skipped", reason: "not configured" };
  const result = await notify(github, { ...recovered, trackingDeliveredRuns: [recovered.runId] }, { owner: "cyrusjamula" });
  assert.equal(result.action, "pending");
  assert.equal(result.number, 219);
  assert.match(result.remaining.join(","), /authenticated/);
  assert.match(issues.find(item => item.number === 219).body, /authenticated/);
  assert.match(issues.find(item => item.number === 219).body, /456/);
  assert.equal(issues.find(item => item.number === 219).state, "open");
  assert.equal(issues.find(item => item.number === 220).state, "closed");
});

test("alert recovery keeps an open incident when GitHub state or cleanup fails", async t => {
  const alert = (number, state = "open") => ({
    number, state, title: "Travel operational monitoring alert", user: bot,
    body: "<!-- travel-monitoring-alert:v1 -->",
  });
  const githubFor = ({ issues, list, failDuplicateClose = () => false }) => {
    const comments = new Map();
    return githubMock(async (path, init) => {
      if (path.endsWith("/issues") && init.method === "GET") return response(200, list());
      const match = path.match(/\/issues\/(\d+)(\/comments)?$/);
      const issue = match && issues.find(item => item.number === Number(match[1]));
      if (!issue) throw new Error("Unexpected " + path);
      if (match[2]) {
        if (init.method === "GET") return response(200, comments.get(issue.number) ?? []);
        if (init.method === "POST") {
          comments.set(issue.number, [...(comments.get(issue.number) ?? []), { user: bot, ...JSON.parse(init.body) }]);
          return response(201, {});
        }
      }
      if (init.method === "GET") return response(200, issue);
      if (init.method === "PATCH") {
        const body = JSON.parse(init.body);
        if (issue.number === 220 && body.state === "closed" && failDuplicateClose()) return response(503, {});
        Object.assign(issue, body);
        return response(200, issue);
      }
      throw new Error("Unexpected " + init.method + " " + path);
    });
  };

  await t.test("a recorded primary listed as open cannot displace a truly open alert", async () => {
    const closed = alert(219, "closed");
    const active = alert(220);
    const github = githubFor({ issues: [closed, active], list: () => [{ ...closed, state: "open" }, active] });
    const failure = await collectEvidence({ ...options, fetchImpl: fixture({ apiBuild: otherRevision }).fetchImpl });
    assert.deepEqual(await notify(github, failure, { knownNumber: 219 }), { action: "updated", number: 220 });
    assert.deepEqual(closed, alert(219, "closed"));
    assert.equal(active.state, "open");
  });

  await t.test("failed duplicate cleanup leaves the primary open for recovery retry", async () => {
    const primary = alert(219);
    const duplicate = alert(220);
    let fail = true;
    let knownNumber = 219;
    const github = githubFor({ issues: [primary, duplicate], list: () => fail ? [duplicate, primary] : [duplicate],
      failDuplicateClose: () => fail });
    const recover = async () => notify(github, await collectEvidence({ ...options, fetchImpl: fixture().fetchImpl }), {
      knownNumber, recordAlert: number => { knownNumber = number; },
    });
    await assert.rejects(recover(), /GitHub API HTTP 503/);
    assert.equal(primary.state, "open");
    assert.equal(duplicate.state, "open");
    assert.equal(knownNumber, 219);

    fail = false;
    assert.deepEqual(await recover(), { action: "closed", number: 219 });
    assert.equal(knownNumber, 219);
    assert.equal(primary.state, "closed");
    assert.equal(duplicate.state, "closed");
    assert.match(duplicate.body, /travel-monitoring-alert-retired:v1/);
  });
});

test("native alert ignores spoofed issue markers and never mutates an untrusted issue", async () => {
  const mutations = [];
  const github = githubMock(async (path, init) => {
    if (init.method === "GET") return response(200, [
      { number: 1, title: "Travel operational monitoring alert", state: "open", body: "<!-- travel-monitoring-alert:v1 -->", user: untrusted },
      { number: 2, title: "Travel operational monitoring alert", state: "open", body: "<!-- travel-monitoring-alert:v1 -->", user: { login: "github-actions[bot]", type: "User" } },
    ]);
    mutations.push({ path, data: JSON.parse(init.body) });
    return response(201, { number: 333 });
  });
  const evidence = await collectEvidence({ ...options, syntheticFailure: true, fetchImpl: fixture().fetchImpl });
  assert.deepEqual(await notify(github, evidence), { action: "created", number: 333 });
  assert.equal(mutations.length, 1);
  assert.equal(mutations[0].path, "/repos/Jamula/Travel/issues");
});

test("missing public probes never imply observed and a failed tests fallback stays explicit", async () => {
  const empty = { status: "failed", checks: {}, gates: {}, observedAt: now, runId: 123, attempt: 1 };
  assert.equal(publicGate({}), "not-verified");
  assert.equal(publicGate({ pwa: { status: "passed" } }), "not-verified");
  assert.equal(publicGate({ pwa: { status: "failed" } }), "failed");
  assert.equal(publicGate({ "expected-revision": { status: "skipped" } }), "not-verified");
  const positive = Object.fromEntries(["pwa", "static-build", "api-live", "anonymous-auth", "anonymous-mcp", "build-match"].map(key => [key, { status: "passed" }]));
  assert.equal(publicGate(positive), "observed");
  assert.equal(publicGate({ ...positive, "expected-revision": { status: "failed" } }), "failed");
  assert.match(dashboard(empty, { repository }), /Public liveness and build identity \| not-verified/);
  assert.match(dashboard(empty, { repository }), /workflow evidence could not be collected/);
  const partial = await collectEvidence({ ...options, origin: "https://evil.test", fetchImpl: fixture().fetchImpl });
  assert.equal(partial.gates.public, "failed");
  const workflow = await readFile(new URL("../workflows/monitoring.yml", import.meta.url), "utf8");
  assert.match(workflow, /steps\.report\.outputs\.evidence_ready == 'true'/);
  assert.match(workflow, /id: report[\s\S]*?if: always\(\) && steps\.checkout\.outcome == 'success'/);
});

test("workflow keeps native Actions, evidence and alerts scoped to main live runs", async () => {
  const workflow = await readFile(new URL("../workflows/monitoring.yml", import.meta.url), "utf8");
  assert.match(workflow, /cron: '17 \*\/6 \* \* \*'/);
  assert.match(workflow, /github\.ref == format\('refs\/heads\/\{0\}', github\.event\.repository\.default_branch\)/);
  assert.match(workflow, /environment: monitoring/);
  assert.match(workflow, /issues: write/);
  assert.match(workflow, /actions: read/);
  assert.match(workflow, /retention-days: 14/);
  assert.match(workflow, /continue-on-error: true/);
  assert.match(workflow, /id: notify/);
  assert.match(workflow, /GITHUB_STEP_SUMMARY|REPORT_FILE/);
  assert.match(workflow, /SYNTHETIC_ACTOR: \$\{\{ github\.actor \}\}/);
  assert.match(workflow, /MONITORING_TRIP_ID: \$\{\{ secrets\.MONITORING_TRIP_ID \}\}/);
  assert.match(workflow, /id: artifact[\s\S]*?steps\.report\.outputs\.evidence_ready == 'true'/);
  assert.match(workflow, /name: m01-monitoring-final-/);
  assert.doesNotMatch(workflow, /overwrite: true/);
  assert.match(workflow, /id: final-notify/);
  assert.match(workflow, /FINAL_NOTIFY_OUTCOME: \$\{\{ steps\.final-notify\.outcome \}\}/);
  assert.match(workflow, /FINAL_NOTIFY_OUTCOME" != "success" && \( "\$NOTIFY_OUTCOME" == "skipped" \|\| "\$FINAL_NOTIFY_OUTCOME" != "skipped" \)/);
  assert.match(workflow, /id: checkout/);
  assert.match(workflow, /if: \$\{\{ failure\(\) && steps\.checkout\.outcome == 'failure' \}\}/);
  assert.match(workflow, /gh api --paginate "\/repos\/\$\{GITHUB_REPOSITORY\}\/issues\/109\/comments/);
  assert.match(workflow, /github-actions\[bot\]/);
  assert.match(workflow, /@%s: Monitoring checkout failed/);
  assert.doesNotMatch(workflow, /azure\/login|OTEL_EXPORTER|monitoring\.azure|application-insights/);
});

test("notification retry reuses the alert when the report is missing and the issue list is stale", async t => {
  const directory = await mkdtemp(join(tmpdir(), "travel-monitoring-cli-"));
  t.after(() => rm(directory, { recursive: true, force: true }));
  const evidencePath = join(directory, "monitoring-evidence.json");
  const dashboardPath = join(directory, "monitoring-report.md");
  const reportPath = join(directory, "monitoring-report.json");
  const statePath = join(directory, "github-state.json");
  const preload = `
    import fs, { readFileSync, writeFileSync } from "node:fs";
    import { syncBuiltinESMExports } from "node:module";
    const write = fs.promises.writeFile;
    fs.promises.writeFile = async (path, ...args) => {
      if ((process.env.MOCK_REPORT_WRITE_FAILURE === "true" && path === process.env.REPORT_JSON) ||
          (process.env.MOCK_DASHBOARD_WRITE_FAILURE === "true" && path === process.env.REPORT_FILE))
        throw Object.assign(new Error("fixture write failure"), { code: "ENOSPC" });
      return write(path, ...args);
    };
    syncBuiltinESMExports();
    let listed = false;
    globalThis.fetch = async (url, options = {}) => {
      const path = new URL(url).pathname, method = options.method ?? "GET";
      const state = JSON.parse(readFileSync(process.env.MOCK_STATE, "utf8"));
      const save = () => writeFileSync(process.env.MOCK_STATE, JSON.stringify(state));
      const respond = value => new Response(JSON.stringify(value), { status: 200, headers: { "Content-Type": "application/json" } });
      const alerts = [state.otherIssue, state.issue].filter(Boolean);
      const alert = alerts.find(issue => path.endsWith("/issues/" + issue.number));
      if (alert && method === "GET") return respond(alert);
      if (path.includes("/actions/workflows/") && path.endsWith("/runs") && method === "GET") return respond([]);
      if (path.endsWith("/issues") && method === "GET") {
        if (process.env.MOCK_ALERT_LIST === "unavailable") return new Response("unavailable", { status: 503 });
        const visible = process.env.MOCK_ALERT_LIST === "current" ||
          (process.env.MOCK_ALERT_LIST === "once" && !listed);
        listed = true;
        return respond(visible ? alerts : []);
      }
      if (path.endsWith("/comments") && method === "GET") {
        if (path.endsWith("/issues/" + process.env.MOCK_COMMENTS_FAILURE + "/comments"))
          return new Response("unavailable", { status: 503 });
        if (path.endsWith("/issues/" + state.legacyIssueNumber + "/comments")) return respond([{
          user: { login: "github-actions[bot]", type: "Bot" },
          body: "Duplicate monitoring alert closed. The owner-visible incident remains #333. No credentials or trip data are included.",
        }]);
        return respond([]);
      }
      if (path.endsWith("/issues") && method === "POST") {
        state.created += 1;
        state.issue = { ...JSON.parse(options.body), number: 333, state: "open", user: { login: "github-actions[bot]", type: "Bot" } };
        save();
        return respond(state.issue);
      }
      if (method === "PATCH" && process.env.MOCK_PATCH_FAILURE === "true") return new Response("unavailable", { status: 503 });
      if (alert && method === "PATCH") Object.assign(alert, JSON.parse(options.body));
      if (method === "PATCH" || method === "POST") { save(); return respond({}); }
      throw new Error("Unexpected " + method + " " + path);
    };
  `;
  const script = fileURLToPath(new URL("./monitoring.mjs", import.meta.url));
  await writeFile(statePath, JSON.stringify({ issue: null, created: 0 }));
  const cli = (extra = {}, mode = "notify") => spawnSync(process.execPath, ["--import", `data:text/javascript,${encodeURIComponent(preload)}`, script, mode], {
    env: { ...process.env, GITHUB_REPOSITORY: repository, GH_TOKEN: "test-token", GITHUB_RUN_ID: "123", GITHUB_RUN_ATTEMPT: "1",
      GITHUB_SHA: revision, GITHUB_REF_NAME: "main", RUNNER_TEMP: directory, EVIDENCE_FILE: evidencePath, REPORT_JSON: reportPath,
      REPORT_FILE: "", GITHUB_OUTPUT: "", GITHUB_STEP_SUMMARY: "", MOCK_STATE: statePath, ...extra }, encoding: "utf8",
  });
  const alert = (number, state = "open") => ({
    number, title: "Travel operational monitoring alert", state, user: bot,
    body: "<!-- travel-monitoring-alert:v1 -->",
    ...(state === "closed" ? { state_reason: "completed" } : {}),
  });
  const reportEnv = { REPORT_FILE: dashboardPath, CHECKS_OUTCOME: "success", TESTS_OUTCOME: "success" };
  const first = cli();
  assert.equal(first.status, 1, first.stderr);
  assert.match(first.stdout, /Monitoring owner alert: created #333/);
  const second = cli();
  assert.equal(second.status, 1, second.stderr);
  assert.match(second.stdout, /Monitoring owner alert: updated #333/);
  assert.equal(JSON.parse(await readFile(statePath, "utf8")).created, 1);
  assert.equal(JSON.parse(await readFile(reportPath, "utf8")).alert.number, 333);

  await t.test("an API error cannot discard the selected primary", async () => {
    await rm(reportPath);
    const patchFailure = cli({ MOCK_ALERT_LIST: "current", MOCK_PATCH_FAILURE: "true" });
    assert.equal(patchFailure.status, 1);
    assert.match(patchFailure.stderr, /Native alert: GitHub API HTTP 503/);
    assert.equal(JSON.parse(await readFile(reportPath, "utf8")).alert.number, 333);
    const listFailure = cli({ MOCK_ALERT_LIST: "unavailable" });
    assert.equal(listFailure.status, 1);
    assert.match(listFailure.stderr, /Native alert: GitHub API HTTP 503/);
    assert.equal(JSON.parse(await readFile(reportPath, "utf8")).alert.number, 333);
    assert.match(cli().stdout, /Monitoring owner alert: updated #333/);
    assert.equal(JSON.parse(await readFile(statePath, "utf8")).created, 1);
  });

  await t.test("recovery retains a primary missing from the second listing", async () => {
    await rm(reportPath);
    const healthy = await collectEvidence({ ...options, fetchImpl: fixture().fetchImpl });
    healthy.checks.report = { status: "passed", reason: "report finalized" };
    await writeFile(evidencePath, JSON.stringify({ ...healthy, finalized: true }));
    const cliResult = cli({ MOCK_ALERT_LIST: "once" });
    assert.equal(cliResult.status, 0, cliResult.stderr);
    assert.match(cliResult.stdout, /Monitoring owner alert: closed #333/);
    assert.equal(JSON.parse(await readFile(statePath, "utf8")).issue.state, "closed");
    assert.deepEqual(JSON.parse(await readFile(reportPath, "utf8")).alert, { number: 333, state: "closed" });
  });

  await t.test("a report write failure still reopens the native owner alert", async () => {
    await rm(reportPath);
    const mismatch = await collectEvidence({ ...options, fetchImpl: fixture({ apiBuild: otherRevision }).fetchImpl });
    await writeFile(evidencePath, JSON.stringify({ ...mismatch, finalized: true }));
    const cliResult = cli({ ARTIFACT_OUTCOME: "success", MOCK_ALERT_LIST: "current", MOCK_REPORT_WRITE_FAILURE: "true" });
    assert.equal(cliResult.status, 1, cliResult.stderr);
    assert.match(cliResult.stdout, /Monitoring owner alert: reopened #333/);
    assert.match(cliResult.stderr, /Monitoring report: could not persist sanitized report/);
    const state = JSON.parse(await readFile(statePath, "utf8"));
    assert.equal(state.issue.state, "open");
    assert.equal(state.created, 1);
    await assert.rejects(readFile(reportPath), { code: "ENOENT" });
  });

  for (const [name, stage] of [
    ["failure notification retries unverified candidates after a comment lookup fails", "notify"],
    ["recovery retries unverified candidates after a comment lookup fails", "recover"],
    ["notification reuses candidates from a failed dashboard lookup", "report"],
  ]) {
    await t.test(name, async () => {
      const recovery = stage === "recover";
      await rm(reportPath, { force: true });
      const evidence = await collectEvidence({ ...options, fetchImpl: fixture(recovery ? {} : { apiBuild: otherRevision }).fetchImpl });
      await writeFile(evidencePath, JSON.stringify({ ...evidence, finalized: true }));
      const initial = { created: 2, issue: alert(333), otherIssue: alert(334) };
      await writeFile(statePath, JSON.stringify(initial));
      const failure = cli({ MOCK_ALERT_LIST: "current", MOCK_COMMENTS_FAILURE: "333", ...(stage === "report" ? reportEnv : {}) },
        stage === "report" ? "report" : "notify");
      assert.equal(failure.status, 1);
      const failedReport = JSON.parse(await readFile(reportPath, "utf8"));
      assert.equal(failedReport.alert?.number, undefined);
      if (stage === "report") assert.deepEqual(failedReport.warnings, ["owner alert lookup unavailable"]);
      else assert.match(failure.stderr, /Native alert: GitHub API HTTP 503/);

      if (recovery) {
        initial.otherIssue.state = "closed";
        initial.otherIssue.body += "\n<!-- travel-monitoring-alert-retired:v1 -->";
        await writeFile(statePath, JSON.stringify(initial));
      }
      const retry = cli();
      assert.equal(retry.status, 0, retry.stderr);
      assert.match(retry.stdout, recovery ? /Monitoring owner alert: closed #333/ : /Monitoring owner alert: updated #333/);
      const state = JSON.parse(await readFile(statePath, "utf8"));
      assert.equal(state.created, 2);
      assert.equal(state.issue.state, recovery ? "closed" : "open");
      assert.equal(state.otherIssue.state, "closed");
      assert.match(state.otherIssue.body, /travel-monitoring-alert-retired:v1/);
      if (recovery) assert.deepEqual(state.otherIssue, initial.otherIssue);
    });
  }

  await t.test("notification reopens the reusable alert after a closed candidate comment lookup fails", async () => {
    await rm(reportPath, { force: true });
    const evidence = await collectEvidence({ ...options, fetchImpl: fixture({ apiBuild: otherRevision }).fetchImpl });
    await writeFile(evidencePath, JSON.stringify({ ...evidence, finalized: true }));
    const retired = alert(334, "closed");
    await writeFile(statePath, JSON.stringify({ created: 2, issue: alert(333, "closed"), otherIssue: retired, legacyIssueNumber: 334 }));

    const failure = cli({ MOCK_ALERT_LIST: "current", MOCK_COMMENTS_FAILURE: "334" });
    assert.equal(failure.status, 1);
    assert.match(failure.stderr, /Native alert: GitHub API HTTP 503/);
    assert.equal(JSON.parse(await readFile(reportPath, "utf8")).alert?.number, undefined);

    const retry = cli();
    assert.equal(retry.status, 0, retry.stderr);
    assert.match(retry.stdout, /Monitoring owner alert: reopened #333/);
    const state = JSON.parse(await readFile(statePath, "utf8"));
    assert.equal(state.created, 2);
    assert.equal(state.issue.state, "open");
    assert.deepEqual(state.otherIssue, retired);
  });

  await t.test("notification retains the alert when only the Markdown report write fails", async () => {
    await rm(reportPath, { force: true });
    await rm(dashboardPath, { force: true });
    const evidence = await collectEvidence({ ...options, fetchImpl: fixture().fetchImpl });
    await writeFile(evidencePath, JSON.stringify(evidence));
    await writeFile(statePath, JSON.stringify({ created: 1, issue: alert(333) }));

    const failure = cli({ ...reportEnv, MOCK_ALERT_LIST: "current", MOCK_DASHBOARD_WRITE_FAILURE: "true" }, "report");
    assert.equal(failure.status, 1);
    assert.match(failure.stderr, /fixture write failure/);
    await assert.rejects(readFile(dashboardPath), { code: "ENOENT" });

    const retry = cli();
    assert.equal(retry.status, 1, retry.stderr);
    assert.match(retry.stdout, /Monitoring owner alert: updated #333/);
    const report = JSON.parse(await readFile(reportPath, "utf8"));
    assert.equal(report.evidence.checks.report.status, "failed");
    assert.deepEqual(report.alert, { number: 333, state: "open" });
    assert.equal(JSON.parse(await readFile(statePath, "utf8")).created, 1);
  });
});
