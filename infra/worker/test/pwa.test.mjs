import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import vm from "node:vm";

for (const file of ["service-worker.js", "service-worker.published.js"]) test(`${file} separates public shell fallback from private requests`, async () => {
  const source = await readFile(new URL(`../../../src/Travel.Web/wwwroot/${file}`, import.meta.url), "utf8");
  const handlers = new Map();
  let cached;
  let offline = false;
  const self = {
    location: new URL("https://travel.test/service-worker.js"),
    assetsManifest: { version: "test", assets: [{ url: "index.html" }, { url: "app.js" }, { url: "/api/v1/auth/session" }, { url: "/documents/private" }] },
    importScripts() {},
    skipWaiting() {},
    clients: { claim() {} },
    addEventListener(name, callback) { handlers.set(name, callback); }
  };
  const caches = {
    async open() { return { async addAll(urls) { cached = urls; assert.equal(new Set(urls).size, urls.length); } }; },
    async keys() { return []; },
    async match(url) { return new Response(url === "https://travel.test/index.html" ? "public shell" : "asset"); }
  };
  vm.runInNewContext(source, { self, caches, URL, Set, Response, fetch: async () => {
    if (offline) throw new Error("offline");
    return new Response("network");
  } });
  let installation;
  handlers.get("install")({ waitUntil(promise) { installation = promise; } });
  await installation;
  assert.deepEqual([...cached].sort(), ["https://travel.test/app.js", "https://travel.test/index.html"]);
  const event = (path, mode = "cors", headers = {}, method = "GET", origin = "https://travel.test") => {
    let response;
    handlers.get("fetch")({ request: { method, url: `${origin}${path}`, mode, headers: new Headers(headers) }, respondWith(value) { response = value; } });
    return response;
  };
  assert.equal(event("/api/v1/trips"), undefined);
  assert.equal(event("/api/v1/auth/oidc/callback", "navigate"), undefined);
  assert.equal(event("/documents/private"), undefined);
  assert.equal(event("/trips/id", "navigate"), undefined);
  assert.equal(event("/app.js", "cors", { Authorization: "Bearer synthetic" }), undefined);
  assert.equal(event("/app.js", "cors", { Cookie: "synthetic" }), undefined);
  assert.equal(event("/app.js", "cors", {}, "POST"), undefined);
  assert.equal(event("/app.js", "cors", {}, "GET", "https://different.test"), undefined);
  assert.equal(await (await event("/app.js")).text(), "asset");
  offline = true;
  assert.equal(await (await event("/trips/00000000-0000-0000-0000-000000000001", "navigate")).text(), "public shell");
  assert.equal(event("/api/v1/trips"), undefined);
});

test("private offline data is opt-in, isolated across users, and purged with revoked queues", async () => {
  const source = await readFile(new URL("../../../src/Travel.Web/wwwroot/app.js", import.meta.url), "utf8");
  const indexedDB = fakeIndexedDB();
  const global = { indexedDB, navigator: {}, addEventListener() {}, location: { protocol: "http:", hostname: "travel.test" }, Blazor: { start() {} } };
  vm.runInNewContext(source, { globalThis: global, indexedDB, location: global.location, Blazor: global.Blazor, Date, Set, Promise, Error });
  const api = global.Travel;
  const plain = value => JSON.parse(JSON.stringify(value));
  assert.deepEqual(plain(await api.offlineState("trip")), { enabled: false, pending: 0, conflict: false });
  assert.equal(await api.enqueue("owner", "trip", "key", "message", { body: "private" }), true);
  await api.setUser("owner");
  assert.equal(await api.enqueue("owner", "trip", "key", "message", { body: "private" }), false);
  assert.equal((await api.queue("owner", "trip")).length, 1);
  assert.equal(await api.enqueue("owner", "trip", "key", "message", { body: "private" }), false);
  assert.equal((await api.queue("owner", "trip")).length, 1);
  assert.equal(await api.itinerary("trip"), undefined);
  await api.saveItinerary("owner", "trip", [{ title: "Synthetic" }]);
  assert.equal((await api.itinerary("trip")).entries[0].title, "Synthetic");
  assert.deepEqual(plain(await api.offlineState("trip")), { enabled: true, pending: 1, conflict: false });
  await api.markConflict("owner", "trip", "key");
  assert.equal(await api.enqueue("owner", "trip", "key", "message", { body: "private" }), true);
  assert.deepEqual(plain(await api.offlineState("trip")), { enabled: true, pending: 1, conflict: true });
  assert.equal(await api.enqueue("guest", "trip", "other", "message", { body: "private" }), true);
  assert.deepEqual(plain(await api.queue("guest", "trip")), []);
  await api.dequeue("guest", "trip", "key");
  await api.markConflict("guest", "trip", "key");
  await api.clearQueue("guest", "trip");
  assert.equal((await api.queue("owner", "trip")).length, 1);
  await api.setUser("guest");
  assert.deepEqual(plain(await api.queue("owner", "trip")), []);
  assert.equal(await api.itinerary("trip"), undefined);
  assert.deepEqual(plain(await api.offlineState("trip")), { enabled: false, pending: 0, conflict: false });
  await api.saveItinerary("guest", "trip", [{ title: "Guest itinerary" }]);
  assert.equal(await api.enqueue("guest", "trip", "key", "message", { body: "guest" }), false);
  await api.forgetTrip("trip");
  assert.equal(await api.itinerary("trip"), undefined);
  assert.deepEqual(plain(await api.queue("guest", "trip")), []);
  await api.saveItinerary("guest", "trip", [{ title: "Guest itinerary" }]);
  await api.clearPrivate();
  assert.equal(await api.itinerary("trip"), null);
  assert.deepEqual(plain(await api.queue("guest", "trip")), []);
});

