(function () {
    let registration = null;
    let registrationPromise = null;
    let dotNetRef = null;
    let updateAvailable = false;
    let reloadOnControllerChange = false;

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

    function serializeSubscription(sub) {
        if (!sub) return null;
        const json = typeof sub.toJSON === 'function' ? sub.toJSON() : null;
        const p256dh = json?.keys?.p256dh || arrayBufferToBase64Url(sub.getKey?.('p256dh'));
        const auth = json?.keys?.auth || arrayBufferToBase64Url(sub.getKey?.('auth'));
        if (!sub.endpoint || !p256dh || !auth) return null;
        return { endpoint: sub.endpoint, p256dh, auth };
    }

    function notifyUpdateAvailable() {
        updateAvailable = true;
        if (dotNetRef && typeof dotNetRef.invokeMethodAsync === 'function') {
            dotNetRef.invokeMethodAsync('OnUpdateAvailable').catch(() => { });
        }
    }

    function trackRegistration(reg) {
        if (!reg) return;
        registration = reg;

        if (reg.waiting && navigator.serviceWorker?.controller) {
            notifyUpdateAvailable();
        }

        if (typeof reg.addEventListener === 'function') {
            reg.addEventListener('updatefound', () => {
                const installing = reg.installing;
                if (!installing || typeof installing.addEventListener !== 'function') return;
                installing.addEventListener('statechange', () => {
                    if (installing.state === 'installed' && navigator.serviceWorker?.controller) {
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

    window.fcPwa = {
        async init(ref) {
            dotNetRef = ref || null;
            const reg = await ensureRegistration();
            if (reg?.waiting && navigator.serviceWorker?.controller) {
                updateAvailable = true;
            }
            return {
                updateAvailable,
                pushSupported: isPushSupported()
            };
        },

        async applyUpdate() {
            const reg = await ensureRegistration();
            if (reg?.waiting) {
                reloadOnControllerChange = true;
                reg.waiting.postMessage({ type: 'SKIP_WAITING' });
                return true;
            }
            if (typeof window !== 'undefined' && window.location) {
                window.location.reload();
            }
            return false;
        },

        async checkForUpdate() {
            const reg = await ensureRegistration();
            if (reg && typeof reg.update === 'function') {
                await reg.update();
            }
        },

        async getPushState() {
            if (!isPushSupported()) {
                return { supported: false, permission: 'unsupported', subscription: null };
            }
            const reg = await ensureRegistration();
            if (!reg || !reg.pushManager) {
                return { supported: false, permission: Notification.permission, subscription: null };
            }
            try {
                const sub = await reg.pushManager.getSubscription();
                return {
                    supported: true,
                    permission: Notification.permission,
                    subscription: serializeSubscription(sub)
                };
            } catch {
                return { supported: true, permission: Notification.permission, subscription: null };
            }
        },

        async subscribePush(vapidPublicKey) {
            if (!isPushSupported()) {
                return { ok: false, permission: 'unsupported', subscription: null };
            }
            const reg = await ensureRegistration();
            if (!reg || !reg.pushManager) {
                return { ok: false, permission: Notification.permission, subscription: null };
            }

            let permission = Notification.permission;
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

        _helpers: {
            urlBase64ToUint8Array,
            arrayBufferToBase64Url,
            serializeSubscription
        }
    };
})();
