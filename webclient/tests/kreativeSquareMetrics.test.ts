// @vitest-environment jsdom
import { registerFont } from 'canvas';
import { beforeAll, expect, it } from 'vitest';
import { mapFontFamily } from '../src/utils/kreativeSquare';
import { measureCellMetrics } from '../src/utils/fontMetrics';

beforeAll(() => {
    registerFont('fonts/KreativeSquare.ttf', { family: 'KreativeSquare' });
    registerFont('fonts/KreativeSquareGrid.ttf', { family: 'KreativeSquareGrid' });
});

it.each([12, 19, 24, 48])('keeps editor artwork square at %i px while text is compact', size => {
    const metrics = measureCellMetrics('KreativeSquare', size);
    const ctx = document.createElement('canvas').getContext('2d')!;
    ctx.font = metrics.font;
    const block = ctx.measureText('█').width;
    expect(ctx.measureText('M').width).toBeLessThan(block);
    expect(metrics.advance).toBeCloseTo(block);
    expect(metrics.width).toBe(metrics.height);
    expect(metrics.width).toBe(size);
});

it('gives xterm the same advance for every keyboard character and full block', () => {
    const ctx = document.createElement('canvas').getContext('2d')!;
    ctx.font = `24px ${mapFontFamily}`;
    const block = ctx.measureText('█').width;
    expect(block).toBeCloseTo(24);
    for (let code = 32; code <= 126; code++) {
        expect(ctx.measureText(String.fromCharCode(code)).width).toBeCloseTo(block);
    }
});
