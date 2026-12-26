const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const publishedSwSource = fs.readFileSync(
    path.join(__dirname, '../Frontend/wwwroot/service-worker.published.js'),
    'utf8'
);
const devSwSource = fs.readFileSync(
    path.join(__dirname, '../Frontend/wwwroot/service-worker.js'),
    'utf8'
);
const pwaJsSource = fs.readFileSync(
    path.join(__dirname, '../Frontend/wwwroot/js/pwa.js'),
    'utf8'
);

function createPublishedSwHarness({
    version = 'v42',
    assets = [],
    hasActiveWorker = false,
    existingCacheKeys = [],
    initialCacheEntries = {},
    windowClients = []
} = {}) {
    const listeners = new Map();
    const cacheStore = new Map();
    for (const key of existingCacheKeys) {
        cacheStore.set(key, new Map());
    }
    if (Object.keys(initialCacheEntries).length > 0) {
        const currentName = `funandchecks-cache-${version}`;
        const entries = new Map(Object.entries(initialCacheEntries));
        cacheStore.set(currentName, entries);
    }

    const fetchCalls = [];
    const shownNotifications = [];
    const openedWindows = [];
    let skipWaitingCalled = 0;
    let claimCalled = 0;

    function normalizeKey(reqOrUrl) {
        const raw = typeof reqOrUrl === 'string' ? reqOrUrl : reqOrUrl.url;
        return new URL(raw, 'https://example.test/').href;
    }

    const caches = {
        async open(name) {
            if (!cacheStore.has(name)) cacheStore.set(name, new Map());
            const map = cacheStore.get(name);
            return {
                async addAll(reqs) {
                    for (const r of reqs) {
                        map.set(normalizeKey(r), { request: r, url: normalizeKey(r), ok: true });
                    }
                },
                async match(req, opts = {}) {
                    const target = normalizeKey(req);
                    if (map.has(target)) return map.get(target);
                    if (opts.ignoreSearch) {
                        const targetNoSearch = target.split('?')[0];
                        for (const [k, v] of map.entries()) {
                            if (k.split('?')[0] === targetNoSearch) return v;
                        }
                    }
                    return undefined;
                }
            };
        },
        async keys() {
            return Array.from(cacheStore.keys());
        },
        async delete(key) {
            return cacheStore.delete(key);
        }
    };

    class MockRequest {
        constructor(url, init = {}) {
            this.url = new URL(url, 'https://example.test/').href;
            this.method = init.method || 'GET';
            this.integrity = init.integrity;
            this.cache = init.cache;
            this.mode = init.mode;
        }
    }

    const self = {
        location: { origin: 'https://example.test' },
        assetsManifest: { version, assets },
        registration: {
            active: hasActiveWorker ? {} : null,
            async showNotification(title, options) {
                shownNotifications.push({ title, options });
            }
        },
        clients: {
            async claim() {
                claimCalled++;
            },
            async matchAll() {
                return windowClients;
            },
            async openWindow(url) {
                openedWindows.push(url);
                return { url };
            }
        },
        importScripts() {},
        async skipWaiting() {
            skipWaitingCalled++;
        },
        addEventListener(type, fn) {
            listeners.set(type, fn);
        }
    };

    const fetch = async (req) => {
        const url = typeof req === 'string' ? req : req.url;
        fetchCalls.push(url);
        return { fromNetwork: true, url };
    };

    const context = { self, caches, Request: MockRequest, URL, fetch, setTimeout, clearTimeout };
    vm.runInNewContext(publishedSwSource, context);

    return {
        context,
        listeners,
        cacheStore,
        fetchCalls,
        shownNotifications,
        openedWindows,
        get skipWaitingCalled() { return skipWaitingCalled; },
        get claimCalled() { return claimCalled; },
        async dispatchInstall() {
            let pending;
            await listeners.get('install')({ waitUntil(p) { pending = p; } });
            return pending;
        },
        async dispatchActivate() {
            let pending;
            await listeners.get('activate')({ waitUntil(p) { pending = p; } });
            return pending;
        },
        dispatchFetch(req) {
            let responsePromise = null;
            let responded = false;
            listeners.get('fetch')({
                request: req,
                respondWith(p) {
                    responded = true;
                    responsePromise = p;
                }
            });
            return { responded, responsePromise };
        },
        async dispatchPush(dataText) {
            let pending;
            listeners.get('push')({
                data: dataText === undefined ? null : { text: () => dataText },
                waitUntil(p) { pending = p; }
            });
            return pending;
        },
        async dispatchNotificationClick(notificationData) {
            let closed = false;
            let pending;
            listeners.get('notificationclick')({
                notification: {
                    data: notificationData,
                    close() { closed = true; }
                },
                waitUntil(p) { pending = p; }
            });
            await pending;
            return closed;
        },
        dispatchMessage(data) {
            listeners.get('message')({ data });
        }
    };
}

