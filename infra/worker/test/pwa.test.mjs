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
  await api.dequeue("owner", "trip", "key", 999);
  await api.markConflict("owner", "trip", "key", 999);
  assert.equal((await api.queue("owner", "trip")).length, 1);
  assert.equal((await api.queue("owner", "trip"))[0].conflict, false);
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
  await api.clearQueue("owner", "trip", 999);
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

test("private offline forgetTrip fences a newer reconnect before storage deletion and cursor cleanup", async () => {
  const { api, handlers, restore } = await reconnectHarness();
  let beforeCursor;
  const indexedDB = fakeIndexedDB(() => beforeCursor?.());
  const original = Object.getOwnPropertyDescriptor(globalThis, "indexedDB");
  Object.defineProperty(globalThis, "indexedDB", { configurable: true, writable: true, value: indexedDB });
  try {
    api.setReconnectTrip("trip");
    api.listenReconnect({ invokeMethodAsync() { return Promise.resolve(); } });
    await api.setUser("owner");
    await api.saveItinerary("owner", "trip", [{ title: "Synthetic" }]);
    await api.enqueue("owner", "trip", "key", "message", { body: "Synthetic" });
    handlers.get("online")();
    await api.forgetTrip("trip", 0);
    assert.equal((await api.itinerary("trip")).entries[0].title, "Synthetic");
    assert.equal((await api.queue("owner", "trip")).length, 1);
    beforeCursor = () => { beforeCursor = null; handlers.get("online")(); };
    await api.forgetTrip("trip", 1);
    assert.equal((await api.itinerary("trip")).entries[0].title, "Synthetic");
    assert.equal((await api.queue("owner", "trip")).length, 1);
    await api.forgetTrip("trip", 2);
    assert.equal((await api.queue("owner", "trip")).length, 0);
    await api.saveItinerary("owner", "trip", [{ title: "Synthetic" }]);
    await api.enqueue("owner", "trip", "key", "message", { body: "Synthetic" });
    api.setReconnectTrip("other");
    handlers.get("online")();
    await api.forgetTrip("trip", 2);
    assert.equal(await api.itinerary("trip"), undefined);
    assert.equal((await api.queue("owner", "trip")).length, 0);
    await api.enqueue("owner", "trip", "first", "message", { body: "Synthetic" });
    await api.enqueue("owner", "trip", "second", "message", { body: "Synthetic" });
    await api.saveItinerary("owner", "trip", [{ title: "Synthetic" }]);
    api.setReconnectTrip("trip");
    let visits = 0;
    beforeCursor = () => { if (++visits === 2) handlers.get("online")(); };
    assert.equal(await api.forgetTrip("trip", 2), false);
    assert.equal((await api.queue("owner", "trip")).length, 2);
    assert.equal((await api.itinerary("trip")).entries[0].title, "Synthetic");
  } finally {
    if (original) Object.defineProperty(globalThis, "indexedDB", original);
    else delete globalThis.indexedDB;
    api.stopReconnect();
    restore();
  }
});

let savedHarness;
async function reconnectHarness() {
  const { handlers, documentHandlers, timers } = savedHarness ?? { handlers: new Map(), documentHandlers: new Map(), timers: new Map() };
  const document = { hidden: false, addEventListener(name, callback) { documentHandlers.set(name, callback); } };
  const originals = new Map();
  const replace = (name, value) => {
    originals.set(name, Object.getOwnPropertyDescriptor(globalThis, name));
    Object.defineProperty(globalThis, name, { configurable: true, writable: true, value });
  };
    replace("navigator", {});
    replace("location", { protocol: "http:", hostname: "travel.test" });
    replace("document", document);
    replace("addEventListener", (name, callback) => handlers.set(name, callback));
    replace("Blazor", { start() {} });
    replace("Travel", undefined);
    replace("setTimeout", (callback, delay) => { timers.set(delay, callback); return delay; });
    replace("clearTimeout", delay => timers.delete(delay));
    if (!savedHarness) {
      await import("../../../src/Travel.Web/wwwroot/app.js");
      savedHarness = { api: globalThis.Travel, handlers, documentHandlers, timers };
    }
    return { ...savedHarness, document, restore() {
      for (const [name, descriptor] of originals) {
        if (descriptor) Object.defineProperty(globalThis, name, descriptor);
        else delete globalThis[name];
      }
    } };
}
test("readiness gates all triggers for the latest reconnect and releases at dispatch", async () => {
  const { api, handlers, documentHandlers, timers, document, restore } = await reconnectHarness();
  const calls = [];
  try {
    const pending = [], sequences = [];
    const reconnect = { invokeMethodAsync(method, sequence) {
      if (method === "CheckReconnectAccess") { calls.push("access"); return Promise.resolve(); }
      assert.equal(method, "ReconnectWithSequence");
      assert.equal(typeof sequence, "number");
      sequences.push(sequence);
      calls.push("reconnect");
      return new Promise(resolve => pending.push(resolve));
    } };
    const readiness = { invokeMethodAsync(method) { assert.ok(["Revalidate", "Expire"].includes(method)); calls.push(method === "Expire" ? "expiry" : "readiness"); return Promise.resolve(); } };
    api.setReconnectTrip("A");
    api.listenReconnect(reconnect);
    api.watchReadiness(readiness, 100);
    const triggers = () => { handlers.get("focus")(); documentHandlers.get("visibilitychange")(); };
    handlers.get("online")();
    triggers();
    assert.deepEqual(calls, ["expiry", "reconnect", "expiry", "expiry"]);
    document.hidden = true;
    timers.get(100)();
    assert.deepEqual(calls, ["expiry", "reconnect", "expiry", "expiry", "expiry"]);
    document.hidden = false;
    handlers.get("online")();
    pending[0]();
    await new Promise(resolve => setImmediate(resolve));
    triggers();
    assert.deepEqual(calls, ["expiry", "reconnect", "expiry", "expiry", "expiry", "expiry", "reconnect", "expiry", "expiry"]);
    api.reconnectReadinessReady("A");
    assert.deepEqual(calls.slice(-2), ["access", "readiness"]);
    triggers();
    assert.deepEqual(calls.slice(-2), ["readiness", "readiness"]);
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
    assert.ok(sequences[0] > 0);
    assert.deepEqual(sequences, [sequences[0], sequences[0] + 1, sequences[0] + 2]);
    handlers.get("online")();
    api.setReconnectTrip("B");
    triggers();
    assert.deepEqual(calls.slice(-3), ["reconnect", "readiness", "readiness"]);
    const afterNavigation = calls.length;
    api.reconnectReadinessReady("A");
    pending[3]();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(calls.length, afterNavigation);
  } finally {
    restore();
  }
});

