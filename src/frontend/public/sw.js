/* ControlPlane Service Worker — App Shell Cache + Web Push Handler */
const SW_VERSION = '__CP_SW_VERSION__'
const PRECACHE_ASSETS = ['/', '/index.html', '/manifest.webmanifest', '/favicon.svg']
const CACHE_PREFIX = 'controlplane-shell-'
const EFFECTIVE_VERSION = SW_VERSION.startsWith('__') ? 'dev' : SW_VERSION
const CACHE_NAME = `${CACHE_PREFIX}${EFFECTIVE_VERSION}`

const NETWORK_ONLY_PREFIXES = [
  '/api/',
  '/hubs/',
  '/agent-hub',
  '/mcp',
  '/auth/',
  '/health',
  '/alive',
]

self.addEventListener('install', (event) => {
  event.waitUntil(
    caches.open(CACHE_NAME).then((cache) => cache.addAll(PRECACHE_ASSETS))
  )
})

self.addEventListener('activate', (event) => {
  event.waitUntil(
    (async () => {
      const keys = await caches.keys()
      await Promise.all(
        keys
          .filter((key) => key.startsWith(CACHE_PREFIX) && key !== CACHE_NAME)
          .map((key) => caches.delete(key))
      )
      await self.clients.claim()
    })()
  )
})

self.addEventListener('message', (event) => {
  if (event.data && event.data.type === 'SKIP_WAITING') {
    self.skipWaiting()
  }
})

self.addEventListener('fetch', (event) => {
  const { request } = event
  if (request.method !== 'GET') return

  const url = new URL(request.url)
  if (url.origin !== self.location.origin) return

  if (NETWORK_ONLY_PREFIXES.some((prefix) => url.pathname.startsWith(prefix))) {
    return
  }

  // Navigation requests: network-first with cached app shell fallback
  if (request.mode === 'navigate') {
    event.respondWith(
      (async () => {
        try {
          const networkResponse = await fetch(request)
          if (networkResponse && networkResponse.ok) {
            const cache = await caches.open(CACHE_NAME)
            cache.put('/index.html', networkResponse.clone()).catch(() => {})
          }
          return networkResponse
        } catch {
          const cache = await caches.open(CACHE_NAME)
          const cached = await cache.match('/index.html')
          if (cached) return cached
          return new Response('ControlPlane is offline.', {
            status: 503,
            statusText: 'Service Unavailable',
            headers: { 'Content-Type': 'text/plain; charset=utf-8' },
          })
        }
      })()
    )
    return
  }

  // Hashed Vite assets: cache-first
  if (url.pathname.startsWith('/assets/')) {
    event.respondWith(
      (async () => {
        const cache = await caches.open(CACHE_NAME)
        const cached = await cache.match(request)
        if (cached) return cached
        const response = await fetch(request)
        if (response && response.ok) {
          cache.put(request, response.clone()).catch(() => {})
        }
        return response
      })()
    )
    return
  }

  // Icons, manifest, favicon: stale-while-revalidate
  if (
    url.pathname.startsWith('/icons/') ||
    url.pathname === '/favicon.svg' ||
    url.pathname === '/manifest.webmanifest'
  ) {
    event.respondWith(
      (async () => {
        const cache = await caches.open(CACHE_NAME)
        const cached = await cache.match(request)
        const fetchPromise = fetch(request)
          .then((response) => {
            if (response && response.ok) {
              cache.put(request, response.clone()).catch(() => {})
            }
            return response
          })
          .catch(() => cached)
        return cached || fetchPromise
      })()
    )
  }
})

self.addEventListener('push', (event) => {
  let payload = {
    title: 'ControlPlane Alert',
    body: 'New infrastructure notification received.',
    tag: 'controlplane-notification',
    url: '/',
    category: 'General',
  }

  if (event.data) {
    try {
      const parsed = event.data.json()
      payload = { ...payload, ...parsed }
    } catch {
      const text = event.data.text()
      if (text) {
        payload.body = text
      }
    }
  }

  const options = {
    body: payload.body,
    icon: '/icons/icon-192.png',
    badge: '/icons/badge-72.png',
    tag: payload.tag || undefined,
    renotify: Boolean(payload.tag),
    data: {
      url: payload.url || '/',
      category: payload.category,
      jobId: payload.jobId,
      hostId: payload.hostId,
    },
  }

  event.waitUntil(self.registration.showNotification(payload.title, options))
})

self.addEventListener('notificationclick', (event) => {
  event.notification.close()
  const rawUrl = (event.notification.data && event.notification.data.url) || '/'
  const targetUrl = new URL(rawUrl, self.location.origin).href

  event.waitUntil(
    (async () => {
      const windowClients = await self.clients.matchAll({
        type: 'window',
        includeUncontrolled: true,
      })

      for (const client of windowClients) {
        if (client.url.startsWith(self.location.origin) && 'focus' in client) {
          await client.focus()
          client.postMessage({ type: 'CP_NAVIGATE', url: rawUrl })
          return
        }
      }

      if (self.clients.openWindow) {
        await self.clients.openWindow(targetUrl)
      }
    })()
  )
})
