import { readFileSync } from 'node:fs';
import { describe, expect, it } from 'vitest';
import { parseAnsiToCells } from '../src/utils/ansiParser';
import { convertImageToAnsi } from '../src/utils/imageLoader';
import { DEFAULT_CHAFA_OPTIONS } from '../src/utils/chafaDefaults';

describe.each(['scalar', 'simd'])('AniTerm %s', variant => {
    it.each(['full', 'blocks'])('preserves image rows and colors in %s mode', async tier => {
        const root = 'public/assets/aniterm-v32-1';
        const api = await import(`../public/assets/aniterm-v32-1/${variant}/aniterm.js`);
        await api.default({ module_or_path: readFileSync(`${root}/${variant}/aniterm_bg.wasm`) });
        const converter = new api.Converter(readFileSync(`${root}/aniterm_v32.bin`), tier);
        const pixels = new Uint8Array(18 * 24 * 4);
        for (let i = 0; i < pixels.length; i += 4) {
            pixels.set(i < pixels.length / 2 ? [255, 0, 0, 255] : [0, 0, 255, 255], i);
        }
        const grid = converter.convertRgba(pixels, 18, 24, 3, 2);
        try {
            const cells = await parseAnsiToCells(grid.toAnsi(), 3, 2);
            expect(cells).toHaveLength(6);
            for (const [i, cell] of cells.entries()) {
                const color = cell.char === '█' ? cell.fg : cell.bg;
                expect(color[i < 3 ? 0 : 2]).toBeGreaterThan(240);
            }
        } finally {
            grid.free();
            converter.free();
        }
    });
});

it('rejects oversized AniTerm grids before decoding the image', async () => {
    await expect(convertImageToAnsi(new ArrayBuffer(0), 257, 256, {
        ...DEFAULT_CHAFA_OPTIONS, aniTerm: 'full',
    })).rejects.toThrow(/65,536/);
});
