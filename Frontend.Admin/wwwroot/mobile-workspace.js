// Жесты альтернативного мобильного режима преподавателя:
// 1) отслеживание visualViewport (--fc-vvh) для корректной работы клавиатуры iOS/Android;
// 2) горизонтальный свайп между панелями с защитой системного края (24px), снэкбаров и таблиц;
// 3) «кисть» массовой отметки задач (зажатие ✓/↺ или удержание плитки + ведение пальцем).

const swipeStates = new WeakMap();
const brushStates = new WeakMap();
const backStates = new WeakMap();
let brushActive = false;

function hasHorizontalScroller(target, stopAt, dx) {
    let el = target;
    while (el && el !== stopAt && el !== document.body) {
        if (el.scrollWidth > el.clientWidth + 2) {
            const style = getComputedStyle(el);
            if (style.overflowX === 'auto' || style.overflowX === 'scroll') {
                const max = el.scrollWidth - el.clientWidth;
                if (dx < 0 && el.scrollLeft < max - 1) return true;
                if (dx > 0 && el.scrollLeft > 1) return true;
            }
        }
        el = el.parentElement;
    }
    return false;
}

export function init(rootEl, viewportEl, trackEl, dotNetRef, activeIndex, paneCount, backDepth) {
    dispose(rootEl, viewportEl);
    attachVisualViewport(rootEl);
    attachSwipe(viewportEl, trackEl, dotNetRef, activeIndex, paneCount);
    attachBrush(rootEl, dotNetRef);
    attachHardwareBack(rootEl, dotNetRef, Number(backDepth) || 0);
}

export function sync(viewportEl, trackEl, activeIndex, paneCount, backDepth) {
    const st = swipeStates.get(viewportEl);
    if (st) {
        st.index = activeIndex;
        st.count = paneCount;
        if (!st.lockedH && trackEl) {
            trackEl.classList.remove('dragging');
            trackEl.style.transform = activeIndex === 0 ? 'none' : `translate3d(${-activeIndex * 100}%, 0, 0)`;
        }
    }
    const rootEl = viewportEl && viewportEl.closest ? viewportEl.closest('.fc-m-workspace') : null;
    const bs = rootEl && backStates.get(rootEl);
    if (bs) {
        bs.syncDepth(Number(backDepth) || 0);
    }
}

function baseUrlWithoutHash() {
    return window.location.pathname + window.location.search;
}