test('published SW caches matching static/WASM assets and excludes service-worker.js', () => {
    const sw = createPublishedSwHarness();
    const { shouldCacheAsset } = sw.context;

    assert.equal(shouldCacheAsset('index.html'), true);
    assert.equal(shouldCacheAsset('_framework/dotnet.native.wasm'), true);
    assert.equal(shouldCacheAsset('_framework/blazor.webassembly.js'), true);
    assert.equal(shouldCacheAsset('css/dashboard.css'), true);
    assert.equal(shouldCacheAsset('_framework/icudt_no_CJK.dat'), true);
    assert.equal(shouldCacheAsset('appsettings.json'), true);
    assert.equal(shouldCacheAsset('icon-192.png'), true);
    assert.equal(shouldCacheAsset('logo.svg'), true);
    assert.equal(shouldCacheAsset('fonts/inter.woff2'), true);
    assert.equal(shouldCacheAsset('fonts/inter.woff'), true);
    assert.equal(shouldCacheAsset('manifest.webmanifest'), true);

    assert.equal(shouldCacheAsset('service-worker.js'), false);
    assert.equal(shouldCacheAsset('service-worker.published.js'), false);
    assert.equal(shouldCacheAsset('loading/loading.mp4'), false);
});

test('published SW bypasses API, SignalR, internal, health, scalar, openapi, and non-GET requests', async () => {
    const sw = createPublishedSwHarness({
        initialCacheEntries: {
            'https://example.test/index.html': { ok: true, url: 'https://example.test/index.html' }
        }
    });
    const bypassPaths = [
        '/api/me',
        '/api/me/push/config',
        '/apiHub/notifications',
        '/internal/metrics',
        '/metrics/',
        '/metrics/d/load',
        '/health',
        '/scalar/v1',
        '/openapi/v1.json'
    ];

    for (const p of bypassPaths) {
        const res = sw.dispatchFetch({ url: `https://example.test${p}`, method: 'GET', mode: 'cors' });
        assert.equal(res.responded, false, `Expected ${p} to bypass SW`);
    }

    const postRes = sw.dispatchFetch({ url: 'https://example.test/index.html', method: 'POST', mode: 'cors' });
    assert.equal(postRes.responded, false);

    const crossOriginRes = sw.dispatchFetch({ url: 'https://fonts.googleapis.com/css2?family=Inter', method: 'GET', mode: 'cors' });
    assert.equal(crossOriginRes.responded, false);

    // /metrics (no trailing slash) is the Blazor bridge page that sets the monitoring cookie;
    // /metrics/ (with trailing slash) is Grafana behind Caddy and must bypass the SW.
    const bridgeRes = sw.dispatchFetch({ url: 'https://example.test/metrics', method: 'GET', mode: 'navigate' });
    assert.equal(bridgeRes.responded, true);
    await bridgeRes.responsePromise;
    const grafanaNavRes = sw.dispatchFetch({ url: 'https://example.test/metrics/', method: 'GET', mode: 'navigate' });
    assert.equal(grafanaNavRes.responded, false);
});

