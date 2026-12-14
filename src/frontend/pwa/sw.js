// Online-only administrative shell. Never open CacheStorage, intercept API calls,
// queue writes or synthesize offline responses.
self.addEventListener("install", event => event.waitUntil(self.skipWaiting()));
self.addEventListener("activate", event => event.waitUntil(self.clients.claim()));
self.addEventListener("fetch", event => {
  const request = event.request;
  const url = new URL(request.url);
  // Only the root navigation participates in installability. All assets and APIs
  // follow the browser/network path without service-worker mediation.
  if (request.mode === "navigate" && request.method === "GET" &&
      url.origin === self.location.origin && url.pathname === "/" && !url.search)
    event.respondWith(fetch(request, {cache:"no-store"}));
});