function attachHardwareBack(rootEl, dotNetRef, initialDepth) {
    if (!rootEl || typeof window === 'undefined' || !window.history) return;

    // Android Chrome / PWA History Manipulation Intervention:
    // history.pushState работает для перехвата аппаратной кнопки «Назад», только если запись
    // создана во время реального жеста пользователя (userActivation) и имеет отличающийся #hash.
    const state = {
        backDepth: initialDepth,
        pushedDepth: -1, // -1 = нет ни одной #fc-m записи; 0 = стоит страж выхода (#fc-m-0); N >= 1 = глубина стека
        handlingPop: false,
    };

    const pushLevel = level => {
        try {
            window.history.pushState({ fcMobileDepth: level }, '', `${baseUrlWithoutHash()}#fc-m-${level}`);
            state.pushedDepth = level;
        } catch { }
    };

    const ensureArmed = () => {
        if (state.handlingPop) return;
        const cur = window.history.state && typeof window.history.state.fcMobileDepth === 'number'
            ? window.history.state.fcMobileDepth
            : -1;
        state.pushedDepth = cur;
        // Минимум уровень 0 (#fc-m-0) как страж первого нажатия «Назад» при пустом пуле.
        const target = Math.max(0, state.backDepth);
        if (state.pushedDepth < target) {
            for (let d = Math.max(0, state.pushedDepth + 1); d <= target; d++) {
                pushLevel(d);
            }
        }
    };

    state.syncDepth = nextDepth => {
        state.backDepth = Math.max(0, nextDepth);
        if (state.handlingPop) return;
        // Если пользователь недавно взаимодействовал (в Chrome transient activation длится 5 с),
        // сразу допушиваем реальные #fc-m-* записи до текущей глубины стека.
        const active = !navigator.userActivation || navigator.userActivation.isActive;
        if (active) ensureArmed();
    };

    const onUserGesture = () => {
        ensureArmed();
    };

    const onPopState = e => {
        const curLevel = e.state && typeof e.state.fcMobileDepth === 'number'
            ? e.state.fcMobileDepth
            : -1;
        state.pushedDepth = curLevel;

        if (state.backDepth > 0) {
            state.handlingPop = true;
            state.backDepth = Math.max(0, state.backDepth - 1);
            try { dotNetRef.invokeMethodAsync('OnHardwareBack'); } catch { }
            setTimeout(() => { state.handlingPop = false; }, 120);
            return;
        }

        // Пул переключений пуст: если только что откатили страж #fc-m-0 -> базовый URL (curLevel === -1),
        // показываем подсказку и НЕ пушим страж заново — следующее «Назад» естественно свернёт PWA!
        if (curLevel === -1) {
            try { dotNetRef.invokeMethodAsync('OnHardwareBackExitHint'); } catch { }
        }
    };

    window.addEventListener('pointerdown', onUserGesture, { passive: true, capture: true });
    window.addEventListener('popstate', onPopState);
    state.cleanup = () => {
        window.removeEventListener('pointerdown', onUserGesture, { capture: true });
        window.removeEventListener('popstate', onPopState);
    };
    backStates.set(rootEl, state);
}

function attachVisualViewport(rootEl) {
    const vv = window.visualViewport;
    if (!vv) return;
    const update = () => {
        document.documentElement.style.setProperty('--fc-vvh', `${Math.round(vv.height)}px`);
    };
    update();
    vv.addEventListener('resize', update);
    rootEl.__fcVvCleanup = () => {
        vv.removeEventListener('resize', update);
        document.documentElement.style.removeProperty('--fc-vvh');
    };
}

