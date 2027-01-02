import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { configure } from "../configure-release.mjs";

const config = await readFile(new URL("../wrangler.jsonc", import.meta.url), "utf8");
const id = "11111111-2222-4333-8444-555555555555";
const productionOrigin = "https://travel.jamula.net";
const issuer = "https://06b3fa70-2f4e-4e65-87fe-bad522ac2705.ciamlogin.com/06b3fa70-2f4e-4e65-87fe-bad522ac2705/v2.0";
const jwksUri = "https://traveljamula.ciamlogin.com/06b3fa70-2f4e-4e65-87fe-bad522ac2705/discovery/v2.0/keys";
const audience = "49b3e142-2061-4918-8928-4ca4d638957e";
const scope = `api://${audience}/read`;
const oauth = [{ issuer, jwksUri, tokenAudience: audience, algorithms: ["RS256"], scopeGrants: { [scope]: "read" } }];
const workflow = name => readFile(new URL(`../../../.github/workflows/${name}.yml`, import.meta.url), "utf8");

function step(text, name) {
  const match = text.replaceAll("\r", "").match(new RegExp(`      - name: ${name}\\n([\\s\\S]*?)(?=      - |$)`));
  assert.ok(match, `Missing workflow step ${name}`);
  const script = match[1].match(/        run: \|\n([\s\S]*)/);
  assert.ok(script, `Missing script for ${name}`);
  return script[1].split("\n").map(line => line.startsWith("          ") ? line.slice(10) : line).join("\n").replaceAll("${{ inputs.environment }}", "preview");
}

function bash(script, env = {}, input) {
  const result = spawnSync("bash", ["-c", script], { encoding: "utf8", env: { ...process.env, ...env }, input });
  assert.ifError(result.error);
  return result;
}

test("release config selects only the requested D1 binding and validates origins", () => {
  const preview = configure(config, "preview", id, "https://travel-preview.example.workers.dev", "https://otel.example.test", "synthetic_site_key");
  assert.equal(preview.env.preview.d1_databases[0].database_id, id);
  assert.equal(preview.env.production.d1_databases[0].database_id, "00000000-0000-0000-0000-000000000000");
  assert.equal(preview.env.preview.vars.PUBLIC_ORIGIN, "https://travel-preview.example.workers.dev");
  assert.equal(preview.env.preview.vars.OTEL_ENDPOINT, "https://otel.example.test");
  assert.equal(preview.env.preview.vars.FEEDBACK_TURNSTILE_SITE_KEY, "synthetic_site_key");
  assert.equal(preview.env.production.vars.FEEDBACK_TURNSTILE_SITE_KEY, undefined);
  assert.throws(() => configure(config, "preview", id), /TRAVEL_PREVIEW_ORIGIN/);
  assert.throws(() => configure(config, "production", id), /TRAVEL_PRODUCTION_ORIGIN/);
  assert.throws(() => configure(config, "production", "00000000-0000-0000-0000-000000000000", productionOrigin), /real Cloudflare D1/);
  assert.throws(() => configure(config, "production", id, "http://travel.jamula.net"), /HTTPS/);
  assert.throws(() => configure(config, "production", id, productionOrigin, null, "bad key"), /site key/);
  assert.throws(() => configure(config, "preview", id, "https://preview.test?"), /HTTPS/);
  assert.throws(() => configure(config, "preview", id, "https://preview.test#"), /HTTPS/);
  assert.throws(() => configure(config, "preview", id, "https://user@preview.test"), /HTTPS/);
  assert.throws(() => configure(config, "preview", id, "https://preview.test/path"), /HTTPS/);
});