test('published SW install caches with integrity and only auto-skipWaits on first install', async () => {
    const assets = [
        { url: 'index.html', hash: 'sha256-idx' },
        { url: '_framework/Frontend.wasm', hash: 'sha256-wasm' },
        { url: 'service-worker.js', hash: 'sha256-sw' }
    ];

    const firstInstall = createPublishedSwHarness({ version: 'v1', assets, hasActiveWorker: false });
    await firstInstall.dispatchInstall();
    assert.equal(firstInstall.skipWaitingCalled, 1);

    const cache = firstInstall.cacheStore.get('funandchecks-cache-v1');
    assert.equal(cache.has('https://example.test/index.html'), true);
    assert.equal(cache.get('https://example.test/index.html').request.integrity, 'sha256-idx');
    assert.equal(cache.has('https://example.test/_framework/Frontend.wasm'), true);
    assert.equal(cache.has('https://example.test/service-worker.js'), false);

    const upgradeInstall = createPublishedSwHarness({ version: 'v2', assets, hasActiveWorker: true });
    await upgradeInstall.dispatchInstall();
    assert.equal(upgradeInstall.skipWaitingCalled, 0);

    upgradeInstall.dispatchMessage({ type: 'SKIP_WAITING' });
    assert.equal(upgradeInstall.skipWaitingCalled, 1);
});

test('published SW activate removes old funandchecks-cache-* entries and claims clients', async () => {
    const sw = createPublishedSwHarness({
        version: 'v3',
        existingCacheKeys: ['funandchecks-cache-v1', 'funandchecks-cache-v2', 'funandchecks-cache-v3', 'other-cache']
    });
    await sw.dispatchActivate();
    assert.equal(sw.cacheStore.has('funandchecks-cache-v1'), false);
    assert.equal(sw.cacheStore.has('funandchecks-cache-v2'), false);
    assert.equal(sw.cacheStore.has('funandchecks-cache-v3'), true);
    assert.equal(sw.cacheStore.has('other-cache'), true);
    assert.equal(sw.claimCalled, 1);
});

test('published SW falls back to the network when device storage fails or stalls', async () => {
    const sw = createPublishedSwHarness({});
    sw.context.caches.open = async () => { throw Error('Storage unavailable'); };
    const nav = sw.dispatchFetch({ url: 'https://example.test/admin', method: 'GET', mode: 'navigate' });
    assert.equal((await nav.responsePromise).fromNetwork, true);

    sw.context.caches.open = () => new Promise(() => {});
    sw.context.setTimeout = callback => setTimeout(callback, 0);
    const wasm = sw.dispatchFetch({ url: 'https://example.test/_framework/Frontend.wasm', method: 'GET' });
    assert.equal((await wasm.responsePromise).fromNetwork, true);
    assert.equal(sw.fetchCalls.length, 2);
});

test('manual recovery bypasses stale assets only for the recovering page', async () => {
    const sw = createPublishedSwHarness({ initialCacheEntries: {
        'https://example.test/index.html': { cached: 'old' },
        'https://example.test/app.js': { cached: 'script' }
    } });
    sw.context.setTimeout = () => 0;
    const run = (request, ids) => new Promise(resolve => sw.listeners.get('fetch')({ request, ...ids, respondWith: resolve }));
    const nav = await run({ url: 'https://example.test/?fc-startup-retry=1', mode: 'navigate', method: 'GET' },
        { resultingClientId: 'retry' });
    assert.equal(nav.fromNetwork, true);
    const script = { url: 'https://example.test/app.js', method: 'GET' };
    assert.equal((await run(script, { clientId: 'retry' })).fromNetwork, true);
    assert.equal((await run(script, { clientId: 'normal' })).cached, 'script');
});

