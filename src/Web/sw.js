// Keeps the app's own files so it opens without a connection. The server puts a hash of those files in the cache's name.
// /api is never cached: chats and tasks stay on the PC.
const cache = 'skreetos-__BUILD__';
const files = ['/', '/connection.js', '/uploads.js', '/commands.js', '/usage.js', '/files.js', '/fab.js', '/app.js', '/style.css', '/manifest.webmanifest', '/icon-192.png', '/apple-touch-icon.png'];

self.addEventListener('install', e => e.waitUntil(caches.open(cache).then(c => c.addAll(files)).then(() => self.skipWaiting())));
self.addEventListener('activate', e => e.waitUntil(caches.keys()
  .then(keys => Promise.all(keys.filter(k => k.startsWith('skreetos-') && k !== cache).map(k => caches.delete(k))))
  .then(() => self.clients.claim())));

self.addEventListener('fetch', e => {
  const url = new URL(e.request.url);
  if (e.request.method !== 'GET' || url.origin !== location.origin || !files.includes(url.pathname)) return;
  e.respondWith(fetch(e.request).catch(() => caches.match(url.pathname).then(r => r || Response.error())));
});
