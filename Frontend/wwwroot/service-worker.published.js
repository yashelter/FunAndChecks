// Published Service Worker for FunAndChecks Blazor WebAssembly PWA.
self.importScripts('./service-worker-assets.js');

const CACHE_PREFIX = 'funandchecks-cache-';
const CACHE_NAME = CACHE_PREFIX + ((self.assetsManifest && self.assetsManifest.version) || 'v1');
const CACHE_BATCH_SIZE = 8;
const CACHE_READ_TIMEOUT_MS = 5000;
const recoveryClients = new Set();
const RECOVERY_WINDOW_MS = 120000;

const ASSET_INCLUDE_PATTERNS = [
    /\.wasm$/,
    /\.js$/,
    /\.css$/,
    /\.dat$/,
    /\.json$/,
    /\.html$/,
    /\.png$/,
    /\.svg$/,
    /\.woff2?$/,
    /\.webmanifest$/
];
const ASSET_EXCLUDE_PATTERNS = [
    /^service-worker\.js$/,
    /^service-worker\.published\.js$/
];
const NETWORK_ONLY_PREFIXES = [
    '/api/',
    '/apiHub/',
    '/internal/',
    '/metrics/',
    '/health',
    '/scalar',
    '/openapi/'
];

function stripQueryAndHash(url) {
    return String(url || '').split(/[?#]/)[0];
}

function shouldCacheAsset(assetUrl) {
    const clean = stripQueryAndHash(assetUrl).replace(/^\.?\//, '');
    if (!clean) return false;
    if (ASSET_EXCLUDE_PATTERNS.some((re) => re.test(clean))) return false;
    return ASSET_INCLUDE_PATTERNS.some((re) => re.test(clean));
}

function shouldBypassFetch(request, url) {
    if (!request || request.method !== 'GET') return true;
    if (!url || url.origin !== self.location.origin) return true;
    return NETWORK_ONLY_PREFIXES.some((prefix) => url.pathname.startsWith(prefix));
}

function parsePushPayload(data) {
    const fallback = { title: 'FunAndChecks', body: '', url: '/', tag: undefined };
    if (!data) return fallback;

    let text = '';
    try {
        text = data.text();
    } catch {
        return fallback;
    }

    if (!text) return fallback;

    try {
        const parsed = JSON.parse(text);
        if (parsed && typeof parsed === 'object') {
            return {
                title: typeof parsed.title === 'string' && parsed.title.trim() ? parsed.title : 'FunAndChecks',
                body: typeof parsed.body === 'string' ? parsed.body : '',
                url: typeof parsed.url === 'string' && parsed.url.trim() ? parsed.url : '/',
                tag: typeof parsed.tag === 'string' && parsed.tag.trim() ? parsed.tag : undefined
            };
        }
    } catch {
        // Not JSON; fall back to plain text body.
    }

    return { title: 'FunAndChecks', body: text, url: '/', tag: undefined };
}

function resolveNotificationUrl(rawUrl, origin) {
    try {
        const resolved = new URL(rawUrl || '/', origin);
        if (resolved.origin !== origin) return origin + '/';
        return resolved.href;
    } catch {
        return origin + '/';
    }
}

async function onInstall() {
    const assets = (self.assetsManifest && Array.isArray(self.assetsManifest.assets)) ? self.assetsManifest.assets : [];
    const assetsRequests = assets
        .filter((asset) => asset && shouldCacheAsset(asset.url))
        .map((asset) => {
            const init = asset.hash
                ? { integrity: asset.hash, cache: 'no-cache' }
                : { cache: 'no-cache' };
            return new Request(asset.url, init);
        });

    const cache = await caches.open(CACHE_NAME);
    // Batch precaching so memory-constrained browsers (e.g. older iOS Safari) do not OOM on 80+ parallel fetches.
    for (let i = 0; i < assetsRequests.length; i += CACHE_BATCH_SIZE) {
        await cache.addAll(assetsRequests.slice(i, i + CACHE_BATCH_SIZE));
    }

    // Only skipWaiting automatically on first install when no active SW exists yet;
    // existing tabs receive the update banner and trigger SKIP_WAITING explicitly.
    if (!(self.registration && self.registration.active)) {
        await self.skipWaiting();
    }
}

async function onActivate() {
    const cacheKeys = await caches.keys();
    await Promise.all(
        cacheKeys
            .filter((key) => key.startsWith(CACHE_PREFIX) && key !== CACHE_NAME)
            .map((key) => caches.delete(key))
    );
    await self.clients.claim();
}

async function readCachedResponse(request) {
    const cache = await caches.open(CACHE_NAME);
    if (request.mode === 'navigate') {
        return cache.match('index.html');
    }
    return cache.match(request, { ignoreSearch: true });
}

async function onFetch(request) {
    let timer;
    try {
        const deadline = new Promise(resolve => {
            timer = setTimeout(resolve, CACHE_READ_TIMEOUT_MS);
        });
        const cached = await Promise.race([readCachedResponse(request), deadline]);
        if (cached) return cached;
    } catch (error) {
        console.warn('Static cache read failed', error);
    } finally {
        clearTimeout(timer);
    }
    return fetch(request);
}

self.addEventListener('install', (event) => {
    event.waitUntil(onInstall());
});

self.addEventListener('activate', (event) => {
    event.waitUntil(onActivate());
});

self.addEventListener('fetch', (event) => {
    let url;
    try {
        url = new URL(event.request.url);
    } catch {
        return;
    }

    if (shouldBypassFetch(event.request, url)) {
        return;
    }

    if (event.request.mode === 'navigate' && url.searchParams.has('fc-startup-retry')) {
        const id = event.resultingClientId;
        if (id) {
            recoveryClients.add(id);
            setTimeout(() => recoveryClients.delete(id), RECOVERY_WINDOW_MS);
        }
        event.respondWith(fetch(event.request, { cache: 'reload' }).catch(() => onFetch(event.request)));
        return;
    }
    if (recoveryClients.has(event.clientId)) {
        event.respondWith(fetch(event.request, { cache: 'reload' }).catch(() => onFetch(event.request)));
        return;
    }
    event.respondWith(onFetch(event.request));
});

self.addEventListener('message', (event) => {
    if (event.data && event.data.type === 'SKIP_WAITING') {
        self.skipWaiting();
    }
});

self.addEventListener('push', (event) => {
    const payload = parsePushPayload(event.data);
    event.waitUntil(
        self.registration.showNotification(payload.title, {
            body: payload.body,
            icon: '/icon-192.png',
            badge: '/favicon.png',
            data: { url: payload.url || '/' },
            tag: payload.tag
        })
    );
});

self.addEventListener('notificationclick', (event) => {
    event.notification.close();
    const rawUrl = event.notification && event.notification.data ? event.notification.data.url : '/';
    const targetUrl = resolveNotificationUrl(rawUrl, self.location.origin);

    event.waitUntil((async () => {
        const windowClients = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
        for (const client of windowClients) {
            if (!client.url) continue;
            let clientOrigin = '';
            try { clientOrigin = new URL(client.url).origin; } catch { continue; }
            if (clientOrigin !== self.location.origin) continue;

            if (client.url !== targetUrl && typeof client.navigate === 'function') {
                try { await client.navigate(targetUrl); } catch { }
            }
            if (typeof client.focus === 'function') {
                return client.focus();
            }
            return client;
        }
        return self.clients.openWindow(targetUrl);
    })());
});
