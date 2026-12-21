import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import vm from "node:vm";

test("published service worker deduplicates shell assets and never caches private API or trip navigation", async () => {
  const source = await readFile(new URL("../../../src/Travel.Web/wwwroot/service-worker.published.js", import.meta.url), "utf8");
  const handlers = new Map();
  let cached;
  const self = {
    location: new URL("https://travel.test/service-worker.js"),
    assetsManifest: { version: "test", assets: [{ url: "index.html" }, { url: "app.js" }] },
    importScripts() {},
    skipWaiting() {},
    clients: { claim() {} },
    addEventListener(name, callback) { handlers.set(name, callback); }
  };
  const caches = {
    async open() { return { async addAll(urls) { cached = urls; assert.equal(new Set(urls).size, urls.length); } }; },
    async keys() { return []; },
    async match() { return new Response("shell"); }
  };
  vm.runInNewContext(source, { self, caches, URL, Set, Response, fetch: async () => new Response("network") });
  let installation;
  handlers.get("install")({ waitUntil(promise) { installation = promise; } });
  await installation;
  assert.deepEqual([...cached].sort(), ["https://travel.test/app.js", "https://travel.test/index.html"]);
  let intercepted = false;
  const event = (path, mode = "cors") => ({ request: { method: "GET", url: `https://travel.test${path}`, mode, headers: new Headers() }, respondWith() { intercepted = true; } });
  handlers.get("fetch")(event("/api/v1/trips"));
  assert.equal(intercepted, false);
  handlers.get("fetch")(event("/trips/id", "navigate"));
  assert.equal(intercepted, false);
  handlers.get("fetch")(event("/app.js"));
  assert.equal(intercepted, true);
});
