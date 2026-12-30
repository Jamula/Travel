import assert from "node:assert/strict";
import test from "node:test";
import { azureHostname, certificateEvidence, hostname, verifyDomain } from "../../azure/verify-domain.mjs";

const revision = "a".repeat(64);
const otherRevision = "b".repeat(64);
const now = new Date("2026-12-30T10:00:00Z");
const certificate = () => ({
  authorized: true, subjectaltname: `DNS:${hostname}`, valid_from: "2026-01-01T00:00:00Z",
  valid_to: "2027-06-22T23:59:59Z", issuer: { CN: "GeoTrust TLS RSA CA G1" }, privateSentinel: "private certificate data",
});

function response(status, data) {
  return new Response(data === undefined ? null : JSON.stringify(data), { status, headers: { "Content-Type": "application/json" } });
}

function fixture({ cname = [`${azureHostname}.`], txt = [["private TXT sentinel"]], cert = certificate(),
  staticBuild = revision, apiBuild = revision, status = 200, anonymous = 401, alive = "alive" } = {}) {
  const calls = [];
  const dns = {
    resolveCname: async name => { calls.push(["dns", name]); return cname; },
    resolveTxt: async name => { calls.push(["dns", name]); return txt; },
  };
  const tls = async () => cert;
  const fetchImpl = async (url, options) => {
    calls.push([url, options]);
    const path = new URL(url).pathname;
    if (path === "/") return response(status);
    if (path === "/help") return response(status);
    if (path === "/build.json") return response(status, { buildId: staticBuild, privateSentinel: "private static data" });
    if (path === "/api/live") return response(status, { status: alive, buildId: apiBuild, privateSentinel: "private API data" });
    if (path === "/api/v1/auth/session") return response(anonymous, { privateSentinel: "private auth data" });
    if (path === "/api/mcp") return response(anonymous, { privateSentinel: "private MCP data" });
    throw new Error("Unexpected mock URL");
  };
  return { calls, dns, tls, fetchImpl, now: () => now };
}

test("public domain verification checks fixed DNS, TLS and anonymous routes without private output", async () => {
  const mocks = fixture({ cname: [azureHostname.toUpperCase()] });
  const result = await verifyDomain({ ...mocks, expectedRevision: revision.toUpperCase() });
  assert.equal(result.status, "passed");
  assert.equal(result.origin, `https://${hostname}`);
  assert.equal(result.expectedRevision, revision);
  assert.deepEqual(result.checks["dns-cname"], { status: "passed", target: azureHostname });
  assert.deepEqual(result.checks["dns-txt"], { status: "passed", present: true });
  assert.deepEqual(result.checks.tls, { status: "passed", hostname, authorized: true, hostnameMatches: true,
    issuer: "GeoTrust TLS RSA CA G1", validFrom: "2026-01-01T00:00:00.000Z", validTo: "2027-06-22T23:59:59.000Z" });
  assert.equal(result.checks["build-match"].revision, revision);
  assert.deepEqual(mocks.calls.filter(([key]) => key === "dns"), [
    ["dns", hostname], ["dns", `_dnsauth.${hostname}`],
  ]);
  const http = mocks.calls.filter(([key]) => key !== "dns");
  assert.equal(http.length, 6);
  assert.ok(http.every(([url, options]) => url.startsWith(`https://${hostname}/`) &&
    options.redirect === "manual" && options.signal && !options.headers.Authorization && !options.headers.Cookie));
  const mcp = http.find(([url]) => new URL(url).pathname === "/api/mcp")[1];
  assert.deepEqual(JSON.parse(mcp.body), { jsonrpc: "2.0", id: 1, method: "tools/list", params: {} });
  assert.doesNotMatch(JSON.stringify(result), /sentinel|private/i);
});