test("reconnect dispatch checks access independently of an older pending checklist refresh", async () => {
  const { api, handlers, document, restore } = await reconnectHarness();
  const calls = [];
  try {
    let reconnectDone, accessDone, finishOlderRefresh, sequence;
    let refreshPending = true, initialRevalidation = true;
    const olderRefresh = new Promise(resolve => { finishOlderRefresh = resolve; });
    const reconnect = { invokeMethodAsync(method, currentSequence) {
      calls.push(method);
      if (method === "ReconnectWithSequence") { assert.ok(currentSequence > 0); sequence = currentSequence; return new Promise(resolve => { reconnectDone = resolve; }); }
      assert.equal(method, "CheckReconnectAccess");
      return new Promise(resolve => { accessDone = resolve; });
    } };
    const readiness = { invokeMethodAsync(method) {
      if (method === "Expire") return Promise.resolve();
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
    assert.deepEqual(calls, ["refresh-start", "ReconnectWithSequence"]);
    api.reconnectReadinessReady("A", 0);
    assert.deepEqual(calls, ["refresh-start", "ReconnectWithSequence"]);
    api.reconnectReadinessReady("A", sequence);
    api.reconnectReadinessReady("A", sequence);
    assert.deepEqual(calls, ["refresh-start", "ReconnectWithSequence", "CheckReconnectAccess", "normalize"]);
    assert.equal(typeof accessDone, "function");
    finishOlderRefresh();
    await olderRefresh;
    refreshPending = false;
    assert.deepEqual(calls, ["refresh-start", "ReconnectWithSequence", "CheckReconnectAccess", "normalize"]);
    reconnectDone();
    await new Promise(resolve => setImmediate(resolve));
    assert.deepEqual(calls, ["refresh-start", "ReconnectWithSequence", "CheckReconnectAccess", "normalize"]);
    handlers.get("focus")();
    assert.deepEqual(calls, ["refresh-start", "ReconnectWithSequence", "CheckReconnectAccess", "normalize", "refresh"]);
    accessDone();
    api.stopReadiness(readiness);
  } finally {
    restore();
  }
});

test("inconclusive reconnect preflight leaves readiness gated until a later retry", async () => {
  const { api, handlers, restore } = await reconnectHarness();
  const calls = [];
  let result = false;
  try {
    api.setReconnectTrip("held");
    api.listenReconnect({ invokeMethodAsync(method) { calls.push(method); return Promise.resolve(result); } });
    handlers.get("online")();
    await new Promise(resolve => setImmediate(resolve));
    assert.deepEqual(calls, ["ReconnectWithSequence"]);
    result = true;
    handlers.get("online")();
    await new Promise(resolve => setImmediate(resolve));
    assert.deepEqual(calls, ["ReconnectWithSequence", "ReconnectWithSequence", "CheckReconnectAccess"]);
  } finally { api.stopReconnect(); restore(); }
});

function fakeIndexedDB(beforeCursor) {
  const stores = new Map();
  const database = {
    objectStoreNames: { contains: name => stores.has(name) },
    createObjectStore(name) { stores.set(name, new Map()); },
    transaction(names) {
      const selected = typeof names === "string" ? [names] : names;
      const snapshots = new Map(selected.map(name => [name, new Map(stores.get(name))]));
      let aborted = false;
      const transaction = { abort() {
        aborted = true;
        for (const [name, snapshot] of snapshots) {
          const data = stores.get(name);
          data.clear();
          for (const [key, value] of snapshot) data.set(key, value);
        }
        transaction.error = new Error("Synthetic abort");
        setImmediate(() => transaction.onabort?.());
      }, objectStore: name => {
        const data = stores.get(name);
        return {
        transaction,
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
            beforeCursor?.();
            const key = keys[index++];
            request.result = key === undefined ? null : { value: data.get(key), delete: () => data.delete(key), continue: () => queueMicrotask(advance) };
            if (request.onsuccess) request.onsuccess();
          };
          queueMicrotask(advance);
          return request;
        }
        };
      } };
      setImmediate(() => { if (!aborted && transaction.oncomplete) transaction.oncomplete(); });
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