let reconnectHarness;
test("readiness gates all triggers for the latest reconnect and releases at dispatch", async () => {
  const handlers = new Map(), documentHandlers = new Map(), timers = new Map();
  const calls = [];
  const document = { hidden: false, addEventListener(name, callback) { documentHandlers.set(name, callback); } };
  const originals = new Map();
  const replace = (name, value) => {
    originals.set(name, Object.getOwnPropertyDescriptor(globalThis, name));
    Object.defineProperty(globalThis, name, { configurable: true, writable: true, value });
  };
  try {
    replace("navigator", {});
    replace("location", { protocol: "http:", hostname: "travel.test" });
    replace("document", document);
    replace("addEventListener", (name, callback) => handlers.set(name, callback));
    replace("Blazor", { start() {} });
    replace("Travel", undefined);
    replace("setTimeout", (callback, delay) => { timers.set(delay, callback); return delay; });
    replace("clearTimeout", delay => timers.delete(delay));
    await import("../../../src/Travel.Web/wwwroot/app.js");
    reconnectHarness = { api: globalThis.Travel, handlers };
    const pending = [];
    const reconnect = { invokeMethodAsync(method) {
      if (method === "CheckReconnectAccess") { calls.push("access"); return Promise.resolve(); }
      assert.equal(method, "Reconnect");
      calls.push("reconnect");
      return new Promise(resolve => pending.push(resolve));
    } };
    const readiness = { invokeMethodAsync(method) { assert.ok(["Revalidate", "Expire"].includes(method)); calls.push(method === "Expire" ? "expiry" : "readiness"); return Promise.resolve(); } };
    globalThis.Travel.setReconnectTrip("A");
    globalThis.Travel.listenReconnect(reconnect);
    globalThis.Travel.watchReadiness(readiness, 100);
    const triggers = () => { handlers.get("focus")(); documentHandlers.get("visibilitychange")(); };
    handlers.get("online")();
    triggers();
    assert.deepEqual(calls, ["reconnect"]);
    document.hidden = true;
    timers.get(100)();
    assert.deepEqual(calls, ["reconnect", "expiry"]);
    document.hidden = false;
    handlers.get("online")();
    pending[0]();
    await new Promise(resolve => setImmediate(resolve));
    triggers();
    assert.deepEqual(calls, ["reconnect", "expiry", "reconnect"]);
    globalThis.Travel.reconnectReadinessReady("A");
    assert.deepEqual(calls, ["reconnect", "expiry", "reconnect", "access", "readiness"]);
    triggers();
    assert.deepEqual(calls, ["reconnect", "expiry", "reconnect", "access", "readiness", "readiness", "readiness"]);
    handlers.get("online")();
    triggers();
    const duringLatest = calls.length;
    pending[1]();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(calls.length, duringLatest);
    pending[2]();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(calls.length, duringLatest + 2);
    assert.deepEqual(calls.slice(-2), ["access", "readiness"]);
    handlers.get("online")();
    globalThis.Travel.setReconnectTrip("B");
    triggers();
    assert.deepEqual(calls.slice(-3), ["reconnect", "readiness", "readiness"]);
    const afterNavigation = calls.length;
    globalThis.Travel.reconnectReadinessReady("A");
    pending[3]();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(calls.length, afterNavigation);
  } finally {
    for (const [name, descriptor] of originals) {
      if (descriptor) Object.defineProperty(globalThis, name, descriptor);
      else delete globalThis[name];
    }
  }
});

