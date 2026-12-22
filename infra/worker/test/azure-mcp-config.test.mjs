import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { fileURLToPath } from "node:url";
import { test } from "node:test";

const script = fileURLToPath(new URL("../../azure/configure-mcp-oauth.ps1", import.meta.url));

function run(args = "") {
  const mock = `
$global:LASTEXITCODE = 0
function az {
  if ($args -contains 'list') { return '{"properties":{"Travel__BootstrapSecret":"keep-secret","Travel__McpOAuthScopes__9":"stale","Unrelated":"keep"}}' }
  if ($args -contains 'delete') { $global:deleted = @($args | Where-Object { $_ -like 'Travel__McpOAuthScopes__*' }) }
  if ($args -contains 'set') { $global:written = @($args | Where-Object { $_ -like 'Travel__*' }) }
}
& '${script.replaceAll("'", "''")}' -PublicOrigin 'https://travel.test' -Audience 'https://travel.test/api/mcp' -Issuer 'https://issuer.test/tenant' -JwksUri 'https://keys.test/' -TokenAudience '49b3e142-2061-4918-8928-4ca4d638957e' -Scopes @('api://49b3e142-2061-4918-8928-4ca4d638957e/read') -ScopeGrants @{'api://49b3e142-2061-4918-8928-4ca4d638957e/read'='read'} ${args}
@{deleted=$global:deleted;written=$global:written} | ConvertTo-Json -Depth 4 -Compress
`;
  return JSON.parse(execFileSync("pwsh", ["-NoProfile", "-Command", mock], { encoding: "utf8" }).trim().split("\n").at(-1));
}

test("Azure MCP configuration preserves unrelated secrets and replaces only stale indexed settings", () => {
  const result = run();
  assert.deepEqual(result.deleted, ["Travel__McpOAuthScopes__9"]);
  assert.ok(result.written.includes("Travel__McpPublicOrigin=https://travel.test"));
  assert.ok(result.written.includes("Travel__McpOAuthIssuers__0__TokenAudience=49b3e142-2061-4918-8928-4ca4d638957e"));
  assert.ok(result.written.includes("Travel__McpOAuthIssuers__0__ScopeMappings__0__Scope=api://49b3e142-2061-4918-8928-4ca4d638957e/read"));
  assert.ok(result.written.includes("Travel__McpOAuthIssuers__0__ScopeMappings__0__Grant=read"));
  assert.equal(result.written.some(value => value.includes("BootstrapSecret")), false);
});
