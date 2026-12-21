const urls = new Set(), observers = new WeakMap(), localFiles = new Map();
let nextLocalId = 1;

export async function objectUrl(stream, type) { const bytes = await stream.arrayBuffer(); const url = URL.createObjectURL(new Blob([bytes], { type })); urls.add(url); return url; }
export function release(url) { if (url) { URL.revokeObjectURL(url); urls.delete(url); } }
export function clear() {
    for (const id of [...localFiles.keys()]) releaseLocalFile(id);
    for (const url of urls) URL.revokeObjectURL(url);
    urls.clear();
}
window.profileMedia = { clear };

function startsWith(bytes, prefix, offset = 0) {
    if (bytes.length < offset + prefix.length) return false;
    for (let i = 0; i < prefix.length; i++) if (bytes[offset + i] !== prefix[i]) return false;
    return true;
}

function asciiBytes(text) { return [...text].map(ch => ch.charCodeAt(0)); }

function detectHeader(bytes) {
    if (startsWith(bytes, [0xff, 0xd8, 0xff])) return { ext: '.jpg', kind: 'Image', mime: 'image/jpeg' };
    if (startsWith(bytes, [137, 80, 78, 71, 13, 10, 26, 10])) return { ext: '.png', kind: 'Image', mime: 'image/png' };
    if (startsWith(bytes, asciiBytes('GIF87a')) || startsWith(bytes, asciiBytes('GIF89a'))) return { ext: '.gif', kind: 'Gif', mime: 'image/gif' };
    if (bytes.length >= 12 && startsWith(bytes, asciiBytes('RIFF')) && startsWith(bytes, asciiBytes('WEBP'), 8)) return { ext: '.webp', kind: 'Image', mime: 'image/webp' };
    if (bytes.length >= 12 && startsWith(bytes, asciiBytes('ftyp'), 4)) return { ext: '.mp4', kind: 'Video', mime: 'video/mp4' };
    if (bytes.length >= 8 && ['moov', 'mdat', 'wide', 'free'].some(tag => startsWith(bytes, asciiBytes(tag), 4))) return { ext: '.mov', kind: 'Video', mime: 'video/quicktime' };
    if (startsWith(bytes, [0x1a, 0x45, 0xdf, 0xa3])) return { ext: '.webm', kind: 'Video', mime: 'video/webm' };
    return null;
}

function parseGifTiming(bytes) {
    if (bytes.length < 13) return null;
    const width = bytes[6] | (bytes[7] << 8), height = bytes[8] | (bytes[9] << 8);
    const packed = bytes[10];
    let pos = 13 + ((packed & 0x80) ? 3 * (1 << ((packed & 0x07) + 1)) : 0);
    let delayCs = 10, total = 0;
    const frames = [];
    while (pos < bytes.length) {
        const introducer = bytes[pos++];
        if (introducer === 0x3b) break;
        if (introducer === 0x21) {
            if (pos >= bytes.length) break;
            const label = bytes[pos++];
            if (label === 0xf9 && pos < bytes.length && bytes[pos] >= 4 && pos + 4 < bytes.length) {
                const raw = bytes[pos + 2] | (bytes[pos + 3] << 8);
                delayCs = raw <= 1 ? 10 : raw;
            }
            while (pos < bytes.length) {
                const sub = bytes[pos++];
                if (sub === 0) break;
                pos += sub;
            }
        } else if (introducer === 0x2c) {
            if (pos + 9 > bytes.length) break;
            const localPacked = bytes[pos + 8];
            pos += 9;
            if (localPacked & 0x80) pos += 3 * (1 << ((localPacked & 0x07) + 1));
            if (pos >= bytes.length) break;
            pos++; // LZW min code size
            while (pos < bytes.length) {
                const sub = bytes[pos++];
                if (sub === 0) break;
                pos += sub;
            }
            const duration = delayCs / 100;
            frames.push({ start: total, duration });
            total += duration;
            delayCs = 10;
        } else break;
    }
    return { width, height, frames, duration: total };
}

