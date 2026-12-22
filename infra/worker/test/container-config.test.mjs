import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import playwright from "../playwright.config.js";

test("Playwright explicitly selects the local Worker gateway for the API", () => {
  const api = playwright.webServer.find(server => server.command.includes("src/Travel.Api "));
  assert.ok(api);
  assert.equal(api.env.Travel__DataProvider, "worker");
  assert.equal(api.env.Travel__GatewayUrl, "http://localhost:5182");
  assert.equal(playwright.webServer.find(server => server.command.includes("src/Travel.DevGateway ")).url, `${api.env.Travel__GatewayUrl}/health`);
});

test("the retained Worker container explicitly selects its private Worker gateway", async () => {
  const source = await readFile(new URL("../src/index.js", import.meta.url), "utf8");
  assert.match(source, /Travel__DataProvider:\s*"worker"/);
  assert.match(source, /Travel__GatewayUrl:\s*`http:\/\/\$\{internalHost\}`/);
  assert.match(source, /Travel__McpOAuthIssuers__\$\{index\}__TokenAudience/);
});