test("production uses the custom domain and preview remains independently addressable", () => {
  const production = configure(config, "production", id, productionOrigin);
  assert.deepEqual(production.env.production.routes, [{ pattern: "travel.jamula.net", custom_domain: true }]);
  assert.equal(production.env.production.workers_dev, false);
  assert.equal(production.env.preview.workers_dev, true);
  assert.equal(production.exports.DataGateway.type, "worker");
  assert.equal(production.env.production.exports.DataGateway.type, "worker");
  assert.equal(production.exports.TravelApiContainer.container, "travel-api-preview");
  assert.equal(production.env.preview.exports.TravelApiContainer.container, "travel-api-preview");
  assert.equal(production.env.preview.containers[0].name, "travel-api-preview");
  assert.equal(production.env.production.exports.TravelApiContainer.container, "travel-api-production");
  assert.equal(production.env.production.containers[0].name, "travel-api-production");
  assert.equal(production.env.production.exports.FeedbackGateway.type, "worker");
});

test("public origins are serialized exactly like browser Origin headers", () => {
  assert.equal(configure(config, "preview", id, "HTTPS://PREVIEW.Example.Test:443/").env.preview.vars.PUBLIC_ORIGIN, "https://preview.example.test");
  assert.equal(configure(config, "production", id, "https://TRAVEL.JAMULA.NET:443").env.production.vars.PUBLIC_ORIGIN, productionOrigin);
  assert.equal(configure(config, "preview", id, "https://PREVIEW.Example.Test:8443/").env.preview.vars.PUBLIC_ORIGIN, "https://preview.example.test:8443");
});

test("release config wires explicit OAuth issuer-array, canonical audience and owner-approved scopes only to the selected environment", () => {
  const previewOrigin = "https://preview.test";
  const preview = configure(config, "preview", id, previewOrigin, undefined, undefined, JSON.stringify(oauth), `${previewOrigin}/api/mcp`, scope);
  assert.deepEqual(JSON.parse(preview.env.preview.vars.MCP_OAUTH_CONFIG), oauth);
  assert.equal(preview.env.preview.vars.MCP_OAUTH_AUDIENCE, `${previewOrigin}/api/mcp`);
  assert.deepEqual(JSON.parse(preview.env.preview.vars.MCP_OAUTH_SCOPES), [scope]);
  for (const key of ["MCP_OAUTH_CONFIG", "MCP_OAUTH_AUDIENCE", "MCP_OAUTH_SCOPES"]) assert.equal(preview.env.production.vars[key], undefined);
  const production = configure(config, "production", id, productionOrigin, undefined, undefined, JSON.stringify(oauth), `${productionOrigin}/api/mcp`, JSON.stringify([scope, "travel:write"]));
  assert.equal(production.env.production.vars.MCP_OAUTH_AUDIENCE, `${productionOrigin}/api/mcp`);
  assert.deepEqual(JSON.parse(production.env.production.vars.MCP_OAUTH_SCOPES), [scope, "travel:write"]);
  assert.equal(production.env.preview.vars.MCP_OAUTH_CONFIG, undefined);
  const clear = configure(JSON.stringify(production), "production", id, productionOrigin);
  for (const key of ["MCP_OAUTH_CONFIG", "MCP_OAUTH_AUDIENCE", "MCP_OAUTH_SCOPES"]) assert.equal(clear.env.production.vars[key], undefined);
  const discovery = configure(config, "preview", id, previewOrigin, undefined, undefined, JSON.stringify([{ issuer }]));
  assert.equal(discovery.env.preview.vars.MCP_OAUTH_AUDIENCE, undefined);
  assert.equal(discovery.env.preview.vars.MCP_OAUTH_SCOPES, undefined);
  const perIssuer = configure(config, "preview", id, previewOrigin, undefined, undefined, JSON.stringify([{ issuer, scopes: ["travel:read"] }]));
  assert.deepEqual(JSON.parse(perIssuer.env.preview.vars.MCP_OAUTH_SCOPES), ["travel:read"]);
  assert.throws(() => configure(config, "preview", id, previewOrigin, undefined, undefined, JSON.stringify(oauth), `${productionOrigin}/api/mcp`), /canonical MCP resource/);
  assert.throws(() => configure(config, "preview", id, previewOrigin, undefined, undefined, "{}", `${previewOrigin}/api/mcp`), /issuer array/);
  assert.throws(() => configure(config, "preview", id, previewOrigin, undefined, undefined, undefined, `${previewOrigin}/api/mcp`), /require MCP_OAUTH_CONFIG/);
  assert.throws(() => configure(config, "preview", id, previewOrigin, undefined, undefined, undefined, undefined, "read"), /require MCP_OAUTH_CONFIG/);
  assert.throws(() => configure(config, "preview", id, previewOrigin, undefined, undefined, JSON.stringify(oauth), `${previewOrigin}/api/mcp`, "read,read"), /distinct OAuth scope tokens/);
  assert.throws(() => configure(config, "preview", id, previewOrigin, undefined, undefined, JSON.stringify([{ issuer }]), `${previewOrigin}/api/mcp`, scope), /explicitly mapped/);
  assert.throws(() => configure(config, "preview", id, previewOrigin, undefined, undefined, JSON.stringify(oauth), undefined, scope), /required for explicitly mapped/);
});