function findGifFrameIndex(frames, seconds) {
    if (!frames.length) return 0;
    const clamped = Math.max(0, seconds);
    let lo = 0, hi = frames.length - 1;
    while (lo < hi) {
        const mid = (lo + hi + 1) >> 1;
        if (frames[mid].start <= clamped + 1e-6) lo = mid;
        else hi = mid - 1;
    }
    return lo;
}

function probeVideoMetadata(url) {
    return new Promise((resolve, reject) => {
        const video = document.createElement('video');
        video.preload = 'metadata';
        video.muted = true;
        video.playsInline = true;
        const cleanup = () => { video.removeAttribute('src'); video.load(); };
        video.onloadedmetadata = () => {
            const info = { width: video.videoWidth, height: video.videoHeight, duration: video.duration };
            cleanup();
            resolve(info);
        };
        video.onerror = () => { cleanup(); reject(new Error('decode')); };
        video.src = url;
    });
}

export async function openLocalFile(input) {
    const file = input?.files?.[0];
    if (!file) return null;
    if (file.size === 0) return { error: 'empty' };
    if (file.size > 20 * 1024 * 1024) return { error: 'too_large' };
    const head = new Uint8Array(await file.slice(0, 32).arrayBuffer());
    const detected = detectHeader(head);
    if (!detected) return { error: 'unsupported' };

    const validDims = (w, h) => w >= 1 && w <= 4096 && h >= 1 && h <= 4096 && w * h <= 16_000_000;
    const id = nextLocalId++;

    if (detected.kind === 'Image') {
        let bitmap;
        try { bitmap = await createImageBitmap(file); }
        catch { return { error: 'decode' }; }
        if (!validDims(bitmap.width, bitmap.height)) { bitmap.close(); return { error: 'dimensions' }; }
        const url = URL.createObjectURL(file);
        urls.add(url);
        localFiles.set(id, { id, file, ext: detected.ext, mime: detected.mime, kind: 'Image', width: bitmap.width, height: bitmap.height, duration: 0, canAnimate: false, url, bitmap, useCanvas: false });
        return { localId: id, width: bitmap.width, height: bitmap.height, durationSeconds: 0, kind: 'Image', canAnimate: false, previewUrl: url, useCanvas: false };
    }

    if (detected.kind === 'Video') {
        const url = URL.createObjectURL(file);
        urls.add(url);
        let meta;
        try { meta = await probeVideoMetadata(url); }
        catch { release(url); return { error: 'decode' }; }
        if (!validDims(meta.width, meta.height)) { release(url); return { error: 'dimensions' }; }
        if (!Number.isFinite(meta.duration) || meta.duration <= 0 || meta.duration > 300) { release(url); return { error: 'duration' }; }
        localFiles.set(id, { id, file, ext: detected.ext, mime: detected.mime, kind: 'Video', width: meta.width, height: meta.height, duration: meta.duration, canAnimate: true, url, useCanvas: false });
        return { localId: id, width: meta.width, height: meta.height, durationSeconds: meta.duration, kind: 'Video', canAnimate: true, previewUrl: url, useCanvas: false };
    }

    const buffer = await file.arrayBuffer();
    const parsed = parseGifTiming(new Uint8Array(buffer));
    if (!parsed || parsed.frames.length === 0) return { error: 'decode' };
    if (!validDims(parsed.width, parsed.height)) return { error: 'dimensions' };
    const canAnimate = parsed.frames.length > 1 && parsed.duration > 0;
    const duration = canAnimate ? parsed.duration : 0;
    if (canAnimate && duration > 300) return { error: 'duration' };

    let decoder = null, useCanvas = false;
    if (typeof ImageDecoder !== 'undefined') {
        try {
            const candidate = new ImageDecoder({ data: buffer.slice(0), type: 'image/gif' });
            const first = await candidate.decode({ frameIndex: 0 });
            first.image.close();
            decoder = candidate;
            useCanvas = true;
        } catch {
            decoder = null;
            useCanvas = false;
        }
    }
    const url = URL.createObjectURL(file);
    urls.add(url);
    localFiles.set(id, { id, file, ext: detected.ext, mime: detected.mime, kind: 'Gif', width: parsed.width, height: parsed.height, duration, frames: parsed.frames, canAnimate, url, decoder, useCanvas });
    return { localId: id, width: parsed.width, height: parsed.height, durationSeconds: duration, kind: 'Gif', canAnimate, previewUrl: url, useCanvas };
}

