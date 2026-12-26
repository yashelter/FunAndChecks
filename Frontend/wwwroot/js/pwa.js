(function () {
    let registration = null;
    let registrationPromise = null;
    let dotNetRef = null;
    let updateAvailable = false;
    let reloadOnControllerChange = false;
    let updatePollingStarted = false;
    let lastUpdateCheckAt = 0;
    let resumeNextId = 1;
    const resumeWatchers = new Map();
    const UPDATE_CHECK_INTERVAL_MS = 15 * 60 * 1000;
    const UPDATE_CHECK_MIN_GAP_MS = 5 * 60 * 1000;

    function isPushSupported() {
        return typeof navigator !== 'undefined' &&
            'serviceWorker' in navigator &&
            typeof window !== 'undefined' &&
            ('PushManager' in window || typeof PushManager !== 'undefined') &&
            ('Notification' in window || typeof Notification !== 'undefined');
    }

    function urlBase64ToUint8Array(base64String) {
        const normalized = String(base64String || '').trim();
        const padding = '='.repeat((4 - (normalized.length % 4)) % 4);
        const base64 = (normalized + padding).replace(/-/g, '+').replace(/_/g, '/');
        const rawData = atob(base64);
        const outputArray = new Uint8Array(rawData.length);
        for (let i = 0; i < rawData.length; i++) {
            outputArray[i] = rawData.charCodeAt(i);
        }
        return outputArray;
    }

    function arrayBufferToBase64Url(buffer) {
        if (!buffer) return '';
        const bytes = new Uint8Array(buffer);
        let binary = '';
        for (let i = 0; i < bytes.byteLength; i++) {
            binary += String.fromCharCode(bytes[i]);
        }
        return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
    }

    function getNotificationPermission() {
        try {
            return (typeof Notification !== 'undefined' && Notification && Notification.permission)
                ? Notification.permission
                : 'unsupported';
        } catch (e) {
            return 'unsupported';
        }
    }

    function serializeSubscription(sub) {
        if (!sub) return null;
        const json = typeof sub.toJSON === 'function' ? sub.toJSON() : null;
        const p256dh = (json && json.keys && json.keys.p256dh) || arrayBufferToBase64Url(typeof sub.getKey === 'function' ? sub.getKey('p256dh') : null);
        const auth = (json && json.keys && json.keys.auth) || arrayBufferToBase64Url(typeof sub.getKey === 'function' ? sub.getKey('auth') : null);
        if (!sub.endpoint || !p256dh || !auth) return null;
        return { endpoint: sub.endpoint, p256dh, auth };
    }

    function notifyUpdateAvailable() {
        updateAvailable = true;
        if (dotNetRef && typeof dotNetRef.invokeMethodAsync === 'function') {
            dotNetRef.invokeMethodAsync('OnUpdateAvailable').catch(() => { });
        }
    }

    async function maybeCheckForUpdate(force) {
        if (updateAvailable) return false;
        if (!force && typeof document !== 'undefined' && document.visibilityState === 'hidden') return false;
        if (typeof navigator !== 'undefined' && navigator.onLine === false) return false;
        const now = Date.now();
        if (!force && lastUpdateCheckAt && (now - lastUpdateCheckAt) < UPDATE_CHECK_MIN_GAP_MS) return false;
        const reg = await ensureRegistration();
        if (!reg || typeof reg.update !== 'function') return false;
        lastUpdateCheckAt = now;
        try {
            await reg.update();
            return true;
        } catch (e) {
            return false;
        }
    }

    function startPeriodicUpdateChecks() {
        if (updatePollingStarted) return;
        updatePollingStarted = true;
        if (!lastUpdateCheckAt) lastUpdateCheckAt = Date.now();

        if (typeof setInterval === 'function') {
            setInterval(() => { maybeCheckForUpdate(false); }, UPDATE_CHECK_INTERVAL_MS);
        }
        if (typeof document !== 'undefined' && typeof document.addEventListener === 'function') {
            document.addEventListener('visibilitychange', () => {
                if (document.visibilityState === 'visible') {
                    maybeCheckForUpdate(false);
                }
            });
        }
        if (typeof window !== 'undefined' && typeof window.addEventListener === 'function') {
            window.addEventListener('online', () => { maybeCheckForUpdate(false); });
        }
    }

    function trackRegistration(reg) {
        if (!reg) return;
        registration = reg;
        lastUpdateCheckAt = Date.now();
        startPeriodicUpdateChecks();

        if (reg.waiting && navigator.serviceWorker && navigator.serviceWorker.controller) {
            notifyUpdateAvailable();
        }

        if (typeof reg.addEventListener === 'function') {
            reg.addEventListener('updatefound', () => {
                const installing = reg.installing;
                if (!installing || typeof installing.addEventListener !== 'function') return;
                installing.addEventListener('statechange', () => {
                    if (installing.state === 'installed' && navigator.serviceWorker && navigator.serviceWorker.controller) {
                        notifyUpdateAvailable();
                    }
                });
            });
        }
    }

    async function ensureRegistration() {
        if (registration) return registration;
        if (typeof navigator === 'undefined' || !('serviceWorker' in navigator)) return null;
        if (!registrationPromise) {
            registrationPromise = navigator.serviceWorker
                .register('/service-worker.js', { updateViaCache: 'none' })
                .then((reg) => {
                    trackRegistration(reg);
                    return reg;
                })
                .catch(() => null);
        }
        return registrationPromise;
    }

    if (typeof navigator !== 'undefined' && 'serviceWorker' in navigator) {
        navigator.serviceWorker.addEventListener('controllerchange', () => {
            if (!reloadOnControllerChange) return;
            reloadOnControllerChange = false;
            window.location.reload();
        });

        if (typeof window !== 'undefined') {
            if (document.readyState === 'complete') {
                ensureRegistration();
            } else {
                window.addEventListener('load', () => { ensureRegistration(); }, { once: true });
            }
        }
    }

    let releaseRefresh;
    const REFRESH_LOCK_TIMEOUT_MS = 15000;
    window.fcPwa = {
        acquireRefresh() {
            if (!navigator.locks) return false;
            return new Promise((resolve, reject) => {
                const controller = new AbortController();
                const timer = setTimeout(() => controller.abort(), REFRESH_LOCK_TIMEOUT_MS);
                navigator.locks.request('fc-token-refresh', { signal: controller.signal }, () => new Promise(unlock => {
                    clearTimeout(timer);
                    releaseRefresh = unlock;
                    resolve(true);
                })).catch(error => {
                    clearTimeout(timer);
                    reject(error);
                });
            });
        },
        releaseRefresh() {
            releaseRefresh?.();
            releaseRefresh = null;
        },
        async init(ref) {
            dotNetRef = ref || null;
            const reg = await ensureRegistration();
            if (reg && reg.waiting && navigator.serviceWorker && navigator.serviceWorker.controller) {
                updateAvailable = true;
            }
            return {
                updateAvailable,
                pushSupported: isPushSupported()
            };
        },

        async applyUpdate(recoverStartup = false) {
            const reg = await ensureRegistration();
            if (reg && reg.waiting) {
                reloadOnControllerChange = true;
                reg.waiting.postMessage({ type: 'SKIP_WAITING' });
                return true;
            }
            if (recoverStartup && navigator.serviceWorker?.controller) {
                const retry = new URL(window.location.href);
                retry.searchParams.set('fc-startup-retry', '1');
                window.location.replace(retry);
            } else if (typeof window !== 'undefined' && window.location) {
                window.location.reload();
            }
            return false;
        },

        async checkForUpdate() {
            await maybeCheckForUpdate(true);
        },

        async getPushState() {
            if (!isPushSupported()) {
                return { supported: false, permission: 'unsupported', subscription: null };
            }
            const reg = await ensureRegistration();
            const perm = getNotificationPermission();
            if (!reg || !reg.pushManager) {
                return { supported: false, permission: perm, subscription: null };
            }
            try {
                const sub = await reg.pushManager.getSubscription();
                return {
                    supported: true,
                    permission: perm,
                    subscription: serializeSubscription(sub)
                };
            } catch (e) {
                return { supported: true, permission: perm, subscription: null };
            }
        },

        async subscribePush(vapidPublicKey) {
            if (!isPushSupported()) {
                return { ok: false, permission: 'unsupported', subscription: null };
            }
            const reg = await ensureRegistration();
            if (!reg || !reg.pushManager) {
                return { ok: false, permission: getNotificationPermission(), subscription: null };
            }

            let permission = getNotificationPermission();
            if (permission === 'default') {
                permission = await Notification.requestPermission();
            }
            if (permission !== 'granted') {
                return { ok: false, permission, subscription: null };
            }

            let sub = await reg.pushManager.getSubscription();
            if (!sub) {
                const applicationServerKey = urlBase64ToUint8Array(vapidPublicKey);
                sub = await reg.pushManager.subscribe({
                    userVisibleOnly: true,
                    applicationServerKey
                });
            }

            return {
                ok: true,
                permission,
                subscription: serializeSubscription(sub)
            };
        },

        async unsubscribePush() {
            if (!isPushSupported()) {
                return { ok: true, endpoint: null };
            }
            const reg = await ensureRegistration();
            if (!reg || !reg.pushManager) {
                return { ok: true, endpoint: null };
            }
            const sub = await reg.pushManager.getSubscription();
            if (!sub) {
                return { ok: true, endpoint: null };
            }
            const endpoint = sub.endpoint || null;
            await sub.unsubscribe();
            return { ok: true, endpoint };
        },

        watchResume(ref) {
            if (!ref || typeof ref.invokeMethodAsync !== 'function' || typeof window === 'undefined' || typeof document === 'undefined') {
                return 0;
            }
            const id = resumeNextId++;
            let hiddenAt = document.visibilityState === 'hidden' ? Date.now() : 0;
            const notify = () => {
                ref.invokeMethodAsync('OnAppResumedAsync').catch(() => { });
            };
            const onVisibility = () => {
                if (document.visibilityState === 'hidden') {
                    hiddenAt = Date.now();
                } else if (document.visibilityState === 'visible') {
                    const awayMs = hiddenAt ? (Date.now() - hiddenAt) : 0;
                    hiddenAt = 0;
                    if (awayMs >= 3000) notify();
                }
            };
            const onOnline = () => notify();
            document.addEventListener('visibilitychange', onVisibility);
            window.addEventListener('online', onOnline);
            resumeWatchers.set(id, { onVisibility, onOnline });
            return id;
        },

        unwatchResume(id) {
            const entry = resumeWatchers.get(id);
            if (!entry) return;
            resumeWatchers.delete(id);
            if (typeof document !== 'undefined') document.removeEventListener('visibilitychange', entry.onVisibility);
            if (typeof window !== 'undefined') window.removeEventListener('online', entry.onOnline);
        },

        _helpers: {
            urlBase64ToUint8Array,
            arrayBufferToBase64Url,
            serializeSubscription
        }
    };
})();