test('published SW fetch serves cached index.html on navigation and cached versioned assets', async () => {
    const sw = createPublishedSwHarness({
        version: 'v5',
        initialCacheEntries: {
            'https://example.test/index.html': { cached: 'index' },
            'https://example.test/css/dashboard.css': { cached: 'dashboard-css' }
        }
    });

    const nav = sw.dispatchFetch({ url: 'https://example.test/admin/results', method: 'GET', mode: 'navigate' });
    assert.equal(nav.responded, true);
    assert.deepEqual(await nav.responsePromise, { cached: 'index' });

    const css = sw.dispatchFetch({ url: 'https://example.test/css/dashboard.css?v=nav-1', method: 'GET', mode: 'no-cors' });
    assert.equal(css.responded, true);
    assert.deepEqual(await css.responsePromise, { cached: 'dashboard-css' });

    const miss = sw.dispatchFetch({ url: 'https://example.test/loading/loading.mp4', method: 'GET', mode: 'cors' });
    assert.equal(miss.responded, true);
    const missResult = await miss.responsePromise;
    assert.equal(missResult.fromNetwork, true);
    assert.deepEqual(sw.fetchCalls, ['https://example.test/loading/loading.mp4']);
});

test('published SW push and notificationclick handle JSON, plain text, window focus/navigate, and openWindow', async () => {
    const navigated = [];
    const focused = [];
    const swWithWindow = createPublishedSwHarness({
        windowClients: [{
            url: 'https://example.test/student',
            async navigate(u) { navigated.push(u); },
            async focus() { focused.push(true); return this; }
        }]
    });

    await swWithWindow.dispatchPush(JSON.stringify({
        title: 'Новая оценка',
        body: 'Лаба 1 зачтена',
        url: '/student/results',
        tag: 'grade-1'
    }));
    assert.equal(swWithWindow.shownNotifications.length, 1);
    assert.equal(swWithWindow.shownNotifications[0].title, 'Новая оценка');
    assert.equal(swWithWindow.shownNotifications[0].options.icon, '/icon-192.png');
    assert.equal(swWithWindow.shownNotifications[0].options.badge, '/favicon.png');
    assert.equal(swWithWindow.shownNotifications[0].options.data.url, '/student/results');

    await swWithWindow.dispatchPush('Plain text push');
    assert.equal(swWithWindow.shownNotifications[1].title, 'FunAndChecks');
    assert.equal(swWithWindow.shownNotifications[1].options.body, 'Plain text push');

    const closed = await swWithWindow.dispatchNotificationClick({ url: '/student/results' });
    assert.equal(closed, true);
    assert.deepEqual(navigated, ['https://example.test/student/results']);
    assert.equal(focused.length, 1);
    assert.equal(swWithWindow.openedWindows.length, 0);

    const swNoWindow = createPublishedSwHarness({ windowClients: [] });
    await swNoWindow.dispatchNotificationClick({ url: 'https://evil.example/phish' });
    assert.deepEqual(swNoWindow.openedWindows, ['https://example.test/']);
});

test('dev SW does not register fetch handler and handles push + SKIP_WAITING', async () => {
    const listeners = new Map();
    const notifications = [];
    let skipped = 0;

    const self = {
        location: { origin: 'https://example.test' },
        registration: {
            async showNotification(title, options) { notifications.push({ title, options }); }
        },
        clients: { async claim() {}, async matchAll() { return []; }, async openWindow() {} },
        skipWaiting() { skipped++; },
        addEventListener(type, fn) { listeners.set(type, fn); }
    };

    vm.runInNewContext(devSwSource, { self, URL });
    assert.equal(listeners.has('fetch'), false);
    assert.equal(listeners.has('push'), true);
    assert.equal(listeners.has('notificationclick'), true);
    assert.equal(listeners.has('message'), true);

    listeners.get('message')({ data: { type: 'SKIP_WAITING' } });
    assert.equal(skipped, 1);

    let pending;
    listeners.get('push')({
        data: { text: () => JSON.stringify({ title: 'Dev', body: 'Hello', url: '/admin', tag: 't1' }) },
        waitUntil(p) { pending = p; }
    });
    await pending;
    assert.equal(notifications[0].title, 'Dev');
});