test("deploy selects environment values strictly, serializes without cancellation and verifies health", async () => {
  const text = await workflow("deploy");
  assert.match(text, /TRAVEL_D1_ID: \$\{\{ inputs\.environment == 'production' && vars\.TRAVEL_PRODUCTION_D1_ID \|\| \(inputs\.environment == 'preview' && vars\.TRAVEL_PREVIEW_D1_ID\) \}\}/);
  assert.match(text, /TRAVEL_PUBLIC_ORIGIN: \$\{\{ inputs\.environment == 'production' && vars\.TRAVEL_PRODUCTION_ORIGIN \|\| \(inputs\.environment == 'preview' && vars\.TRAVEL_PREVIEW_ORIGIN\) \}\}/);
  for (const name of ["MCP_OAUTH_CONFIG", "MCP_OAUTH_AUDIENCE", "MCP_OAUTH_SCOPES"])
    assert.ok(text.includes(`TRAVEL_${name}: \${{ inputs.environment == 'production' && vars.TRAVEL_PRODUCTION_${name} || (inputs.environment == 'preview' && vars.TRAVEL_PREVIEW_${name}) }}`), name);
  const script = await readFile(new URL("../configure-release.mjs", import.meta.url), "utf8");
  for (const name of ["MCP_OAUTH_CONFIG", "MCP_OAUTH_AUDIENCE", "MCP_OAUTH_SCOPES"])
    assert.ok(script.includes(`process.env.TRAVEL_${name}`), name);
  assert.doesNotMatch(text, /vars\.TRAVEL_PREVIEW_D1_ID\s*\}\}/);
  assert.doesNotMatch(text, /vars\.TRAVEL_PREVIEW_ORIGIN\s*\|\|/);
  assert.match(text, /group: deploy-\$\{\{ github\.repository \}\}-\$\{\{ inputs\.environment \}\}\s+cancel-in-progress: false/);
  assert.match(text, /RESOLVED_SHA: \$\{\{ needs\.release-gates\.outputs\.resolved_sha \}\}/);
  assert.match(text, /git fetch --no-tags origin "\$RESOLVED_SHA"\s+git checkout --detach "\$RESOLVED_SHA"\s+test "\$\(git rev-parse HEAD\)" = "\$RESOLVED_SHA"/);
  assert.match(text, /for attempt in \{1\.\.18\}; do[\s\S]*--max-time 10 "\$\{TRAVEL_PUBLIC_ORIGIN\}\/healthz"[\s\S]*\[\[ "\$status" == "200" \]\][\s\S]*sleep 5[\s\S]*exit 1/);
  assert.match(text, /TRAVEL_PUBLIC_ORIGIN: \$\{\{ steps\.configure\.outputs\.origin \}\}/);
});

