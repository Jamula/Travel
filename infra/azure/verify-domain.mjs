import { resolve } from "node:path";
import { resolveCname, resolveTxt } from "node:dns/promises";
import { checkServerIdentity, connect } from "node:tls";
import { pathToFileURL } from "node:url";

export const hostname = "travel.jamula.net";
export const azureHostname = "blue-flower-061bd8910.5.azurestaticapps.net";
const origin = `https://${hostname}`;
const revisionPattern = /^[0-9a-f]{64}$/i;
const timeout = 10000;

async function bounded(operation) {
  let timer;
  try {
    return await Promise.race([operation(), new Promise((_, reject) => {
      timer = setTimeout(() => reject(new Error("DNS lookup timed out")), timeout);
    })]);
  } finally { clearTimeout(timer); }
}

function dnsName(value) {
  return typeof value === "string" ? value.toLowerCase().replace(/\.$/, "") : "";
}

function date(value) {
  if (typeof value !== "string" || !value) return null;
  const parsed = Date.parse(value);
  return Number.isFinite(parsed) ? new Date(parsed).toISOString() : null;
}

function publicIssuer(value) {
  return typeof value === "string" && value.length > 0 && value.length <= 128 && /^[A-Za-z0-9 ._(),-]+$/.test(value) ? value : null;
}

export function certificateEvidence(certificate, now = new Date()) {
  if (!certificate || certificate.authorized !== true || !certificate.subjectaltname ||
    checkServerIdentity(hostname, certificate)) throw new Error("TLS did not authenticate the production hostname");
  const validFrom = date(certificate.valid_from);
  const validTo = date(certificate.valid_to);
  if (!validFrom || !validTo || now.getTime() < Date.parse(validFrom) || now.getTime() >= Date.parse(validTo))
    throw new Error("TLS certificate is outside its validity period");
  return { hostname, authorized: true, hostnameMatches: true, issuer: publicIssuer(certificate.issuer?.CN), validFrom, validTo };
}

export function readCertificate() {
  return new Promise((resolve, reject) => {
    const socket = connect({ host: hostname, servername: hostname, port: 443, rejectUnauthorized: true });
    socket.setTimeout(timeout, () => finish(new Error("TLS verification timed out")));
    socket.once("error", () => finish(new Error("TLS verification failed")));
    socket.once("secureConnect", () => {
      try { finish(null, { ...socket.getPeerCertificate(), authorized: socket.authorized }); }
      catch { finish(new Error("TLS certificate could not be read")); }
    });
    function finish(error, certificate) {
      socket.destroy();
      if (error) reject(error);
      else resolve(certificate);
    }
  });
}

const failure = (label, status) => new Error(`${label}: ${Number.isInteger(status) && status >= 100 && status <= 599 ? `HTTP ${status}` : "network or timeout"}`);

async function request(fetchImpl, path, { method = "GET", body, headers = {}, json = false } = {}) {
  let response;
  try {
    response = await fetchImpl(`${origin}${path}`, { method, headers, ...(body ? { body: JSON.stringify(body) } : {}),
      redirect: "manual", signal: AbortSignal.timeout(timeout) });
  } catch { return { status: 0 }; }
  if (!json) {
    try { await response.body?.cancel(); } catch { /* The public status is sufficient. */ }
    return { status: response.status };
  }
  let data;
  try { data = await response.json(); } catch { /* Do not publish response data or errors. */ }
  return { status: response.status, data };
}

const revision = value => typeof value === "string" && revisionPattern.test(value) ? value.toLowerCase() : null;
const mcp = { jsonrpc: "2.0", id: 1, method: "tools/list", params: {} };
const mcpHeaders = { "Content-Type": "application/json", Accept: "application/json" };