function attachSwipe(viewportEl, trackEl, dotNetRef, activeIndex, paneCount) {
    if (!viewportEl || !trackEl) return;
    const st = {
        index: activeIndex,
        count: paneCount,
        startX: 0,
        startY: 0,
        startTime: 0,
        dx: 0,
        tracking: false,
        lockedH: false,
        rejected: false,
        touchId: null,
        pointerId: null,
        startTarget: null,
    };

    const ignoreTarget = target =>
        !target || !target.closest || !!target.closest(
            'input, textarea, select, [data-no-swipe], [data-brush-trigger], .mud-snackbar, .mud-dialog, .mud-drawer, .mud-popover'
        );

    const begin = (x, y, target) => {
        if (brushActive) return false;
        // 14px у краёв экрана оставляем системному жесту «Назад».
        if (x < 14 || x > window.innerWidth - 14) return false;
        if (ignoreTarget(target)) return false;
        st.startX = x;
        st.startY = y;
        st.startTime = Date.now();
        st.dx = 0;
        st.tracking = true;
        st.lockedH = false;
        st.rejected = false;
        st.startTarget = target;
        return true;
    };

    const move = (x, y, e) => {
        if (brushActive) {
            st.tracking = false;
            st.lockedH = false;
            trackEl.classList.remove('dragging');
            return;
        }
        if (!st.tracking || st.rejected) return;
        st.dx = x - st.startX;
        const dy = y - st.startY;

        if (!st.lockedH) {
            if (Math.abs(dy) > 10 && Math.abs(dy) > Math.abs(st.dx)) {
                st.rejected = true;
                return;
            }
            if (Math.abs(st.dx) > 8 && Math.abs(st.dx) > Math.abs(dy) * 1.1) {
                if (hasHorizontalScroller(st.startTarget, viewportEl, st.dx)) {
                    st.rejected = true;
                    return;
                }
                st.lockedH = true;
                trackEl.classList.add('dragging');
            }
        }

        if (st.lockedH) {
            if (e && e.cancelable) e.preventDefault();
            let effDx = st.dx;
            if ((st.index === 0 && st.dx > 0) || (st.index >= st.count - 1 && st.dx < 0)) {
                effDx = st.dx * 0.28;
            }
            const w = viewportEl.clientWidth || 390;
            const pct = (-st.index * 100) + (effDx / w) * 100;
            trackEl.style.transform = `translate3d(${pct}%, 0, 0)`;
        }
    };

    const finish = () => {
        if (!st.tracking) return;
        st.tracking = false;
        st.touchId = null;
        if (st.lockedH) {
            st.lockedH = false;
            trackEl.classList.remove('dragging');
            const w = viewportEl.clientWidth || 390;
            const elapsed = Date.now() - st.startTime;
            const isFastFlick = elapsed < 260 && Math.abs(st.dx) > 32;
            const threshold = isFastFlick ? 32 : w * 0.17;
            let next = st.index;
            if (st.dx < -threshold && st.index < st.count - 1) next = st.index + 1;
            else if (st.dx > threshold && st.index > 0) next = st.index - 1;
            trackEl.style.transform = next === 0 ? 'none' : `translate3d(${-next * 100}%, 0, 0)`;
            if (next !== st.index) {
                st.index = next;
                try { dotNetRef.invokeMethodAsync('OnSwipeToIndex', next); } catch { }
            }
        }
    };

    // Нативные Touch Events для Android Chrome / iOS Safari (touchmove с passive:false реально блокирует скролл).
    const onTouchStart = e => {
        if (e.touches.length !== 1) return;
        const t = e.touches[0];
        if (begin(t.clientX, t.clientY, e.target)) st.touchId = t.identifier;
    };
    const onTouchMove = e => {
        if (!st.tracking || st.touchId === null || st.axis === 'y') return;
        for (let i = 0; i < e.touches.length; i++) {
            if (e.touches[i].identifier === st.touchId) {
                move(e.touches[i].clientX, e.touches[i].clientY, e);
                break;
            }
        }
    };
    const onTouchEnd = () => finish();

    // Pointer Events только для мыши (тестирование на десктопе / DevTools).
    const onMouseDown = e => {
        if (e.pointerType !== 'mouse' || e.button !== 0) return;
        if (begin(e.clientX, e.clientY, e.target)) {
            st.pointerId = e.pointerId;
        }
    };
    const onMouseMove = e => {
        if (e.pointerType !== 'mouse' || e.pointerId !== st.pointerId) return;
        move(e.clientX, e.clientY, e);
    };
    const onMouseUp = e => {
        if (e.pointerType !== 'mouse' || e.pointerId !== st.pointerId) return;
        st.pointerId = null;
        finish();
    };

    viewportEl.addEventListener('touchstart', onTouchStart, { passive: true });
    viewportEl.addEventListener('touchmove', onTouchMove, { passive: false });
    viewportEl.addEventListener('touchend', onTouchEnd, { passive: true });
    viewportEl.addEventListener('touchcancel', onTouchEnd, { passive: true });
    viewportEl.addEventListener('pointerdown', onMouseDown);
    viewportEl.addEventListener('pointermove', onMouseMove);
    viewportEl.addEventListener('pointerup', onMouseUp);
    viewportEl.addEventListener('pointercancel', onMouseUp);

    st.cleanup = () => {
        viewportEl.removeEventListener('touchstart', onTouchStart);
        viewportEl.removeEventListener('touchmove', onTouchMove);
        viewportEl.removeEventListener('touchend', onTouchEnd);
        viewportEl.removeEventListener('touchcancel', onTouchEnd);
        viewportEl.removeEventListener('pointerdown', onMouseDown);
        viewportEl.removeEventListener('pointermove', onMouseMove);
        viewportEl.removeEventListener('pointerup', onMouseUp);
        viewportEl.removeEventListener('pointercancel', onMouseUp);
    };
    swipeStates.set(viewportEl, st);
}