test("reconnect dispatch checks access independently of an older pending checklist refresh", async () => {
  const { api, handlers } = reconnectHarness;
  const calls = [];
  const document = { hidden: false, addEventListener() {} };
  const originals = new Map();
  const replace = (name, value) => {
    originals.set(name, Object.getOwnPropertyDescriptor(globalThis, name));
    Object.defineProperty(globalThis, name, { configurable: true, writable: true, value });
  };
  try {
    replace("document", document);
    replace("setTimeout", () => 1);
    replace("clearTimeout", () => {});
    let reconnectDone, accessDone, finishOlderRefresh;
    let refreshPending = true, initialRevalidation = true;
    const olderRefresh = new Promise(resolve => { finishOlderRefresh = resolve; });
    const reconnect = { invokeMethodAsync(method) {
      calls.push(method);
      if (method === "Reconnect") return new Promise(resolve => { reconnectDone = resolve; });
      assert.equal(method, "CheckReconnectAccess");
      return new Promise(resolve => { accessDone = resolve; });
    } };
    const readiness = { invokeMethodAsync(method) {
      assert.equal(method, "Revalidate");
      if (initialRevalidation) {
        initialRevalidation = false;
        calls.push("refresh-start");
        return olderRefresh;
      }
      calls.push(refreshPending ? "normalize" : "refresh");
      return Promise.resolve();
    } };
    api.stopReconnect();
    api.setReconnectTrip("A");
    api.listenReconnect(reconnect);
    api.watchReadiness(readiness, 100);
    api.reconnectReadinessReady("A");
    assert.deepEqual(calls, []);
    handlers.get("focus")();
    assert.deepEqual(calls, ["refresh-start"]);
    handlers.get("online")();
    handlers.get("focus")();
    api.reconnectReadinessReady("B");
    assert.deepEqual(calls, ["refresh-start", "Reconnect"]);
    api.reconnectReadinessReady("A");
    api.reconnectReadinessReady("A");
    assert.deepEqual(calls, ["refresh-start", "Reconnect", "CheckReconnectAccess", "normalize"]);
    assert.equal(typeof accessDone, "function");
    finishOlderRefresh();
    await olderRefresh;
    refreshPending = false;
    assert.deepEqual(calls, ["refresh-start", "Reconnect", "CheckReconnectAccess", "normalize"]);
    reconnectDone();
    await new Promise(resolve => setImmediate(resolve));
    assert.deepEqual(calls, ["refresh-start", "Reconnect", "CheckReconnectAccess", "normalize"]);
    handlers.get("focus")();
    assert.deepEqual(calls, ["refresh-start", "Reconnect", "CheckReconnectAccess", "normalize", "refresh"]);
    accessDone();
    api.stopReadiness(readiness);
  } finally {
    for (const [name, descriptor] of originals) {
      if (descriptor) Object.defineProperty(globalThis, name, descriptor);
      else delete globalThis[name];
    }
  }
});

function fakeIndexedDB() {
  const stores = new Map();
  const database = {
    objectStoreNames: { contains: name => stores.has(name) },
    createObjectStore(name) { stores.set(name, new Map()); },
    transaction(name) {
      const data = stores.get(name);
      const transaction = { objectStore: () => ({
        get(key) { return operation(() => data.get(key)); },
        put(value, key) { return operation(() => data.set(key, value)); },
        delete(key) { return operation(() => data.delete(key)); },
        clear() { return operation(() => data.clear()); },
        getAll() { return operation(() => [...data.values()]); },
        openCursor() {
          const request = {};
          const keys = [...data.keys()];
          let index = 0;
          const advance = () => {
            const key = keys[index++];
            request.result = key === undefined ? null : { value: data.get(key), delete: () => data.delete(key), continue: () => queueMicrotask(advance) };
            if (request.onsuccess) request.onsuccess();
          };
          queueMicrotask(advance);
          return request;
        }
      }) };
      setTimeout(() => { if (transaction.oncomplete) transaction.oncomplete(); }, 0);
      return transaction;
    }
  };
  function operation(action) {
    const request = {};
    queueMicrotask(() => { request.result = action(); if (request.onsuccess) request.onsuccess(); });
    return request;
  }
  return { open() {
    const request = { result: database };
    queueMicrotask(() => { if (request.onupgradeneeded) request.onupgradeneeded(); if (request.onsuccess) request.onsuccess(); });
    return request;
  } };
}