export function releaseLocalFile(localId) {
    const entry = localFiles.get(localId);
    if (!entry) return;
    localFiles.delete(localId);
    if (entry.playerElement) stopCanvasLoop(entry.playerElement);
    try { entry.bitmap?.close(); } catch { }
    try { entry.decoder?.close(); } catch { }
    if (entry.url) release(entry.url);
}

function stopCanvasLoop(element) {
    if (!element?._gifPlayer) return;
    if (element._gifPlayer.timer) clearTimeout(element._gifPlayer.timer);
    element._gifPlayer.token++;
    element._gifPlayer = null;
}

async function drawGifFrame(element, entry, frameIndex) {
    if (!entry?.decoder) return;
    const canvas = element.querySelector('canvas');
    if (!canvas) return;
    const player = element._gifPlayer || (element._gifPlayer = { token: 0, busy: false, pending: null, timer: null, localId: entry.id });
    if (player.busy) {
        player.pending = frameIndex;
        return;
    }
    player.busy = true;
    let nextIndex = frameIndex;
    try {
        while (nextIndex !== null && localFiles.has(entry.id)) {
            const idx = nextIndex;
            nextIndex = null;
            const decoded = await entry.decoder.decode({ frameIndex: idx });
            try {
                const currentCanvas = element.querySelector('canvas');
                if (currentCanvas) {
                    const ctx = currentCanvas.getContext('2d');
                    ctx.clearRect(0, 0, currentCanvas.width, currentCanvas.height);
                    ctx.drawImage(decoded.image, 0, 0);
                }
            } finally {
                decoded.image.close();
            }
            if (player.pending !== null) {
                nextIndex = player.pending;
                player.pending = null;
            }
        }
    } catch { } finally {
        player.busy = false;
    }
}

export function bindLocalPreview(element, localId) {
    if (!element) return;
    const entry = localFiles.get(localId);
    element._localMediaId = localId;
    if (entry) entry.playerElement = element;
}

function runGifSegment(element, entry, start, end, still, frameSeconds) {
    if (!entry?.decoder || !entry.frames?.length) return;
    if (element._gifPlayer?.timer) {
        clearTimeout(element._gifPlayer.timer);
        element._gifPlayer.timer = null;
    }
    const player = element._gifPlayer || (element._gifPlayer = { token: 0, busy: false, pending: null, timer: null, localId: entry.id });
    const token = ++player.token;
    if (still || !entry.canAnimate) {
        drawGifFrame(element, entry, findGifFrameIndex(entry.frames, frameSeconds));
        return;
    }
    const startIdx = findGifFrameIndex(entry.frames, start);
    const endIdx = Math.max(startIdx, findGifFrameIndex(entry.frames, Math.max(start, end - 0.005)));
    let current = startIdx;
    const step = async () => {
        if (player.token !== token || !element.isConnected || !localFiles.has(entry.id)) return;
        await drawGifFrame(element, entry, current);
        if (player.token !== token || !element.isConnected || !localFiles.has(entry.id)) return;
        const delayMs = Math.max(20, Math.round((entry.frames[current]?.duration ?? 0.1) * 1000));
        current = current >= endIdx ? startIdx : current + 1;
        player.timer = setTimeout(step, delayMs);
    };
    step();
}

