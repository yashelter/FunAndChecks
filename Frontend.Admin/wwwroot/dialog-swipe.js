// Smooth GPU-accelerated horizontal swipe navigation for StudentInteractionDialog tabs.
// Runs purely on the client thread with rAF throttling and cubic-bezier snap transitions
// so gestures never jitter or wait for Blazor roundtrips.

const controllers = new WeakMap();

export function attach(viewport, track, tabsBar, dotNetRef, tabCount, initialIndex) {
    detach(viewport);
    if (!viewport || !track) return;

    const state = {
        index: clampIndex(initialIndex, tabCount),
        tabCount: Math.max(1, tabCount || 1),
        startX: 0,
        startY: 0,
        lastX: 0,
        dragging: false,
        axisLocked: null, // 'x' | 'y' | null
        rafId: 0,
        pendingPct: null,
        samples: [] // recent { x, t } samples for crisp flick velocity
    };

    const isReducedMotion = () =>
        window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;

    function clampIndex(idx, count) {
        return Math.max(0, Math.min(Math.max(0, (count || 1) - 1), idx || 0));
    }

    function applyTransform(pct) {
        track.style.transform = `translate3d(${pct}%, 0, 0)`;
    }

    function scheduleTransform(pct) {
        state.pendingPct = pct;
        if (state.rafId) return;
        state.rafId = requestAnimationFrame(() => {
            state.rafId = 0;
            if (state.pendingPct !== null) {
                applyTransform(state.pendingPct);
            }
        });
    }

    function centerTabButton(index) {
        if (!tabsBar) return;
        const buttons = tabsBar.querySelectorAll('.fc-it-tab-btn');
        const active = buttons[index];
        if (!active) return;
        const targetLeft = active.offsetLeft - (tabsBar.clientWidth / 2) + (active.clientWidth / 2);
        tabsBar.scrollTo({
            left: Math.max(0, targetLeft),
            behavior: isReducedMotion() ? 'auto' : 'smooth'
        });
    }

    function setIndex(index, animate = true) {
        const next = clampIndex(index, state.tabCount);
        state.index = next;
        if (state.rafId) {
            cancelAnimationFrame(state.rafId);
            state.rafId = 0;
        }
        state.pendingPct = null;
        if (!animate || isReducedMotion()) {
            track.classList.add('is-dragging');
            applyTransform(-next * 100);
            // Force reflow so subsequent animated transitions start cleanly
            void track.offsetWidth;
            track.classList.remove('is-dragging');
        } else {
            track.classList.remove('is-dragging');
            applyTransform(-next * 100);
        }
        centerTabButton(next);
    }

    function canStartSwipe(target) {
        if (!target || !target.closest) return false;
        if (target.closest('[data-no-swipe="true"]')) return false;
        const interactive = target.closest('input, textarea, select, button, a, .mud-popover, .mud-select');
        if (interactive) return false;
        return true;
    }

    function recordSample(x) {
        const now = performance.now();
        state.samples.push({ x, t: now });
        // Keep only the last 120ms of samples for responsive flick detection
        while (state.samples.length > 2 && now - state.samples[0].t > 120) {
            state.samples.shift();
        }
    }

    function recentVelocity() {
        if (state.samples.length < 2) return 0;
        const first = state.samples[0];
        const last = state.samples[state.samples.length - 1];
        const dt = last.t - first.t;
        if (dt <= 0) return 0;
        return (last.x - first.x) / dt; // px/ms
    }

    function onStart(x, y, target) {
        if (!canStartSwipe(target)) return;
        state.startX = x;
        state.startY = y;
        state.lastX = x;
        state.dragging = true;
        state.axisLocked = null;
        state.samples = [{ x, t: performance.now() }];
    }

    function onMove(x, y, cancelableEvent) {
        if (!state.dragging || state.axisLocked === 'y') return;
        const dx = x - state.startX;
        const dy = y - state.startY;

        if (!state.axisLocked) {
            if (Math.abs(dx) < 8 && Math.abs(dy) < 8) return;
            // Require clear horizontal intent so vertical list scrolling never switches tabs
            if (Math.abs(dx) > Math.abs(dy) * 1.25) {
                state.axisLocked = 'x';
                track.classList.add('is-dragging');
            } else {
                state.axisLocked = 'y';
                state.dragging = false;
                return;
            }
        }

        if (state.axisLocked === 'x') {
            if (cancelableEvent && cancelableEvent.cancelable) {
                cancelableEvent.preventDefault();
            }
            state.lastX = x;
            recordSample(x);

            const atEdge = (state.index === 0 && dx > 0) || (state.index === state.tabCount - 1 && dx < 0);
            // Smooth rubber-band damping past the first or last tab
            const effectiveDx = atEdge ? dx * 0.28 : dx;
            const width = viewport.clientWidth || 1;
            const pct = (-state.index * 100) + ((effectiveDx / width) * 100);
            scheduleTransform(pct);
        }
    }

    function onEnd() {
        if (!state.dragging) return;
        state.dragging = false;

        if (state.rafId) {
            cancelAnimationFrame(state.rafId);
            state.rafId = 0;
        }
        state.pendingPct = null;
        track.classList.remove('is-dragging');

        if (state.axisLocked !== 'x') return;
        state.axisLocked = null;

        const dx = state.lastX - state.startX;
        const velocity = recentVelocity(); // px/ms (negative = swiping left -> next tab)
        const width = viewport.clientWidth || 320;
        const distanceThreshold = Math.min(72, width * 0.2);

        let next = state.index;
        if ((dx < -distanceThreshold || (dx < -22 && velocity < -0.35)) && state.index < state.tabCount - 1) {
            next++;
        } else if ((dx > distanceThreshold || (dx > 22 && velocity > 0.35)) && state.index > 0) {
            next--;
        }

        const changed = next !== state.index;
        // Snap immediately on the compositor thread before Blazor re-renders
        setIndex(next, true);

        if (changed && dotNetRef) {
            dotNetRef.invokeMethodAsync('OnSwipeTabChangedAsync', next).catch(() => { });
        }
    }

    const onTouchStart = (e) => {
        if (e.touches.length !== 1) return;
        onStart(e.touches[0].clientX, e.touches[0].clientY, e.target);
    };
    const onTouchMove = (e) => {
        if (e.touches.length !== 1) return;
        onMove(e.touches[0].clientX, e.touches[0].clientY, e);
    };
    const onTouchEnd = () => onEnd();
    const onTouchCancel = () => onEnd();

    // Pointer/mouse support on desktop browsers as well
    const onMouseDown = (e) => {
        if (e.button !== 0) return;
        onStart(e.clientX, e.clientY, e.target);
    };
    const onMouseMove = (e) => onMove(e.clientX, e.clientY, null);
    const onMouseUp = () => onEnd();

    viewport.addEventListener('touchstart', onTouchStart, { passive: true });
    viewport.addEventListener('touchmove', onTouchMove, { passive: false });
    viewport.addEventListener('touchend', onTouchEnd, { passive: true });
    viewport.addEventListener('touchcancel', onTouchCancel, { passive: true });
    viewport.addEventListener('mousedown', onMouseDown);
    window.addEventListener('mousemove', onMouseMove);
    window.addEventListener('mouseup', onMouseUp);

    // Ensure initial position is rendered without jump
    setIndex(state.index, false);

    controllers.set(viewport, {
        setIndex,
        setTabCount(count) {
            state.tabCount = Math.max(1, count || 1);
            if (state.index >= state.tabCount) {
                setIndex(state.tabCount - 1, false);
            }
        },
        dispose() {
            if (state.rafId) cancelAnimationFrame(state.rafId);
            viewport.removeEventListener('touchstart', onTouchStart);
            viewport.removeEventListener('touchmove', onTouchMove);
            viewport.removeEventListener('touchend', onTouchEnd);
            viewport.removeEventListener('touchcancel', onTouchCancel);
            viewport.removeEventListener('mousedown', onMouseDown);
            window.removeEventListener('mousemove', onMouseMove);
            window.removeEventListener('mouseup', onMouseUp);
        }
    });
}

export function setIndex(viewport, index, animate = true) {
    const ctrl = controllers.get(viewport);
    if (ctrl) ctrl.setIndex(index, animate);
}

export function setTabCount(viewport, count) {
    const ctrl = controllers.get(viewport);
    if (ctrl) ctrl.setTabCount(count);
}

export function detach(viewport) {
    if (!viewport) return;
    const ctrl = controllers.get(viewport);
    if (ctrl) {
        ctrl.dispose();
        controllers.delete(viewport);
    }
}