test('pwa.js handles SW update lifecycle and Web Push subscribe/unsubscribe', async () => {
    const swListeners = new Map();
    const regListeners = new Map();
    const postedMessages = [];
    let reloaded = 0;
    let unsubscribed = 0;
    let activeSubscription = null;
    let permission = 'default';

    const waitingWorker = {
        postMessage(msg) { postedMessages.push(msg); }
    };

    const registration = {
        waiting: null,
        installing: null,
        pushManager: {
            async getSubscription() { return activeSubscription; },
            async subscribe({ userVisibleOnly, applicationServerKey }) {
                assert.equal(userVisibleOnly, true);
                assert.ok(applicationServerKey instanceof Uint8Array);
                assert.equal(applicationServerKey.length, 3);
                activeSubscription = {
                    endpoint: 'https://push.example/sub/1',
                    toJSON() { return { endpoint: 'https://push.example/sub/1', keys: { p256dh: 'cDI1NmRo', auth: 'YXV0aA' } }; },
                    async unsubscribe() { unsubscribed++; activeSubscription = null; return true; }
                };
                return activeSubscription;
            }
        },
        addEventListener(type, fn) { regListeners.set(type, fn); },
        async update() {}
    };

    const windowObj = {
        location: { reload() { reloaded++; } },
        PushManager: function () {},
        Notification: null,
        addEventListener() {}
    };

    const navigatorObj = {
        serviceWorker: {
            controller: {},
            async register(url, opts) {
                assert.equal(url, '/service-worker.js');
                assert.equal(opts.updateViaCache, 'none');
                return registration;
            },
            addEventListener(type, fn) { swListeners.set(type, fn); }
        }
    };

    const NotificationObj = {
        get permission() { return permission; },
        async requestPermission() { permission = 'granted'; return permission; }
    };
    windowObj.Notification = NotificationObj;

    vm.runInNewContext(pwaJsSource, {
        window: windowObj,
        document: { readyState: 'complete' },
        navigator: navigatorObj,
        Notification: NotificationObj,
        Uint8Array,
        atob: (s) => Buffer.from(s, 'base64').toString('binary'),
        btoa: (s) => Buffer.from(s, 'binary').toString('base64')
    });

    const pwa = windowObj.fcPwa;
    const dotNetCalls = [];
    const init = await pwa.init({
        async invokeMethodAsync(name) { dotNetCalls.push(name); }
    });
    assert.equal(init.pushSupported, true);
    assert.equal(init.updateAvailable, false);

    // Simulate updatefound -> installed
    const installingListeners = new Map();
    registration.installing = {
        state: 'installing',
        addEventListener(type, fn) { installingListeners.set(type, fn); }
    };
    regListeners.get('updatefound')();
    registration.installing.state = 'installed';
    registration.waiting = waitingWorker;
    installingListeners.get('statechange')();
    assert.deepEqual(dotNetCalls, ['OnUpdateAvailable']);

    await pwa.applyUpdate();
    assert.equal(postedMessages.length, 1);
    assert.equal(postedMessages[0].type, 'SKIP_WAITING');
    swListeners.get('controllerchange')();
    assert.equal(reloaded, 1);

    // Subscribe push (AQID -> [1, 2, 3])
    const subRes = await pwa.subscribePush('AQID');
    assert.equal(subRes.ok, true);
    assert.equal(subRes.permission, 'granted');
    assert.deepEqual({ ...subRes.subscription }, {
        endpoint: 'https://push.example/sub/1',
        p256dh: 'cDI1NmRo',
        auth: 'YXV0aA'
    });

    const state = await pwa.getPushState();
    assert.equal(state.supported, true);
    assert.equal(state.subscription.endpoint, 'https://push.example/sub/1');

    const unsubRes = await pwa.unsubscribePush();
    assert.deepEqual({ ...unsubRes }, { ok: true, endpoint: 'https://push.example/sub/1' });
    assert.equal(unsubscribed, 1);

    // Denied permission case
    permission = 'denied';
    const deniedRes = await pwa.subscribePush('AQID');
    assert.equal(deniedRes.ok, false);
    assert.equal(deniedRes.permission, 'denied');
    assert.equal(deniedRes.subscription, null);
});

