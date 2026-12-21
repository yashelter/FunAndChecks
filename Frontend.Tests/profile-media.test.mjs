import { test } from 'node:test';
import assert from 'node:assert/strict';

globalThis.window = {};
const media = await import('../Frontend.Shared/wwwroot/profile-media.js');

function buildTestGif({ width = 64, height = 48, delaysCs = [12, 25, 0] } = {}) {
    const bytes = [];
    const pushAscii = text => { for (const ch of text) bytes.push(ch.charCodeAt(0)); };
    pushAscii('GIF89a');
    bytes.push(width & 0xff, (width >> 8) & 0xff, height & 0xff, (height >> 8) & 0xff);
    bytes.push(0x80, 0x00, 0x00); // GCT flag, 2 colors (6 bytes)
    bytes.push(0, 0, 0, 255, 255, 255);
    for (const delay of delaysCs) {
        // Graphic Control Extension
        bytes.push(0x21, 0xf9, 0x04, 0x00, delay & 0xff, (delay >> 8) & 0xff, 0x00, 0x00);
        // Image Descriptor
        bytes.push(0x2c, 0, 0, 0, 0, width & 0xff, (width >> 8) & 0xff, height & 0xff, (height >> 8) & 0xff, 0x00);
        // LZW min code size + 1 byte dummy sub-block + block terminator
        bytes.push(0x02, 0x02, 0x44, 0x01, 0x00);
    }
    bytes.push(0x3b);
    return new Uint8Array(bytes);
}

function fakeInput(bytes, type = 'image/gif', sizeOverride = null) {
    const blob = new Blob([bytes], { type });
    if (sizeOverride !== null) {
        return {
            files: [{
                size: sizeOverride,
                type,
                slice: (s, e) => blob.slice(s, e),
                arrayBuffer: () => blob.arrayBuffer()
            }]
        };
    }
    return { files: [blob] };
}

test('openLocalFile parses animated GIF dimensions and frame durations locally', async () => {
    const gif = buildTestGif({ width: 120, height: 90, delaysCs: [15, 25, 1] });
    const result = await media.openLocalFile(fakeInput(gif));
    assert.equal(result.error ?? null, null);
    assert.equal(result.kind, 'Gif');
    assert.equal(result.width, 120);
    assert.equal(result.height, 90);
    assert.equal(result.canAnimate, true);
    // 0.15 + 0.25 + 0.10 (1cs clamped to 10cs) = 0.50s
    assert.ok(Math.abs(result.durationSeconds - 0.5) < 1e-6);
    assert.ok(result.previewUrl.startsWith('blob:'));
    media.releaseLocalFile(result.localId);
});

test('openLocalFile treats single-frame GIF as static and rejects invalid headers or >20MB files', async () => {
    const single = await media.openLocalFile(fakeInput(buildTestGif({ delaysCs: [20] })));
    assert.equal(single.canAnimate, false);
    assert.equal(single.durationSeconds, 0);
    media.releaseLocalFile(single.localId);

    const svg = await media.openLocalFile(fakeInput(new TextEncoder().encode('<svg/>'), 'image/svg+xml'));
    assert.equal(svg.error, 'unsupported');

    const empty = await media.openLocalFile(fakeInput(new Uint8Array(0)));
    assert.equal(empty.error, 'empty');

    const huge = await media.openLocalFile(fakeInput(buildTestGif(), 'image/gif', 20 * 1024 * 1024 + 1));
    assert.equal(huge.error, 'too_large');
});