async function seekVideoFrame(url, previewElement, timeSeconds) {
    const live = previewElement?.querySelector('video');
    const target = Math.max(0, timeSeconds);
    if (live && live.readyState >= 2 && Math.abs(live.currentTime - target) < 0.02) return { drawable: live, cleanup: () => {} };
    const video = document.createElement('video');
    video.muted = true;
    video.playsInline = true;
    video.preload = 'auto';
    const cleanup = () => { video.removeAttribute('src'); video.load(); };
    await new Promise((resolve, reject) => {
        video.onloadeddata = resolve;
        video.onerror = () => reject(new Error('decode'));
        video.src = url;
    });
    const clamped = Number.isFinite(video.duration) && video.duration > 0
        ? Math.min(target, Math.max(0, video.duration - 0.02))
        : target;
    if (Math.abs(video.currentTime - clamped) > 0.005) {
        await new Promise((resolve, reject) => {
            video.onseeked = resolve;
            video.onerror = () => reject(new Error('seek'));
            video.currentTime = clamped;
        });
    }
    return { drawable: video, cleanup };
}

function canvasToBlob(canvas, type, quality) {
    return new Promise(resolve => canvas.toBlob(blob => resolve(blob), type, quality));
}

async function postEditorSession(endpointUrl, accessToken, blob, fileName) {
    try {
        const form = new FormData();
        form.append('file', blob, fileName);
        const headers = accessToken ? { Authorization: 'Bearer ' + accessToken } : {};
        const response = await fetch(endpointUrl, { method: 'POST', headers, body: form });
        return { status: response.status, body: await response.text() };
    } catch {
        return { status: 0, body: '' };
    }
}

export async function uploadLocalSource(localId, endpointUrl, accessToken) {
    const entry = localFiles.get(localId);
    if (!entry) return { status: 400, body: '' };
    return await postEditorSession(endpointUrl, accessToken, entry.file, 'source' + entry.ext);
}

export async function renderStillAndUpload(localId, previewElement, x, y, width, height, frameSeconds, outWidth, outHeight, endpointUrl, accessToken) {
    const entry = localFiles.get(localId);
    if (!entry) return { status: 400, body: '' };
    if (entry.kind === 'Gif' && !entry.decoder && frameSeconds > 0.01) {
        const uploaded = await postEditorSession(endpointUrl, accessToken, entry.file, 'source.gif');
        return { ...uploaded, preRendered: false };
    }

    let drawable = null, cleanup = () => {};
    try {
        if (entry.kind === 'Image') {
            drawable = entry.bitmap;
        } else if (entry.kind === 'Gif' && entry.decoder) {
            const idx = findGifFrameIndex(entry.frames, frameSeconds);
            const decoded = await entry.decoder.decode({ frameIndex: idx });
            drawable = decoded.image;
            cleanup = () => decoded.image.close();
        } else if (entry.kind === 'Video') {
            const sought = await seekVideoFrame(entry.url, previewElement, frameSeconds);
            drawable = sought.drawable;
            cleanup = sought.cleanup;
        } else {
            const img = previewElement?.querySelector('img');
            if (!img) {
                const uploaded = await postEditorSession(endpointUrl, accessToken, entry.file, 'source' + entry.ext);
                return { ...uploaded, preRendered: false };
            }
            drawable = img;
        }

        const canvas = document.createElement('canvas');
        canvas.width = outWidth;
        canvas.height = outHeight;
        const ctx = canvas.getContext('2d');
        ctx.imageSmoothingEnabled = true;
        ctx.imageSmoothingQuality = 'high';
        ctx.clearRect(0, 0, outWidth, outHeight);

        const frameX = x * entry.width, frameY = y * entry.height;
        const frameW = width * entry.width, frameH = height * entry.height;
        const scaleX = outWidth / frameW, scaleY = outHeight / frameH;
        ctx.drawImage(drawable, -frameX * scaleX, -frameY * scaleY, entry.width * scaleX, entry.height * scaleY);

        let selectedBlob = null;
        for (const quality of [0.88, 0.68, 0.48]) {
            const blob = await canvasToBlob(canvas, 'image/webp', quality);
            if (!blob) break;
            selectedBlob = blob;
            if (blob.size <= 2 * 1024 * 1024 || blob.type !== 'image/webp') break;
        }
        if (!selectedBlob) {
            const uploaded = await postEditorSession(endpointUrl, accessToken, entry.file, 'source' + entry.ext);
            return { ...uploaded, preRendered: false };
        }
        const ext = selectedBlob.type === 'image/png' ? '.png' : '.webp';
        const uploaded = await postEditorSession(endpointUrl, accessToken, selectedBlob, 'rendered' + ext);
        return { ...uploaded, preRendered: true };
    } finally {
        try { cleanup(); } catch { }
    }
}

