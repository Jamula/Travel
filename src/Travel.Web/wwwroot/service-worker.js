try { self.importScripts("./service-worker-assets.js"); } catch { }
const cacheName = `travel-shell-${self.assetsManifest?.version ?? "dev"}`;
const shell = new Set((self.assetsManifest?.assets || [])
  .filter(asset => asset.url && !new URL(asset.url, self.location).pathname.startsWith("/api/") && !new URL(asset.url, self.location).pathname.includes("/documents"))
  .map(asset => new URL(asset.url, self.location).href));
const index = new URL("index.html", self.location).href;
self.addEventListener("install", event => event.waitUntil((async () => {
  const cache = await caches.open(cacheName);
  await cache.addAll([...new Set([index, ...shell])]);
  await self.skipWaiting();
})()));
self.addEventListener("activate", event => event.waitUntil((async () => {
  for (const name of await caches.keys()) if (name.startsWith("travel-shell-") && name !== cacheName) await caches.delete(name);
  await self.clients.claim();
})()));
self.addEventListener("fetch", event => {
  const request = event.request;
  const url = new URL(request.url);
  if (request.method !== "GET" || url.origin !== self.location.origin || url.pathname.startsWith("/api/") || url.pathname.includes("/documents") || request.headers.has("Authorization") || request.headers.has("Cookie")) return;
  if (request.mode === "navigate") {
    if (url.pathname !== "/" && url.pathname !== "/index.html" && !/^\/trips\/[0-9a-f-]{36}$/i.test(url.pathname)) return;
    event.respondWith(fetch(request).catch(() => caches.match(index)));
    return;
  }
  if (shell.has(url.href)) event.respondWith(caches.match(url.href).then(cached => cached || fetch(request)));
});
