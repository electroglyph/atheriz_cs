// @vitest-environment jsdom
import { describe, expect, it } from 'vitest';
import { drawPreviewTile, isPreviewTile } from '../src/ui/PreviewWindow';
import { drawMosaic, isMosaic } from '../src/utils/mosaic';
import { CanvasState } from '../src/state/CanvasState';
import { buildCompositeAnsiPreview } from '../src/export/AnsiPreview';

function surface(width: number, height: number) {
    const canvas = document.createElement('canvas');
    canvas.width = width;
    canvas.height = height;
    return canvas.getContext('2d')!;
}

function coverage(ctx: CanvasRenderingContext2D) {
    return ctx.getImageData(0, 0, ctx.canvas.width, ctx.canvas.height).data.filter((_, i) => i % 4 === 3);
}

describe('mosaic tile coverage', () => {
    it.each([1, 1.25, 2])('joins repeated sextants at %dx without gaps along the edge', scale => {
        const ctx = surface(Math.round(17 * 10 * scale), Math.round(27 * scale));
        ctx.scale(scale, scale);
        for (let i = 0; i < 10; i++) drawMosaic(ctx, '🬂', i * 17, 0, 17, 27, scale);
        const split = Math.round(9 * scale) * ctx.canvas.width;
        const pixels = coverage(ctx);
        expect(pixels.slice(0, split).every(a => a === 255)).toBe(true);
        expect(pixels.slice(split).every(a => a === 0)).toBe(true);
    });

    it.each([[0x1fb00, 60, 3], [0x1cd00, 230, 4]])('draws distinct patterns for the range starting at %i', (start, count, rows) => {
        const ctx = surface(2, rows);
        const patterns = new Set<string>();
        for (let code = start; code < start + count; code++) {
            const glyph = String.fromCodePoint(code);
            expect(isMosaic(glyph)).toBe(true);
            ctx.clearRect(0, 0, 2, rows);
            drawMosaic(ctx, glyph, 0, 0, 2, rows);
            patterns.add(coverage(ctx).join(','));
        }
        expect(patterns.size).toBe(count);
    });

    it('joins complementary fractional blocks across odd-sized cells', () => {
        const ctx = surface(17, 27);
        for (const glyph of ['▍', '🮉']) drawMosaic(ctx, glyph, 0, 0, 17, 27);
        expect(coverage(ctx).every(a => a === 255)).toBe(true);
    });

    it('fills complementary block diagonals on opposite sides of each line', () => {
        const ctx = surface(24, 36);
        ctx.globalCompositeOperation = 'lighter';
        for (let i = 0; i < 22; i++) {
            ctx.clearRect(0, 0, 24, 36);
            for (const code of [0x1fb3c + i, 0x1fb52 + i]) drawMosaic(ctx, String.fromCodePoint(code), 0, 0, 24, 36);
            expect(Math.min(...coverage(ctx))).toBeGreaterThan(230);
        }
    });

    it('keeps the original glyphs in ANSI output after previewing a mosaic layer', () => {
        const state = new CanvasState(2, 1);
        state.setCell(0, 0, { char: '🬂', fg: [200, 100, 0], bg: [10, 20, 30] });
        state.setCell(1, 0, { char: 'A', fg: [100, 200, 0], bg: [0, 0, 0] });
        const original = buildCompositeAnsiPreview(state);
        const preview = buildCompositeAnsiPreview(state, false, cell => isMosaic(cell.char));
        expect(preview).not.toContain('🬂');
        expect(preview).toContain('A');
        expect(original).toContain('🬂');
        expect(buildCompositeAnsiPreview(state)).toBe(original);
    });
});

it('keeps alternating foreground and background sextants seamless on a fractional grid', () => {
    const ctx = surface(127, 87);
    const white: [number, number, number] = [255, 255, 255];
    const black: [number, number, number] = [0, 0, 0];
    for (let row = 0; row < 3; row++) {
        for (let col = 0; col < 10; col++) {
            const cell = col % 2
                ? { char: '🬂', fg: white, bg: black }
                : { char: '🬹', fg: black, bg: white };
            drawPreviewTile(ctx, cell, col, row, 10, 3, '18px monospace');
        }
    }
    const pixels = ctx.getImageData(0, 0, 127, 87).data;
    expect(coverage(ctx).every(a => a === 255)).toBe(true);
    for (let y = 0; y < 87; y++) {
        const line = pixels.slice(y * 127 * 4, (y + 1) * 127 * 4);
        expect(line.filter((_, i) => i % 4 === 0).every(v => v === (y % 29 < 10 ? 255 : 0))).toBe(true);
    }
});

it('joins solid background spaces to adjacent mosaic tiles on the same pixel grid', () => {
    const state = new CanvasState(79, 3);
    const ctx = surface(1006, 88);
    for (let row = 0; row < state.height; row++) {
        for (let col = 0; col < state.width; col++) {
            state.setCell(col, row, {
                char: (row + col) % 2 ? '' : '🬂',
                fg: [203, 203, 203], bg: [203, 203, 203],
            });
        }
    }
    buildCompositeAnsiPreview(state, false, (cell, col, row) => {
        if (!isPreviewTile(cell)) return false;
        drawPreviewTile(ctx, cell, col, row, state.width, state.height, '18px monospace');
        return true;
    });
    expect(coverage(ctx).every(alpha => alpha === 255)).toBe(true);
});