export function observe(element, poster, animated) {
    unobserve(element);
    const observer = new IntersectionObserver(entries => {
        const child = element.querySelector('video,img'); if (!child) return;
        const visible = entries[0].isIntersecting && !document.hidden;
        if (child.tagName === 'VIDEO') { child.muted = true; if (visible) child.play().catch(() => {}); else child.pause(); }
        else if (poster) child.src = visible ? animated : poster;
    }, { rootMargin: '50px' });
    observer.observe(element); observers.set(element, observer);
}
export function unobserve(element) { const previous = observers.get(element); if (previous?.disconnect) previous.disconnect(); else if (previous) { previous.load.disconnect(); previous.animation.disconnect(); document.removeEventListener('visibilitychange', previous.visibility); } observers.delete(element); }
export function observeMedia(element, reference) {
    unobserve(element);
    const load = new IntersectionObserver(entries => {
        reference.invokeMethodAsync('VisibilityChangedAsync', entries[0].isIntersecting).catch(() => {});
    }, { rootMargin: '100px' });
    const animation = new IntersectionObserver(entries => { element._profileVisible = entries[0].isIntersecting; refreshMedia(element, element._profilePoster, element._profileAnimated); });
    const visibility = () => refreshMedia(element, element._profilePoster, element._profileAnimated);
    load.observe(element); animation.observe(element); document.addEventListener('visibilitychange', visibility);
    observers.set(element, { load, animation, visibility });
}
export function refreshMedia(element, poster, animated) {
    element._profilePoster = poster; element._profileAnimated = animated;
    const child = element.querySelector('video,img'); if (!child) return;
    const visible = element._profileVisible && !document.hidden;
    if (child.tagName === 'VIDEO') { child.muted = true; if (visible) child.play().catch(() => {}); else child.pause(); }
    else if (poster && animated) child.src = visible ? animated : poster;
}
export function focusDialog(element) { element.querySelector('input:not([disabled]),textarea:not([disabled]),button:not([disabled]),[tabindex]')?.focus(); }
export function seek(element, seconds) { const video = element.querySelector('video'); if (video) { video.pause(); video.currentTime = seconds; } }
export function loopSegment(element, start, end, still, frame = 0) {
    if (!element) return;
    const entry = element._localMediaId ? localFiles.get(element._localMediaId) : null;
    if (entry?.useCanvas) {
        runGifSegment(element, entry, start, end, still, frame);
        return;
    }
    const video = element.querySelector('video'); if (!video) return;
    video.muted = true;
    const frameImg = element.querySelector('.fc-profile-crop-frame');
    if (frameImg) frameImg.style.visibility = still ? 'visible' : 'hidden';
    video.ontimeupdate = () => { if (!still && video.currentTime >= end) video.currentTime = start; };
    if (still) {
        video.pause();
        if (!frameImg && Number.isFinite(frame)) video.currentTime = frame;
    } else {
        if (video.currentTime < start || video.currentTime >= end) video.currentTime = start;
        video.play().catch(() => {});
    }
}
const clamp = (value, min, max) => Math.min(max, Math.max(min, value));
function applyCrop(element) {
    const state = element._profileCrop; if (!state) return;
    // The frame is 1 high and `aspect` wide; at zoom 1 the source covers it completely.
    const aspect = state.aspect || 1, scale = state.zoom * Math.max(aspect / state.width, 1 / state.height);
    const width = state.width * scale / aspect * 100, height = state.height * scale * 100;
    element.style.setProperty('--crop-width', width + '%'); element.style.setProperty('--crop-height', height + '%');
    element.style.setProperty('--crop-left', -(width - 100) * state.x + '%'); element.style.setProperty('--crop-top', -(height - 100) * state.y + '%');
}
export function configureCrop(element, width, height, zoom, x, y, busy, aspect) {
    element._profileCrop = { width, height, zoom, x, y, busy, aspect: aspect || 1 }; applyCrop(element);
}
export function readCrop(element) { const state = element._profileCrop; return { x: state?.x ?? .5, y: state?.y ?? .5, zoom: state?.zoom ?? 1 }; }
export function attachCrop(element, reference) {
    if (element._profileCropAttached) return;
    element._profileCropAttached = true;
    const points = new Map(); let gesture;
    const distance = () => { const pair = [...points.values()]; return Math.hypot(pair[0].x - pair[1].x, pair[0].y - pair[1].y); };
    const beginGesture = () => {
        const state = element._profileCrop; if (!state || !points.size) return;
        const point = [...points.values()][0];
        gesture = { x: point.x, y: point.y, focusX: state.x, focusY: state.y, zoom: state.zoom, distance: points.size > 1 ? Math.max(.1, distance()) : 0 };
    };
    const commit = () => { const state = element._profileCrop; if (state) reference.invokeMethodAsync('CropChangedAsync', state.x, state.y, state.zoom).catch(() => {}); };
    element.addEventListener('pointerdown', e => {
        if (!element._profileCrop || element._profileCrop.busy || (e.pointerType === 'mouse' && e.button !== 0)) return;
        e.preventDefault(); element.focus({ preventScroll: true });
        points.set(e.pointerId, { x: e.clientX, y: e.clientY }); element.setPointerCapture(e.pointerId); beginGesture();
        element.classList.add('dragging');
    });
    element.addEventListener('pointermove', e => {
        const state = element._profileCrop; if (!state || state.busy || !points.has(e.pointerId) || !gesture) return;
        points.set(e.pointerId, { x: e.clientX, y: e.clientY });
        if (points.size > 1) state.zoom = clamp(gesture.zoom * distance() / gesture.distance, .1, 4);
        else {
            const scale = state.zoom * Math.max(element.clientWidth / state.width, element.clientHeight / state.height);
            const overflowX = state.width * scale - element.clientWidth, overflowY = state.height * scale - element.clientHeight;
            state.x = Math.abs(overflowX) > .1 ? clamp(gesture.focusX - (e.clientX - gesture.x) / overflowX, 0, 1) : .5;
            state.y = Math.abs(overflowY) > .1 ? clamp(gesture.focusY - (e.clientY - gesture.y) / overflowY, 0, 1) : .5;
        }
        applyCrop(element);
    });
    const finish = e => {
        if (!points.has(e.pointerId)) return; points.delete(e.pointerId);
        if (element.hasPointerCapture(e.pointerId)) element.releasePointerCapture(e.pointerId);
        if (points.size) beginGesture(); else { gesture = null; element.classList.remove('dragging'); commit(); }
    };
    element.addEventListener('pointerup', finish); element.addEventListener('pointercancel', finish);
    element.addEventListener('wheel', e => {
        const state = element._profileCrop; if (!state || state.busy) return;
        e.preventDefault(); state.zoom = clamp(state.zoom + (e.deltaY < 0 ? .1 : -.1), .1, 4); applyCrop(element); commit();
    }, { passive: false });
    element.addEventListener('keydown', e => {
        const state = element._profileCrop; if (!state || state.busy) return;
        const scale = state.zoom * Math.max(element.clientWidth / state.width, element.clientHeight / state.height), step = e.shiftKey ? 20 : 8;
        const horizontal = Math.abs(state.width * scale - element.clientWidth) > .1 ? state.width * scale - element.clientWidth : 0;
        const vertical = Math.abs(state.height * scale - element.clientHeight) > .1 ? state.height * scale - element.clientHeight : 0;
        if (e.key === 'ArrowLeft' && horizontal) state.x = clamp(state.x + step / horizontal, 0, 1);
        else if (e.key === 'ArrowRight' && horizontal) state.x = clamp(state.x - step / horizontal, 0, 1);
        else if (e.key === 'ArrowUp' && vertical) state.y = clamp(state.y + step / vertical, 0, 1);
        else if (e.key === 'ArrowDown' && vertical) state.y = clamp(state.y - step / vertical, 0, 1);
        else if (e.key === '+' || e.key === '=') state.zoom = clamp(state.zoom + .1, .1, 4);
        else if (e.key === '-') state.zoom = clamp(state.zoom - .1, .1, 4);
        else return;
        e.preventDefault(); applyCrop(element); commit();
    });
}
function timeLabel(value) { const total = Math.max(0, value); return String(Math.floor(total / 60)).padStart(2, '0') + ':' + (total % 60).toFixed(1).padStart(4, '0'); }
function applyTimeline(element) {
    const state = element._profileTimeline; if (!state) return;
    const percent = value => 100 * value / Math.max(.001, state.duration);
    for (const handle of element.querySelectorAll('[data-boundary]')) {
        const boundary = handle.dataset.boundary, value = state[boundary];
        handle.style.left = percent(value) + '%'; handle.setAttribute('aria-valuenow', value.toFixed(2)); handle.setAttribute('aria-valuetext', timeLabel(value));
        if (boundary === 'end') { handle.setAttribute('aria-valuemin', String(state.start + Math.min(.1, state.duration))); handle.setAttribute('aria-valuemax', String(Math.min(state.duration, state.start + 10))); }
    }
    const selection = element.querySelector('.fc-profile-timeline-selection'); if (selection) { selection.style.left = percent(state.start) + '%'; selection.style.width = percent(state.end - state.start) + '%'; }
    const start = element.querySelector('[data-time="start"]'), end = element.querySelector('[data-time="end"]');
    if (start) start.textContent = timeLabel(state.still ? state.frame : state.start); if (end) end.textContent = state.still ? '' : timeLabel(state.end);
}
export function configureTimeline(element, duration, start, end, frame, still, busy) {
    element._profileTimeline = { duration, start, end, frame, still, busy }; applyTimeline(element);
}
export function readTimeline(element) { const state = element._profileTimeline; return { start: state?.start ?? 0, end: state?.end ?? 0, frame: state?.frame ?? 0 }; }
export function attachTimeline(element, preview, reference) {
    if (element._profileTimelineAttached) return;
    element._profileTimelineAttached = true; let boundary = null, pointer;
    const commit = () => { const state = element._profileTimeline; if (state) reference.invokeMethodAsync('TimelineChangedAsync', state.start, state.end, state.frame).catch(() => {}); };
    const update = value => {
        const state = element._profileTimeline; if (!state) return;
        const span = Math.min(.1, state.duration);
        if (boundary === 'frame') state.frame = clamp(value, 0, Math.max(0, state.duration - .01));
        else if (boundary === 'start') { state.start = clamp(value, 0, Math.max(0, state.duration - span)); state.end = clamp(state.end, state.start + span, Math.min(state.duration, state.start + 10)); }
        else if (boundary === 'end') state.end = clamp(value, state.start + span, Math.min(state.duration, state.start + 10));
        applyTimeline(element);
        const entry = preview?._localMediaId ? localFiles.get(preview._localMediaId) : null;
        if (entry?.useCanvas) {
            runGifSegment(preview, entry, state.start, state.end, state.still, state.frame);
            return;
        }
        const video = preview.querySelector('video');
        if (state.still && video) { preview.querySelector('.fc-profile-crop-frame')?.style.setProperty('visibility', 'hidden'); video.pause(); video.currentTime = state.frame; }
        else loopSegment(preview, state.start, state.end, false);
    };
    const fromPointer = e => { const track = element.querySelector('.fc-profile-timeline-track').getBoundingClientRect(); return clamp((e.clientX - track.left) / Math.max(1, track.width), 0, 1) * element._profileTimeline.duration; };
    element.addEventListener('pointerdown', e => {
        const state = element._profileTimeline; if (!state || state.busy || (e.pointerType === 'mouse' && e.button !== 0) || !e.target.closest('.fc-profile-timeline-track')) return;
        const value = fromPointer(e); boundary = e.target.closest('[data-boundary]')?.dataset.boundary || (state.still ? 'frame' : Math.abs(value - state.start) < Math.abs(value - state.end) ? 'start' : 'end');
        e.preventDefault(); pointer = e.pointerId; element.setPointerCapture(pointer); element.querySelector('[data-boundary="' + boundary + '"]')?.focus({ preventScroll: true }); update(value);
    });
    element.addEventListener('pointermove', e => { if (e.pointerId === pointer && boundary) update(fromPointer(e)); });
    const finish = e => { if (e.pointerId !== pointer || !boundary) return; if (element.hasPointerCapture(pointer)) element.releasePointerCapture(pointer); boundary = null; pointer = null; commit(); };
    element.addEventListener('pointerup', finish); element.addEventListener('pointercancel', finish);
    element.addEventListener('keydown', e => {
        const handle = e.target.closest('[data-boundary]'), state = element._profileTimeline; if (!handle || !state || state.busy) return;
        boundary = handle.dataset.boundary; const step = e.shiftKey ? .5 : .05; let value = state[boundary];
        if (e.key === 'ArrowLeft' || e.key === 'ArrowDown') value -= step;
        else if (e.key === 'ArrowRight' || e.key === 'ArrowUp') value += step;
        else if (e.key === 'Home') value = boundary === 'end' ? state.start + Math.min(.1, state.duration) : 0;
        else if (e.key === 'End') value = boundary === 'end' ? Math.min(state.duration, state.start + 10) : state.duration;
        else { boundary = null; return; }
        e.preventDefault(); update(value); boundary = null; commit();
    });
}
const dialogs = [];
let previousBodyOverflow;
function updateDialogLayers() {
    for (let index = 0; index < dialogs.length; index++) {
        const backdrop = dialogs[index].closest('.fc-profile-modal-backdrop');
        if (!backdrop) continue;
        const top = index === dialogs.length - 1;
        backdrop.inert = !top;
        backdrop.style.zIndex = String(1500 + index * 10);
        if (top) backdrop.removeAttribute('aria-hidden'); else backdrop.setAttribute('aria-hidden', 'true');
    }
}
export function isTopDialog(element) { return dialogs.at(-1) === element; }
export function trapDialog(element) {
    if (dialogs.includes(element)) return;
    if (!dialogs.length) { previousBodyOverflow = document.body.style.overflow; document.body.style.overflow = 'hidden'; }
    const previous = document.activeElement;
    dialogs.push(element); updateDialogLayers();
    element._profileKey = e => {
        if (!isTopDialog(element)) { if (e.key === 'Escape' || e.key === 'Tab') e.stopImmediatePropagation(); return; }
        if (e.key !== 'Tab') return;
        const nodes = [...element.querySelectorAll('button:not([disabled]),input:not([disabled]),textarea:not([disabled]),select:not([disabled]),a[href]')].filter(x => x.offsetParent !== null);
        if (!nodes.length) return; const first = nodes[0], last = nodes.at(-1);
        if (e.shiftKey && document.activeElement === first) { e.preventDefault(); last.focus(); }
        else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
    };
    element.addEventListener('keydown', element._profileKey); element._previousFocus = previous; focusDialog(element);
}
export function releaseDialog(element) {
    if (!element) return;
    const wasTop = isTopDialog(element);
    element.removeEventListener('keydown', element._profileKey);
    const index = dialogs.indexOf(element); if (index >= 0) dialogs.splice(index, 1);
    const backdrop = element.closest('.fc-profile-modal-backdrop'); if (backdrop) { backdrop.inert = false; backdrop.removeAttribute('aria-hidden'); }
    updateDialogLayers();
    if (!dialogs.length) document.body.style.overflow = previousBodyOverflow || '';
    if (!wasTop) return;
    const previous = element._previousFocus;
    if (previous?.isConnected && !previous.closest('[inert]')) previous.focus();
    else if (dialogs.length) focusDialog(dialogs.at(-1));
}