test("release gates carry exact event or overridden commit to callers and CI never follows mutable refs", async () => {
  const gates = await workflow("release-gates");
  const ci = await workflow("ci");
  assert.match(gates, /value: \$\{\{ jobs\.release-gates\.outputs\.resolved_sha \}\}/);
  assert.match(gates, /resolved_sha: \$\{\{ steps\.checkout\.outputs\.resolved_sha \}\}/);
  assert.match(gates, /EVENT_SHA: \$\{\{ github\.event\.pull_request\.head\.sha \|\| github\.sha \}\}/);
  assert.match(gates, /REQUESTED_REF: \$\{\{ inputs\.ref \}\}/);
  assert.match(gates, /EVENT_NAME: \$\{\{ github\.event_name \}\}/);
  assert.match(gates, /if \[\[ "\$EVENT_NAME" == "pull_request" && -n "\$REQUESTED_REF" \]\]; then/);
  assert.match(gates, /resolved="\$EVENT_SHA"[\s\S]*if \[\[ -n "\$REQUESTED_REF" \]\]/);
  assert.match(gates, /git ls-remote origin "\$ref" "\$ref\^\{\}"/);
  assert.match(gates, /git fetch --no-tags origin "\$resolved"\s+git checkout --detach "\$resolved"\s+test "\$\(git rev-parse HEAD\)" = "\$resolved"/);
  assert.match(gates, /printf 'resolved_sha=%s\\n' "\$resolved" >> "\$GITHUB_OUTPUT"/);
  assert.match(ci, /EVENT_SHA: \$\{\{ github\.event\.pull_request\.head\.sha \|\| github\.sha \}\}/);
  assert.match(ci, /git fetch --no-tags origin "\$EVENT_SHA"\s+git checkout --detach "\$EVENT_SHA"\s+test "\$\(git rev-parse HEAD\)" = "\$EVENT_SHA"/);
  for (const text of [gates, ci, await workflow("deploy")]) {
    assert.match(text, /git init --object-format=sha256/);
    assert.match(text, /\{64\}/);
    assert.doesNotMatch(text, /ref: \$\{\{ github\.ref \}\}/);
    assert.doesNotMatch(text, /PR_NUMBER|refs\/pull/);
  }
});

test("checkout rejects invalid event SHAs and pull requests cannot override them", async () => {
  const gates = step(await workflow("release-gates"), "Initialize SHA-256 checkout");
  const ci = step(await workflow("ci"), "Initialize SHA-256 checkout");
  const sha = "a".repeat(64);
  const mock = `git() { if [[ "$1" == rev-parse ]]; then printf '%s\\n' "$MOCK_SHA"; fi; }\n`;
  const env = { GH_TOKEN: "synthetic", GITHUB_REPOSITORY: "Jamula/Travel", EVENT_SHA: sha, REQUESTED_REF: "", EVENT_NAME: "pull_request", MOCK_SHA: sha, GITHUB_OUTPUT: "/dev/null" };
  for (const script of [gates, ci]) {
    const valid = bash(`${mock}${script}`, env);
    assert.equal(valid.status, 0, valid.stderr);
    const invalid = bash(`${mock}${script}`, { ...env, EVENT_SHA: "main" });
    assert.equal(invalid.status, 1);
    assert.match(invalid.stderr, /64-character/);
  }
  const override = bash(`${mock}${gates}`, { ...env, REQUESTED_REF: "refs/heads/untrusted" });
  assert.equal(override.status, 1);
  assert.match(override.stderr, /only accept the immutable event SHA/);
});