function attachBrush(rootEl, dotNetRef) {
    if (!rootEl) return;
    let session = null;
    let holdTimer = null;
    let holdCand = null;
    let rafId = null;
    let suppressClickUntil = 0;

    const getHud = () => {
        let hud = rootEl.querySelector('.fc-m-brush-hud');
        if (!hud) {
            hud = document.createElement('div');
            hud.className = 'fc-m-brush-hud';
            rootEl.appendChild(hud);
        }
        return hud;
    };

    const showHud = () => {
        if (!session) return;
        const hud = getHud();
        const isAcc = session.mode === 'accepted';
        hud.className = `fc-m-brush-hud show ${isAcc ? 'acc' : 'rw'}`;
        hud.textContent = `${isAcc ? '✓ Зачёт:' : '↺ Не сдано:'} ${session.touchedIds.length}`;
    };

    const hideHud = () => {
        const hud = rootEl.querySelector('.fc-m-brush-hud');
        if (hud) hud.className = 'fc-m-brush-hud';
    };

    const paintItem = itemEl => {
        if (!session || !itemEl) return;
        if (itemEl.closest('[data-readonly="1"]')) return;
        const sid = itemEl.dataset.sid;
        const tid = Number(itemEl.dataset.tid);
        if (!sid || !tid || sid !== session.sid) return;
        if (session.visited.has(tid)) return;

        session.visited.add(tid);
        session.touchedIds.push(tid);
        session.touchedEls.push(itemEl);
        itemEl.classList.add(session.mode === 'accepted' ? 'fc-brush-preview-acc' : 'fc-brush-preview-rw');
        if (session.touchedIds.length > 1) showHud();
    };

    const probe = (x, y) => {
        const hit = document.elementFromPoint(x, y);
        const item = hit && hit.closest ? hit.closest('[data-task-item="1"]') : null;
        if (item) paintItem(item);
    };

    const autoScrollLoop = () => {
        if (!session) return;
        const sb = session.scrollBox;
        if (sb) {
            const rect = sb.getBoundingClientRect();
            const edge = 38;
            if (session.lastY < rect.top + edge && sb.scrollTop > 0) {
                sb.scrollTop -= 6;
                probe(session.lastX, session.lastY);
            } else if (session.lastY > rect.bottom - edge && sb.scrollTop < sb.scrollHeight - sb.clientHeight) {
                sb.scrollTop += 6;
                probe(session.lastX, session.lastY);
            }
        }
        rafId = requestAnimationFrame(autoScrollLoop);
    };

    const beginSession = (pointerId, x, y, mode, itemEl) => {
        if (itemEl.closest('[data-readonly="1"]')) return;
        brushActive = true;
        session = {
            pointerId,
            sid: itemEl.dataset.sid,
            mode,
            visited: new Set(),
            touchedIds: [],
            touchedEls: [],
            scrollBox: itemEl.closest('.fc-m-scroll, .fc-m-peek-body'),
            lastX: x,
            lastY: y,
        };
        paintItem(itemEl);
        cancelAnimationFrame(rafId);
        rafId = requestAnimationFrame(autoScrollLoop);
    };

    const clearPreview = s => {
        for (const el of s.touchedEls) {
            el.classList.remove('fc-brush-preview-acc', 'fc-brush-preview-rw');
        }
    };

    const onDown = e => {
        if (e.button !== undefined && e.button !== 0) return;
        clearTimeout(holdTimer);
        holdCand = null;

        const trigger = e.target && e.target.closest ? e.target.closest('[data-brush-trigger]') : null;
        if (trigger) {
            const item = trigger.closest('[data-task-item="1"]');
            if (!item || item.closest('[data-readonly="1"]')) return;
            e.preventDefault();
            e.stopPropagation();
            try { rootEl.setPointerCapture(e.pointerId); } catch { }
            beginSession(e.pointerId, e.clientX, e.clientY, trigger.dataset.brushTrigger, item);
            return;
        }

        const tile = e.target && e.target.closest ? e.target.closest('[data-tile-hold="1"]') : null;
        if (tile && !e.target.closest('button') && !tile.closest('[data-readonly="1"]')) {
            const pid = e.pointerId;
            const sx = e.clientX, sy = e.clientY;
            const mode = tile.dataset.tileBrush || 'accepted';
            holdCand = { pid, sx, sy, tile, mode };
            holdTimer = setTimeout(() => {
                if (!holdCand) return;
                try { rootEl.setPointerCapture(pid); } catch { }
                beginSession(pid, sx, sy, mode, tile);
                showHud();
                holdCand = null;
            }, 190);
        }
    };

    const onMove = e => {
        if (holdCand && e.pointerId === holdCand.pid) {
            if (Math.hypot(e.clientX - holdCand.sx, e.clientY - holdCand.sy) > 8) {
                clearTimeout(holdTimer);
                holdCand = null;
            }
        }
        if (!session || e.pointerId !== session.pointerId) return;
        e.preventDefault();
        session.lastX = e.clientX;
        session.lastY = e.clientY;
        probe(e.clientX, e.clientY);
    };

    const finish = (e, cancelled) => {
        clearTimeout(holdTimer);
        holdCand = null;
        if (!session) return;
        if (e && e.pointerId !== undefined && e.pointerId !== session.pointerId) return;
        cancelAnimationFrame(rafId);
        try { if (e) rootEl.releasePointerCapture(session.pointerId); } catch { }

        const done = session;
        session = null;
        hideHud();
        clearPreview(done);
        setTimeout(() => { brushActive = false; }, 40);

        if (!cancelled && done.touchedIds.length > 0) {
            suppressClickUntil = Date.now() + 260;
            try { dotNetRef.invokeMethodAsync('OnBrushStrokeCompleted', done.sid, done.mode, done.touchedIds); } catch { }
        }
    };

    const onClickCapture = e => {
        if (Date.now() < suppressClickUntil && e.target && e.target.closest && e.target.closest('[data-brush-trigger], [data-tile-hold="1"]')) {
            e.preventDefault();
            e.stopPropagation();
        }
    };

    const onUp = e => finish(e, false);
    const onCancel = e => finish(e, true);

    rootEl.addEventListener('pointerdown', onDown);
    rootEl.addEventListener('pointermove', onMove, { passive: false });
    rootEl.addEventListener('pointerup', onUp);
    rootEl.addEventListener('pointercancel', onCancel);
    rootEl.addEventListener('lostpointercapture', onCancel);
    rootEl.addEventListener('click', onClickCapture, true);

    brushStates.set(rootEl, {
        cleanup: () => {
            clearTimeout(holdTimer);
            cancelAnimationFrame(rafId);
            brushActive = false;
            rootEl.removeEventListener('pointerdown', onDown);
            rootEl.removeEventListener('pointermove', onMove);
            rootEl.removeEventListener('pointerup', onUp);
            rootEl.removeEventListener('pointercancel', onCancel);
            rootEl.removeEventListener('lostpointercapture', onCancel);
            rootEl.removeEventListener('click', onClickCapture, true);
        }
    });
}

export function dispose(rootEl, viewportEl) {
    if (rootEl && rootEl.__fcVvCleanup) {
        rootEl.__fcVvCleanup();
        rootEl.__fcVvCleanup = null;
    }
    const sw = viewportEl && swipeStates.get(viewportEl);
    if (sw) { sw.cleanup(); swipeStates.delete(viewportEl); }
    const br = rootEl && brushStates.get(rootEl);
    if (br) { br.cleanup(); brushStates.delete(rootEl); }
    const bk = rootEl && backStates.get(rootEl);
    if (bk) { bk.cleanup(); backStates.delete(rootEl); }
}
