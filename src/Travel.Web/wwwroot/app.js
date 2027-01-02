const privateDatabase = "travel-private-v1";
const privateStores = ["state", "itineraries", "queue"];
let database;
function openPrivate() {
  if (!globalThis.indexedDB) return Promise.reject(new Error("Private offline storage is unavailable."));
  if (!database) database = new Promise((resolve, reject) => {
    const request = indexedDB.open(privateDatabase, 1);
    request.onupgradeneeded = () => {
      for (const name of privateStores) if (!request.result.objectStoreNames.contains(name)) request.result.createObjectStore(name);
    };
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => { database = null; reject(request.error); };
  });
  return database;
}
async function privateOperation(store, mode, action) {
  const db = await openPrivate();
  return new Promise((resolve, reject) => {
    const transaction = db.transaction(store, mode);
    const target = transaction.objectStore(store);
    const request = action(target);
    let result;
    if (request) {
      const existing = request.onsuccess;
      request.onsuccess = event => { result = request.result; if (existing) existing.call(request, event); };
    }
    transaction.oncomplete = () => resolve(result);
    transaction.onerror = () => reject(transaction.error);
    transaction.onabort = () => reject(transaction.error);
  });
}
async function privateStoresOperation(stores, mode, action) {
  const db = await openPrivate();
  return new Promise((resolve, reject) => {
    const transaction = db.transaction(stores, mode);
    const targets = Object.fromEntries(stores.map(name => [name, transaction.objectStore(name)]));
    action(targets, transaction);
    transaction.oncomplete = () => resolve();
    transaction.onerror = () => reject(transaction.error);
    transaction.onabort = () => reject(transaction.error);
  });
}
const tripKey = (user, trip) => `${user}:${trip}`;
const queueKey = (user, trip, key) => `${tripKey(user, trip)}:${key}`;
let reconnectReference;
let reconnectSequence = 0, reconnectPending = 0, readinessRequested = false;
let reconnectTrip;
const reconnectTrips = new Map();
let readinessReference, readinessTimer;
function reconnectOwned(trip, sequence) { return sequence === undefined || sequence === (reconnectTrips.get(trip) ?? 0); }
function revalidateReadiness() {
  if (reconnectPending) {
    readinessRequested = true;
    if (readinessReference) readinessReference.invokeMethodAsync("Expire").catch(() => {});
    return;
  }
  if (readinessReference) readinessReference.invokeMethodAsync("Revalidate").catch(() => {});
}
function releaseReconnectReadiness(sequence) {
  if (!reconnectPending || sequence !== reconnectPending) return;
  reconnectPending = 0;
  // An older checklist refresh can still be pending; check parent access independently.
  if (reconnectReference) reconnectReference.invokeMethodAsync("CheckReconnectAccess").catch(() => {});
  if (readinessRequested) {
    readinessRequested = false;
    revalidateReadiness();
  }
}
function pollReadiness() {
  if (readinessReference) readinessReference.invokeMethodAsync("Expire").catch(() => {});
  if (globalThis.document?.hidden) return;
  revalidateReadiness();
}
async function clearPrivate() {
  if (globalThis.caches) for (const name of await caches.keys()) if (name.startsWith("travel-private-")) await caches.delete(name);
  for (const name of privateStores) await privateOperation(name, "readwrite", store => store.clear());
}
async function activeUser() { return await privateOperation("state", "readonly", store => store.get("active")); }
async function clearQueue(user, trip, sequence) {
  if (!user) user = await activeUser();
  if (!user || await activeUser() !== user || !reconnectOwned(trip, sequence)) return false;
  try {
    await privateOperation("queue", "readwrite", store => {
      const request = store.openCursor();
      request.onsuccess = () => {
        if (!reconnectOwned(trip, sequence)) {
          const transaction = request.transaction ?? store.transaction;
          if (transaction?.abort) transaction.abort();
          return;
        }
        const cursor = request.result;
        if (cursor) { if (cursor.value.user === user && cursor.value.trip === trip) cursor.delete(); cursor.continue(); }
      };
    });
    return true;
  } catch (error) {
    if (!reconnectOwned(trip, sequence)) return false;
    throw error;
  }
}
async function forgetTrip(user, trip, sequence) {
  if (!user) user = await activeUser();
  if (!user || !reconnectOwned(trip, sequence)) return false;
  try {
    await privateStoresOperation(["itineraries", "queue"], "readwrite", (stores, transaction) => {
      if (!reconnectOwned(trip, sequence)) { transaction.abort(); return; }
      stores.itineraries.delete(tripKey(user, trip));
      const request = stores.queue.openCursor();
      request.onsuccess = () => {
        if (!reconnectOwned(trip, sequence)) { transaction.abort(); return; }
        const cursor = request.result;
        if (cursor) { if (cursor.value.user === user && cursor.value.trip === trip) cursor.delete(); cursor.continue(); }
      };
    });
    return true;
  } catch (error) {
    if (!reconnectOwned(trip, sequence)) return false;
    throw error;
  }
}
globalThis.Travel = {
  invitationToken() { try { return sessionStorage.getItem("travel.invitation"); } catch { return null; } },
  rememberInvitation(token) { try { if (token) sessionStorage.setItem("travel.invitation", token); else sessionStorage.removeItem("travel.invitation"); } catch {} },
  forgetInvitation() { try { sessionStorage.removeItem("travel.invitation"); } catch {} },
  measure(operation, outcome, duration) {
    const allowedOperations = new Set(["session", "login", "trips", "trip", "collaboration", "offline_replay"]);
    const allowedOutcomes = new Set(["success", "failure", "unauthorized", "not_found", "conflict"]);
    if (!allowedOperations.has(operation) || !allowedOutcomes.has(outcome) || !Number.isFinite(duration) || duration < 0) return;
    if (globalThis.performance?.measure) globalThis.performance.measure(`travel.${operation}.${outcome}`, { duration: Math.min(duration, 300000) });
  },
  async setUser(user) {
    const active = await activeUser();
    if (active && active !== user) await clearPrivate();
    if (active !== user) await privateOperation("state", "readwrite", store => store.put(user, "active"));
  },
  async clearPrivate() { await clearPrivate(); },
  async forgetTrip(trip, sequence) { return await forgetTrip(null, trip, sequence); },
  async saveItinerary(user, trip, entries) {
    await this.setUser(user);
    await privateOperation("state", "readwrite", store => store.put(user, "active"));
    await privateOperation("itineraries", "readwrite", store => store.put({ user, trip, entries }, tripKey(user, trip)));
  },
  async itinerary(trip) {
    const user = await activeUser();
    return user ? await privateOperation("itineraries", "readonly", store => store.get(tripKey(user, trip))) : null;
  },
  async enqueue(user, trip, key, operation, payload) {
    if (await activeUser() !== user) return true;
    const existing = await privateOperation("queue", "readonly", store => store.get(queueKey(user, trip, key)));
    if (existing) return existing.conflict === true;
    await privateOperation("queue", "readwrite", store => store.put({ user, trip, key, operation, payload, time: Date.now(), conflict: false }, queueKey(user, trip, key)));
    return false;
  },
  async queue(user, trip) {
    if (await activeUser() !== user) return [];
    const all = await privateOperation("queue", "readonly", store => store.getAll());
    return (all || []).filter(item => item.user === user && item.trip === trip).sort((a, b) => a.time - b.time || a.key.localeCompare(b.key));
  },
  async dequeue(user, trip, key, sequence) {
    if (await activeUser() === user && reconnectOwned(trip, sequence)) await privateOperation("queue", "readwrite", store => {
      if (reconnectOwned(trip, sequence)) store.delete(queueKey(user, trip, key));
    });
  },
  async markConflict(user, trip, key, sequence) {
    if (await activeUser() !== user || !reconnectOwned(trip, sequence)) return;
    await privateOperation("queue", "readwrite", store => {
      const request = store.get(queueKey(user, trip, key));
      request.onsuccess = () => { const value = request.result; if (value && reconnectOwned(trip, sequence)) { value.conflict = true; store.put(value, queueKey(user, trip, key)); } };
    });
  },
  async clearQueue(user, trip, sequence) { if (!reconnectOwned(trip, sequence)) return; await clearQueue(user, trip, sequence); },
  async offlineState(trip) {
    const user = await activeUser();
    if (!user) return { enabled: false, pending: 0, conflict: false };
    const itinerary = await this.itinerary(trip);
    const queue = await this.queue(user, trip);
    return { enabled: Boolean(itinerary), pending: queue.length, conflict: queue.some(item => item.conflict) };
  },
  listenReconnect(reference) { reconnectReference = reference; },
  stopReconnect() { reconnectReference = null; reconnectPending = 0; readinessRequested = false; },
  setReconnectTrip(trip) {
    if (reconnectTrip === trip) return;
    reconnectTrip = trip;
    reconnectPending = 0;
    readinessRequested = false;
  },
  supersedeReconnect(trip) { if (trip === reconnectTrip) releaseReconnectReadiness(reconnectPending); },
  reconnectReadinessReady(trip, sequence) { if ((trip === undefined || trip === reconnectTrip) && (sequence === undefined || sequence === reconnectPending)) releaseReconnectReadiness(sequence ?? reconnectPending); },
  watchReadiness(reference, delay) {
    readinessReference = reference;
    if (readinessTimer) clearTimeout(readinessTimer);
    readinessTimer = setTimeout(pollReadiness, delay);
  },
  stopReadiness(reference) {
    if (readinessReference !== reference && !(readinessReference?._id != null && readinessReference._id === reference?._id)) return;
    readinessReference = null;
    if (readinessTimer) clearTimeout(readinessTimer);
    readinessTimer = null;
  }
};
if (globalThis.navigator?.serviceWorker && (location.protocol === "https:" || location.hostname === "localhost")) {
  globalThis.navigator.serviceWorker.register("service-worker.js", { updateViaCache: "none" }).catch(() => {});
}
function startReconnect() {
  if (!reconnectReference) { revalidateReadiness(); return; }
  const sequence = ++reconnectSequence;
  if (reconnectTrip) reconnectTrips.set(reconnectTrip, sequence);
  reconnectPending = sequence;
  revalidateReadiness();
  // Readiness can purge a removed trip; wait for replay dispatch, not for its response.
  reconnectReference.invokeMethodAsync("ReconnectWithSequence", sequence).then(released => { if (released !== false) releaseReconnectReadiness(sequence); }).catch(() => releaseReconnectReadiness(sequence));
}
globalThis.Travel.retryReconnect = startReconnect;
globalThis.addEventListener("online", startReconnect);
globalThis.addEventListener("offline", () => { if (reconnectReference) reconnectReference.invokeMethodAsync("Disconnected").catch(() => {}); });
globalThis.addEventListener("focus", () => { if (!document.hidden) revalidateReadiness(); });
globalThis.document?.addEventListener("visibilitychange", () => { if (!document.hidden) revalidateReadiness(); });
Blazor.start();