test('pwa.js checks for SW updates periodically and on tab visibility with throttling', async () => {
    const docListeners = new Map();
    const winListeners = new Map();
    const intervals = [];
    let now = 1_000_000;
    let updateCalls = 0;
    let visibilityState = 'visible';

    const registration = {
        waiting: null,
        installing: null,
        addEventListener() {},
        async update() { updateCalls++; }
    };

    const windowObj = {
        location: { reload() {} },
        addEventListener(type, fn) { winListeners.set(type, fn); }
    };

    const documentObj = {
        readyState: 'complete',
        get visibilityState() { return visibilityState; },
        addEventListener(type, fn) { docListeners.set(type, fn); }
    };

    const navigatorObj = {
        onLine: true,
        serviceWorker: {
            controller: {},
            async register() { return registration; },
            addEventListener() {}
        }
    };

    vm.runInNewContext(pwaJsSource, {
        window: windowObj,
        document: documentObj,
        navigator: navigatorObj,
        Date: { now: () => now },
        setInterval(fn, ms) { intervals.push({ fn, ms }); return 1; }
    });

    await windowObj.fcPwa.init(null);
    assert.equal(intervals.length, 1);
    assert.equal(intervals[0].ms, 15 * 60 * 1000);
    assert.equal(updateCalls, 0);

    // Immediate visibility return within throttle window (< 5 min) should not call update()
    now += 60 * 1000;
    docListeners.get('visibilitychange')();
    await Promise.resolve();
    assert.equal(updateCalls, 0);

    // After 6 minutes, returning to visible tab triggers reg.update()
    now += 6 * 60 * 1000;
    docListeners.get('visibilitychange')();
    await Promise.resolve();
    assert.equal(updateCalls, 1);

    // Periodic timer while tab is hidden should skip update()
    now += 15 * 60 * 1000;
    visibilityState = 'hidden';
    intervals[0].fn();
    await Promise.resolve();
    assert.equal(updateCalls, 1);

    // Periodic timer while visible triggers update()
    visibilityState = 'visible';
    intervals[0].fn();
    await Promise.resolve();
    assert.equal(updateCalls, 2);

    // Online event after throttle triggers update()
    now += 6 * 60 * 1000;
    winListeners.get('online')();
    await Promise.resolve();
    assert.equal(updateCalls, 3);
});

test('a stalled sibling tab cancels the waiter without sending an unlocked refresh', async () => {
    const window = {};
    const locks = {
        request(key, { signal }) {
            return new Promise((resolve, reject) => signal.addEventListener('abort', () => reject(signal.reason)));
        }
    };
    vm.runInNewContext(pwaJsSource, { window, navigator: { locks }, AbortController, clearTimeout,
        setTimeout: fn => setTimeout(fn, 0) });
    await assert.rejects(window.fcPwa.acquireRefresh(), { name: 'AbortError' });
});

test('two tabs serialize refresh and release the lock after completion', async () => {
    let tail = Promise.resolve();
    const locks = {
        request(key, options, task) {
            assert.equal(key, 'fc-token-refresh');
            tail = tail.then(task);
            return tail;
        }
    };
    function tab() {
        const window = {};
        vm.runInNewContext(pwaJsSource, { window, navigator: { locks }, AbortController, setTimeout, clearTimeout });
        return window.fcPwa;
    }
    const a = tab(), b = tab();
    assert.equal(await a.acquireRefresh(), true);
    let acquired = false;
    const second = b.acquireRefresh().then(() => { acquired = true; });
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(acquired, false);
    a.releaseRefresh();
    await second;
    b.releaseRefresh();
    await tail;
    assert.equal(acquired, true);
});