test("deploy waits for the complete browser gate, including first-run, before migrations", async () => {
  const deploy = await workflow("deploy");
  const gates = await workflow("release-gates");
  assert.match(deploy, /needs: release-gates\s+if: \$\{\{ needs\.release-gates\.result == 'success'/);
  assert.match(gates, /name: Browser, MCP compatibility and performance gates\s+run: npm --prefix infra\/worker run test:release/);
  assert.equal([...gates.matchAll(/npm --prefix infra\/worker run test:(?:e2e|release)/g)].length, 1);
  const pkg = JSON.parse(await readFile(new URL("../package.json", import.meta.url), "utf8"));
  assert.equal(pkg.scripts["test:release"], pkg.scripts["test:e2e"]);
  const browser = await readFile(new URL("../e2e/first-run.spec.js", import.meta.url), "utf8");
  assert.match(browser, /test\("first owner can bootstrap/);
  assert.match(gates, /name: Impeccable tooling tests\s+run: node --test \.github\/skills\/impeccable\/scripts\/lib\/\*\.test\.mjs/);
  assert.ok(gates.indexOf("Impeccable tooling tests") < gates.indexOf("Browser, MCP compatibility and performance gates"));
  assert.ok(deploy.indexOf("needs: release-gates") < deploy.indexOf("name: Apply D1 migrations"));
});

test("deploy validates bootstrap and explicitly clears stale optional secrets", async () => {
  const text = await workflow("deploy");
  assert.match(text, /value\.trim\(\)\.length < 32/);
  assert.match(text, /TRAVEL_FEEDBACK_TURNSTILE_SITE_KEY: \$\{\{ steps\.feedback\.outputs\.enabled == 'true' && vars\.TRAVEL_FEEDBACK_TURNSTILE_SITE_KEY \|\| '' \}\}/);
  assert.match(text, /-n "\$TRAVEL_FEEDBACK_TURNSTILE_SITE_KEY" && -n "\$TRAVEL_FEEDBACK_TURNSTILE_SECRET" && -n "\$TRAVEL_GITHUB_FEEDBACK_TOKEN"/);
  assert.match(text, /if \[\[ -n "\$TRAVEL_GITHUB_FEEDBACK_TOKEN" \]\]; then\s+echo 'github=true'/);
  assert.match(text, /if \[\[ -n "\$TRAVEL_OTEL_ENDPOINT" && -n "\$TRAVEL_OTEL_AUTH" \]\]; then[\s\S]*else\s+clear_secret OTEL_AUTH/);
  assert.match(text, /if \[\[ "\$TRAVEL_FEEDBACK_ENABLED" == "true" \]\]; then[\s\S]*else\s+clear_secret FEEDBACK_TURNSTILE_SECRET/);
  assert.match(text, /if \[\[ "\$TRAVEL_FEEDBACK_GITHUB_ENABLED" == "true" \]\]; then[\s\S]*else\s+clear_secret GITHUB_FEEDBACK_TOKEN/);
  assert.match(text, /npx wrangler secret list[\s\S]*Array\.isArray\(list\)[\s\S]*npx wrangler secret delete "\$1"/);
});

test("deploy health retries cold starts and fails if 200 is never observed", async () => {
  const script = step(await workflow("deploy"), "Verify deployed health");
  const mock = `count=0; curl() { case "$MOCK_STATUSES" in 503,200) if [[ "$count" == 0 ]]; then printf 503; else printf 200; fi;; *) printf 503;; esac; }\nsleep() { count=$((count + 1)); }\n`;
  const success = bash(`${mock}${script}`, { TRAVEL_PUBLIC_ORIGIN: productionOrigin, MOCK_STATUSES: "503,200" });
  assert.equal(success.status, 0, success.stderr);
  assert.match(success.stdout, /returned 200 on attempt 2/);
  const failure = bash(`${mock}${script}`, { TRAVEL_PUBLIC_ORIGIN: productionOrigin, MOCK_STATUSES: "503" });
  assert.equal(failure.status, 1);
  assert.match(failure.stderr, /did not return 200/);
  assert.match(failure.stdout, /attempt 18/);
});

test("deploy secret script clears stale optional secrets and rejects whitespace bootstrap", async () => {
  const script = step(await workflow("deploy"), "Configure private runtime secrets");
  const mock = `npx() { if [[ "$3" == list ]]; then printf '%s' '[{"name":"OTEL_AUTH"},{"name":"FEEDBACK_TURNSTILE_SECRET"},{"name":"GITHUB_FEEDBACK_TOKEN"}]'; else printf '%s\\n' "$3 $4" >&2; if [[ "$3" == put ]]; then cat >/dev/null; fi; fi; }\n`;
  const env = { TRAVEL_BOOTSTRAP_SECRET: "x".repeat(32), TRAVEL_OTEL_ENDPOINT: "", TRAVEL_OTEL_AUTH: "", TRAVEL_FEEDBACK_ENABLED: "false", TRAVEL_FEEDBACK_GITHUB_ENABLED: "false", TRAVEL_FEEDBACK_TURNSTILE_SECRET: "", TRAVEL_GITHUB_FEEDBACK_TOKEN: "" };
  const disabled = bash(`${mock}${script}`, env);
  assert.equal(disabled.status, 0, disabled.stderr);
  assert.match(disabled.stderr, /put BOOTSTRAP_SECRET/);
  assert.match(disabled.stderr, /delete OTEL_AUTH/);
  assert.match(disabled.stderr, /delete FEEDBACK_TURNSTILE_SECRET/);
  assert.match(disabled.stderr, /delete GITHUB_FEEDBACK_TOKEN/);
  const enabled = bash(`${mock}${script}`, { ...env, TRAVEL_OTEL_ENDPOINT: "https://otel.test", TRAVEL_OTEL_AUTH: "synthetic", TRAVEL_FEEDBACK_ENABLED: "true", TRAVEL_FEEDBACK_GITHUB_ENABLED: "true", TRAVEL_FEEDBACK_TURNSTILE_SECRET: "synthetic", TRAVEL_GITHUB_FEEDBACK_TOKEN: "synthetic" });
  assert.equal(enabled.status, 0, enabled.stderr);
  assert.match(enabled.stderr, /put OTEL_AUTH/);
  assert.match(enabled.stderr, /put FEEDBACK_TURNSTILE_SECRET/);
  assert.match(enabled.stderr, /put GITHUB_FEEDBACK_TOKEN/);
  assert.doesNotMatch(enabled.stderr, /delete/);
  const githubOnly = bash(`${mock}${script}`, { ...env, TRAVEL_FEEDBACK_GITHUB_ENABLED: "true", TRAVEL_GITHUB_FEEDBACK_TOKEN: "synthetic" });
  assert.equal(githubOnly.status, 0, githubOnly.stderr);
  assert.match(githubOnly.stderr, /delete FEEDBACK_TURNSTILE_SECRET/);
  assert.match(githubOnly.stderr, /put GITHUB_FEEDBACK_TOKEN/);
  for (const secret of ["x".repeat(31), " ".repeat(32), ` ${"x".repeat(31)} `]) {
    const invalid = bash(`${mock}${script}`, { ...env, TRAVEL_BOOTSTRAP_SECRET: secret });
    assert.equal(invalid.status, 1);
    assert.match(invalid.stderr, /at least 32/);
    assert.doesNotMatch(invalid.stderr, /put BOOTSTRAP_SECRET/);
  }
});

test("release publication peels annotated tags and rejects a commit that did not pass gates", async () => {
  const script = step(await workflow("release"), "Verify release tag");
  const sha = "a".repeat(64);
  const tag = "b".repeat(64);
  const mock = `gh() { case "$2" in */git/ref/tags/*) printf 'tag\\t%s\\n' "$MOCK_TAG";; */git/tags/*) printf 'commit\\t%s\\n' "$MOCK_COMMIT";; esac; }\n`;
  const env = { TAG: "v0.1.0", RESOLVED_SHA: sha, GITHUB_REPOSITORY: "Jamula/Travel", MOCK_TAG: tag, MOCK_COMMIT: sha };
  const success = bash(`${mock}${script}`, env);
  assert.equal(success.status, 0, success.stderr);
  assert.match(success.stdout, /Verified release tag v0.1.0/);
  const mismatch = bash(`${mock}${script}`, { ...env, MOCK_COMMIT: "c".repeat(64) });
  assert.equal(mismatch.status, 1);
  assert.match(mismatch.stderr, /no longer matches/);
  const direct = bash(`gh() { printf 'commit\\t%s\\n' "$MOCK_COMMIT"; }\n${script}`, env);
  assert.equal(direct.status, 0, direct.stderr);
});
