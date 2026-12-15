// Appearance preferences only. This file never reads or changes authentication tokens.
window.dashboardAppearance = {
    load() {
        let theme = null, density = null, accent = null, disabledSeasons = [];
        try { theme = localStorage.getItem('fc-theme'); density = localStorage.getItem('fc-density'); } catch { }
        // Сезонные темы включены по умолчанию; храним только те, что пользователь выключил.
        try {
            const stored = localStorage.getItem('fc-seasons-off');
            if (stored !== null) {
                const parsed = JSON.parse(stored);
                if (Array.isArray(parsed)) disabledSeasons = parsed.filter(id => typeof id === 'string');
            } else if (localStorage.getItem('fc-halloween') === 'off') {
                disabledSeasons = ['halloween']; // старый отдельный переключатель хэллоуина
            }
        } catch { }
        try {
            const cookie = document.cookie.split(';').map(s => s.trim()).find(s => s.startsWith('fc-accent='));
            const candidate = decodeURIComponent(cookie?.slice('fc-accent='.length) || '');
            if (/^#[0-9a-f]{6}$/i.test(candidate)) accent = candidate;
        } catch { }
        let effectsOff = false;
        try { effectsOff = localStorage.getItem('fc-fx') === 'off'; } catch { }
        let mobileAdminWorkspace = false;
        try { mobileAdminWorkspace = localStorage.getItem('fc-mobile-admin') === 'on'; } catch { }
        return { isDarkMode: theme !== 'light', isCompact: density === 'compact', accent, disabledSeasons, effectsOff, mobileAdminWorkspace };
    },
    isMobileViewport() {
        try { return typeof window !== 'undefined' && typeof window.matchMedia === 'function' && window.matchMedia('(max-width: 959.98px)').matches; }
        catch { return false; }
    },
    watchMobileViewport(dotNetRef) {
        try {
            if (typeof window === 'undefined' || typeof window.matchMedia !== 'function') return null;
            const mq = window.matchMedia('(max-width: 959.98px)');
            const handler = (e) => { try { dotNetRef.invokeMethodAsync('OnMobileViewportChanged', !!e.matches); } catch { } };
            if (typeof mq.addEventListener === 'function') mq.addEventListener('change', handler);
            else if (typeof mq.addListener === 'function') mq.addListener(handler);
            this._mobileMq = { mq, handler };
            return !!mq.matches;
        } catch { return false; }
    },
    unwatchMobileViewport() {
        try {
            if (!this._mobileMq) return;
            const { mq, handler } = this._mobileMq;
            if (typeof mq.removeEventListener === 'function') mq.removeEventListener('change', handler);
            else if (typeof mq.removeListener === 'function') mq.removeListener(handler);
            this._mobileMq = null;
        } catch { }
    },
    // Оформление активных достижений — отдельная таблица стилей; выключатель просто отключает её.
    setEffects(off) {
        document.documentElement.toggleAttribute('data-fx-off', !!off);
        const sheet = document.getElementById('fc-fx');
        if (sheet) sheet.disabled = !!off;
    },
    // После правки достижения: забрать свежую таблицу стилей без перезагрузки страницы.
    reloadEffects() {
        const sheet = document.getElementById('fc-fx');
        if (sheet) sheet.href = '/api/achievements/effects.css?t=' + Date.now();
    },
    apply(isDark, compact, accent, visibleAccent, foreground, disabledSeasons, save, effectsOff, mobileAdminWorkspace) {
        this.setEffects(effectsOff);
        document.documentElement.dataset.theme = isDark ? 'dark' : 'light';
        document.documentElement.dataset.density = compact ? 'compact' : 'comfortable';
        document.documentElement.style.setProperty('--fc-accent', visibleAccent);
        document.documentElement.style.setProperty('--fc-accent-text', foreground);
        document.documentElement.style.colorScheme = isDark ? 'dark' : 'light';
        if (save) {
            try {
                localStorage.setItem('fc-theme', isDark ? 'dark' : 'light');
                localStorage.setItem('fc-density', compact ? 'compact' : 'comfortable');
                localStorage.setItem('fc-seasons-off', JSON.stringify(Array.isArray(disabledSeasons) ? disabledSeasons : []));
                localStorage.setItem('fc-fx', effectsOff ? 'off' : 'on');
                if (typeof mobileAdminWorkspace === 'boolean') {
                    localStorage.setItem('fc-mobile-admin', mobileAdminWorkspace ? 'on' : 'off');
                }
            } catch { }
            if (/^#[0-9a-f]{6}$/i.test(accent)) {
                document.cookie = `fc-accent=${encodeURIComponent(accent)}; Max-Age=31536000; Path=/; SameSite=Lax${location.protocol === 'https:' ? '; Secure' : ''}`;
            }
        }
    }
};