test("domain verification fails closed for wrong DNS, absent TXT and invalid or expired TLS", async () => {
  for (const [changes, key, expected] of [
    [{ cname: ["other.test"] }, "dns-cname", /documented Azure hostname/],
    [{ cname: [azureHostname, "other.test"] }, "dns-cname", /documented Azure hostname/],
    [{ txt: [] }, "dns-txt", /absent or empty/],
    [{ txt: [[""], ["   "]] }, "dns-txt", /absent or empty/],
    [{ cert: { ...certificate(), authorized: false } }, "tls", /did not authenticate/],
    [{ cert: { ...certificate(), subjectaltname: "DNS:other.test" } }, "tls", /did not authenticate/],
    [{ cert: { ...certificate(), subjectaltname: undefined } }, "tls", /did not authenticate/],
    [{ cert: { ...certificate(), valid_to: "2026-12-29T23:59:59Z" } }, "tls", /outside its validity/],
    [{ cert: { ...certificate(), valid_from: "2026-12-31T00:00:00Z" } }, "tls", /outside its validity/],
    [{ cert: { ...certificate(), valid_to: "not a date" } }, "tls", /outside its validity/],
  ]) {
    const result = await verifyDomain(fixture(changes));
    assert.equal(result.status, "failed");
    assert.equal(result.checks[key].status, "failed");
    assert.match(result.checks[key].reason, expected);
  }
  const failedDns = fixture();
  failedDns.dns = { resolveCname: async () => { throw new Error("private DNS sentinel"); },
    resolveTxt: async () => { throw new Error("private TXT sentinel"); } };
  const failedTls = fixture();
  failedTls.tls = async () => { throw new Error("private TLS sentinel"); };
  for (const result of [await verifyDomain(failedDns), await verifyDomain(failedTls)])
    assert.doesNotMatch(JSON.stringify(result), /sentinel|private/i);
});

test("TLS hostname and issuer handling do not expose unrelated certificate names", () => {
  const result = certificateEvidence({ ...certificate(), subjectaltname: `DNS:other.test, DNS:${hostname}`,
    issuer: { CN: "private\nsentinel" } }, now);
  assert.equal(result.hostnameMatches, true);
  assert.equal(result.issuer, null);
});

test("HTTPS redirects and anonymous boundary failures are never followed or treated as success", async () => {
  for (const code of [301, 302, 307, 308]) {
    const mocks = fixture();
    const fetchImpl = (url, options) => new URL(url).pathname === "/" ? response(code) : mocks.fetchImpl(url, options);
    const result = await verifyDomain({ ...mocks, fetchImpl });
    assert.equal(result.status, "failed");
    assert.equal(result.checks.pwa.reason, `pwa: HTTP ${code}`);
    assert.equal(mocks.calls.filter(([key]) => key !== "dns").length, 5);
  }
  const wrongAnonymous = await verifyDomain(fixture({ anonymous: 200 }));
  assert.equal(wrongAnonymous.checks["anonymous-auth"].status, "failed");
  assert.equal(wrongAnonymous.checks["anonymous-mcp"].status, "failed");
  const failedNetwork = fixture();
  const network = await verifyDomain({ ...failedNetwork, fetchImpl: async () => { throw new Error("private network sentinel"); } });
  assert.equal(network.status, "failed");
  assert.equal(network.checks.pwa.reason, "pwa: network or timeout");
  assert.doesNotMatch(JSON.stringify(network), /sentinel|private/i);
});

test("public revisions must be valid, equal and optionally match the exact release", async () => {
  const different = await verifyDomain(fixture({ apiBuild: otherRevision }));
  assert.equal(different.status, "failed");
  assert.equal(different.checks["build-match"].reason, "Static and API revisions differ");
  const expected = await verifyDomain({ ...fixture(), expectedRevision: otherRevision });
  assert.equal(expected.status, "failed");
  assert.equal(expected.checks["build-match"].reason, "Deployed revision differs from the expected revision");
  for (const changes of [{ staticBuild: "bad" }, { apiBuild: null }, { alive: "unavailable" }]) {
    const result = await verifyDomain(fixture(changes));
    assert.equal(result.status, "failed");
    assert.equal(result.checks["build-match"].status, "failed");
  }
  await assert.rejects(verifyDomain({ ...fixture(), expectedRevision: "main" }), /64 hexadecimal/);
});
