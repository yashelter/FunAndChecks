// Development Service Worker: no asset caching so live reload and fresh builds always load cleanly.
// Web Push and SKIP_WAITING message handling remain active for local testing.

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

self.addEventListener('activate', (event) => {
    event.waitUntil(self.clients.claim());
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
    const targetUrl = resolveNotificationUrl(event.notification?.data?.url, self.location.origin);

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
