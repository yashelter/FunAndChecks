// Ленивый встроенный просмотрщик PDF на самохостируемом pdf.js.
// Рендерит только <canvas> (без AnnotationLayer и скриптов) со скользящим окном страниц
// и ограничением DPR <= 2, чтобы не превышать лимит памяти canvas в iOS Safari.

let pdfjsPromise = null;

async function loadPdfJs() {
    if (!pdfjsPromise) {
        pdfjsPromise = import('/_content/Frontend.Shared/lib/pdfjs/pdf.min.mjs').then(lib => {
            lib.GlobalWorkerOptions.workerSrc = '/_content/Frontend.Shared/lib/pdfjs/pdf.worker.min.mjs';
            return lib;
        });
    }
    return pdfjsPromise;
}

const sessions = new WeakMap();

export async function openPdf(container, url, dotNetRef) {
    closePdf(container);
    const resp = await fetch(url, { credentials: 'same-origin' });
    if (!resp.ok) {
        return { ok: false, status: resp.status, pageCount: 0 };
    }
    const data = await resp.arrayBuffer();
    const pdfjs = await loadPdfJs();
    const doc = await pdfjs.getDocument({
        data,
        isEvalSupported: false,
        useSystemFonts: true,
    }).promise;

    const state = {
        doc,
        zoom: 1,
        visiblePages: new Set(),
        renderedPages: new Set(),
        renderTasks: new Map(),
        pages: [],
        observer: null,
        dotNetRef,
        disposed: false,
    };
    sessions.set(container, state);

    container.innerHTML = '';
    const hostWidth = Math.max(260, (container.clientWidth || 360) - 16);

    for (let i = 1; i <= doc.numPages; i++) {
        const wrap = document.createElement('div');
        wrap.className = 'fc-pdf-page-wrap';
        wrap.dataset.page = String(i);
        wrap.style.minHeight = Math.round(hostWidth * 1.414) + 'px';

        const canvas = document.createElement('canvas');
        canvas.className = 'fc-pdf-canvas';
        const label = document.createElement('div');
        label.className = 'fc-pdf-page-num';
        label.textContent = `${i} / ${doc.numPages}`;

        wrap.appendChild(canvas);
        wrap.appendChild(label);
        container.appendChild(wrap);
        state.pages.push({ pageNum: i, wrap, canvas });
    }

    const observer = new IntersectionObserver(entries => {
        if (state.disposed) return;
        for (const entry of entries) {
            const p = Number(entry.target.dataset.page);
            if (entry.isIntersecting) state.visiblePages.add(p);
            else state.visiblePages.delete(p);
        }
        syncWindow(container, state);
    }, { root: container, rootMargin: '250px 0px' });

    state.observer = observer;
    for (const p of state.pages) observer.observe(p.wrap);
    state.visiblePages.add(1);
    syncWindow(container, state);

    return { ok: true, status: 200, pageCount: doc.numPages };
}

function syncWindow(container, state) {
    if (state.disposed || !state.pages.length) return;
    const vis = Array.from(state.visiblePages).sort((a, b) => a - b);
    const center = vis.length ? vis[0] : 1;
    const minKeep = Math.max(1, center - 2);
    const maxKeep = Math.min(state.doc.numPages, center + 2);

    try { state.dotNetRef?.invokeMethodAsync('OnPdfPageChanged', center, state.doc.numPages); } catch { }

    for (const item of state.pages) {
        if (item.pageNum < minKeep || item.pageNum > maxKeep) {
            evictPage(state, item);
        } else if (!state.renderedPages.has(item.pageNum)) {
            renderPage(container, state, item);
        }
    }
}

function evictPage(state, item) {
    const task = state.renderTasks.get(item.pageNum);
    if (task) {
        try { task.cancel(); } catch { }
        state.renderTasks.delete(item.pageNum);
    }
    if (state.renderedPages.has(item.pageNum)) {
        // Сброс размеров немедленно освобождает GPU backing-store на iOS Safari.
        item.canvas.width = 0;
        item.canvas.height = 0;
        state.renderedPages.delete(item.pageNum);
    }
}

async function renderPage(container, state, item) {
    if (state.disposed) return;
    state.renderedPages.add(item.pageNum);
    try {
        const page = await state.doc.getPage(item.pageNum);
        if (state.disposed) return;
        const baseViewport = page.getViewport({ scale: 1 });
        const hostWidth = Math.max(260, (container.clientWidth || 360) - 16);
        const cssScale = (hostWidth / baseViewport.width) * state.zoom;
        const dpr = Math.min(window.devicePixelRatio || 1, 2);
        const viewport = page.getViewport({ scale: cssScale * dpr });

        item.canvas.width = Math.max(1, Math.floor(viewport.width));
        item.canvas.height = Math.max(1, Math.floor(viewport.height));
        item.canvas.style.width = Math.floor(baseViewport.width * cssScale) + 'px';
        item.canvas.style.height = Math.floor(baseViewport.height * cssScale) + 'px';
        item.wrap.style.minHeight = Math.floor(baseViewport.height * cssScale) + 'px';

        const ctx = item.canvas.getContext('2d', { alpha: false });
        if (!ctx) return;
        const task = page.render({ canvasContext: ctx, viewport });
        state.renderTasks.set(item.pageNum, task);
        await task.promise;
        state.renderTasks.delete(item.pageNum);
    } catch (err) {
        state.renderTasks.delete(item.pageNum);
        if (err && err.name !== 'RenderingCancelledException') {
            state.renderedPages.delete(item.pageNum);
        }
    }
}

export function setZoom(container, zoom) {
    const state = sessions.get(container);
    if (!state || state.disposed) return;
    state.zoom = Math.max(0.75, Math.min(2.5, Number(zoom) || 1));
    for (const item of state.pages) evictPage(state, item);
    syncWindow(container, state);
}

export function closePdf(container) {
    const state = sessions.get(container);
    if (!state) return;
    state.disposed = true;
    try { state.observer?.disconnect(); } catch { }
    for (const task of state.renderTasks.values()) {
        try { task.cancel(); } catch { }
    }
    state.renderTasks.clear();
    for (const item of state.pages) {
        item.canvas.width = 0;
        item.canvas.height = 0;
    }
    try { state.doc?.destroy(); } catch { }
    sessions.delete(container);
    if (container) container.innerHTML = '';
}