export async function verifyDomain({
  expectedRevision, dns = { resolveCname, resolveTxt }, tls = readCertificate, fetchImpl = fetch, now = () => new Date(),
} = {}) {
  if (expectedRevision !== undefined && !revision(expectedRevision))
    throw new Error("Expected revision must be exactly 64 hexadecimal characters");
  const checks = {};
  const probe = async (key, fn) => {
    try { checks[key] = { status: "passed", ...await fn() }; }
    catch (error) { checks[key] = { status: "failed", reason: error.message }; }
  };
  const status = (response, expected, label) => {
    if (response.status !== expected) throw failure(label, response.status);
  };
  await probe("dns-cname", async () => {
    let records;
    try { records = await bounded(() => dns.resolveCname(hostname)); } catch { throw new Error("CNAME lookup failed"); }
    if (!Array.isArray(records) || records.length !== 1 || dnsName(records[0]) !== azureHostname)
      throw new Error("CNAME does not match the documented Azure hostname");
    return { target: azureHostname };
  });
  await probe("dns-txt", async () => {
    let records;
    try { records = await bounded(() => dns.resolveTxt(`_dnsauth.${hostname}`)); } catch { throw new Error("DNS validation TXT lookup failed"); }
    if (!Array.isArray(records) || !records.some(record => Array.isArray(record) &&
      record.every(part => typeof part === "string") && record.join("").trim()))
      throw new Error("DNS validation TXT record is absent or empty");
    return { present: true };
  });
  await probe("tls", async () => {
    let certificate;
    try { certificate = await tls(); } catch { throw new Error("TLS verification failed"); }
    return certificateEvidence(certificate, now());
  });
  const publicChecks = [
    ["pwa", "/", {}, 200], ["help", "/help", {}, 200],
    ["anonymous-auth", "/api/v1/auth/session", { json: true }, 401],
    ["anonymous-mcp", "/api/mcp", { method: "POST", headers: mcpHeaders, body: mcp, json: true }, 401],
  ];
  for (const [key, path, options, expected] of publicChecks)
    await probe(key, async () => { status(await request(fetchImpl, path, options), expected, key); return {}; });
  let staticBuild = null;
  let apiBuild = null;
  await probe("static-build", async () => {
    const response = await request(fetchImpl, "/build.json", { json: true });
    status(response, 200, "static build");
    staticBuild = revision(response.data?.buildId);
    if (!staticBuild) throw new Error("Static build: missing or invalid public revision");
    return { revision: staticBuild };
  });
  await probe("api-live", async () => {
    const response = await request(fetchImpl, "/api/live", { json: true });
    status(response, 200, "API liveness");
    if (response.data?.status !== "alive") throw new Error("API liveness: expected alive");
    apiBuild = revision(response.data.buildId);
    if (!apiBuild) throw new Error("API liveness: missing or invalid public revision");
    return { revision: apiBuild };
  });
  await probe("build-match", () => {
    if (!staticBuild || !apiBuild) throw new Error("Static and API revisions are not both available");
    if (staticBuild !== apiBuild) throw new Error("Static and API revisions differ");
    if (expectedRevision && staticBuild !== revision(expectedRevision)) throw new Error("Deployed revision differs from the expected revision");
    return { revision: staticBuild };
  });
  return { origin, expectedRevision: revision(expectedRevision), checks,
    status: Object.values(checks).some(check => check.status === "failed") ? "failed" : "passed" };
}

function argument(args) {
  if (args.length === 0) return {};
  if (args.length === 2 && args[0] === "--expected-revision" && revision(args[1])) return { expectedRevision: args[1] };
  throw new Error("Usage: node infra/azure/verify-domain.mjs [--expected-revision 64-character-hex]");
}

async function runDomainCli() {
  const entry = process.argv[1];
  if (typeof entry !== "string" || import.meta.url !== pathToFileURL(resolve(entry)).href) return;
  try {
    const result = await verifyDomain(argument(process.argv.slice(2)));
    console.log(JSON.stringify(result, null, 2));
    if (result.status !== "passed") process.exitCode = 1;
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}

await runDomainCli();
