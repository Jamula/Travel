import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { readFile } from "node:fs/promises";
import test from "node:test";

const workflow = () => readFile(new URL("../../../.github/workflows/azure-deploy.yml", import.meta.url), "utf8");

test("Azure releases use the exact gated SHA and environment-isolated concurrency", async () => {
  const text = await workflow();
  assert.match(text, /uses: \.\/\.github\/workflows\/release-gates\.yml/);
  assert.match(text, /RESOLVED_SHA: \$\{\{ needs\.release-gates\.outputs\.resolved_sha \}\}/);
  assert.match(text, /git fetch --no-tags origin "\$RESOLVED_SHA"\s+git checkout --detach "\$RESOLVED_SHA"\s+test "\$\(git rev-parse HEAD\)" = "\$RESOLVED_SHA"/);
  assert.match(text, /group: azure-deploy-\$\{\{ github\.repository \}\}-\$\{\{ inputs\.environment \}\}\s+cancel-in-progress: false/);
  assert.match(text, /inputs\.environment == 'preview' \|\| github\.ref == 'refs\/heads\/main'/);
  assert.match(text, /pwsh -NoProfile -File infra\/azure\/publish\.ps1/);
});

test("Azure releases pin the official deployment binary and never echo its token", async () => {
  const text = await workflow();
  assert.match(text, /DEPLOYMENT_TOKEN: \$\{\{ secrets\.AZURE_STATIC_WEB_APPS_API_TOKEN \}\}/);
  assert.match(text, /if \[\[ -z "\$DEPLOYMENT_TOKEN" \]\]; then/);
  assert.match(text, /38108a93c2f2386114379516cfd798a5498e7390a523e52e5affb566dfe16446/);
  assert.match(text, /sha256sum -c -/);
  assert.match(text, /FUNCTION_LANGUAGE=dotnetisolated FUNCTION_LANGUAGE_VERSION=10\.0/);
  assert.match(text, /if \[\[ "\$RELEASE_ENVIRONMENT" == "preview" \]\]; then\s+export DEPLOYMENT_ENVIRONMENT=preview\s+elif \[\[ "\$RELEASE_ENVIRONMENT" == "production" \]\]; then\s+unset DEPLOYMENT_ENVIRONMENT/);
  assert.doesNotMatch(text, /print-token|echo "\$DEPLOYMENT_TOKEN"|printf .*DEPLOYMENT_TOKEN/);
});

test("Azure production gates require auth and MCP, while preview can release the foundation", async () => {
  const text = await workflow();
  assert.match(text, /if \[\[ "\$RELEASE_ENVIRONMENT" == "production" \|\| "\$REQUIRE_TRAVEL_API" == "true" \]\]; then/);
  assert.match(text, /\/api\/v1\/auth\/session/);
  assert.match(text, /\/api\/v1\/mcp/);
  assert.match(text, /if \[\[ "\$status" != "401" \]\]; then echo "Travel auth is not deployed/);
  assert.match(text, /if \[\[ "\$status" != "401" \]\]; then echo "Travel MCP is not deployed/);
  assert.match(text, /\/api\/live/);
  assert.doesNotMatch(text, /travel\.jamula\.(net|com)|custom.?domain/i);
});

test("Azure verification allows foundation preview but blocks incomplete production", async () => {
  const text = (await workflow()).replaceAll("\r", "");
  const match = text.match(/      - name: Verify deployed Azure surface\n[\s\S]*?        run: \|\n([\s\S]*)/);
  assert.ok(match);
  const script = match[1].split("\n").map(line => line.startsWith("          ") ? line.slice(10) : line).join("\n");
  const mock = `curl() { if [[ "$*" == *"/api/live"* ]]; then printf '{"status":"alive"}'; elif [[ "$*" == *"/api/v1/auth/session"* ]]; then printf '%s' "$AUTH"; elif [[ "$*" == *"/api/v1/mcp"* ]]; then printf '%s' "$MCP"; fi; }\n`;
  const run = (environment, auth, mcp) => spawnSync("bash", ["-c", `${mock}${script}`], {
    encoding: "utf8",
    env: { ...process.env, RELEASE_ENVIRONMENT: environment, REQUIRE_TRAVEL_API: "false", PUBLIC_ORIGIN: "https://azure.test", AUTH: auth, MCP: mcp },
  });
  assert.equal(run("preview", "404", "404").status, 0);
  assert.equal(run("production", "401", "401").status, 0);
  assert.equal(run("production", "404", "401").status, 1);
  assert.equal(run("production", "401", "404").status, 1);
});
