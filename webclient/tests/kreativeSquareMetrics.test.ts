// @vitest-environment jsdom
import { registerFont } from 'canvas';
import { beforeAll, expect, it } from 'vitest';
import { mapFontFamily } from '../src/utils/kreativeSquare';
import { measureCellMetrics } from '../src/utils/fontMetrics';

beforeAll(() => {
    registerFont('fonts/KreativeSquareGrid.ttf', { family: 'KreativeSquareGrid' });
    registerFont('fonts/KreativeSquare.ttf', { family: 'KreativeSquare' });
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

it.each([19, 24, 34, 144])('uses matching tile advances at %i px without widening maptext', size => {
    const ctx = document.createElement('canvas').getContext('2d')!;
    for (const area of [undefined, 'Forest', 'maptext', 'Dungeon']) {
        ctx.font = `${size}px ${mapFontFamily(area)}`;
        const advance = ctx.measureText('W').width;
        const block = ctx.measureText('█').width;
        expect(block).toBeCloseTo(size);
        if (area === 'maptext') {
            expect(advance).toBeLessThan(block);
        } else {
            expect(advance).toBeCloseTo(block);
            for (const glyph of '╔═╗║╚╝') expect(ctx.measureText(glyph).width).toBeCloseTo(advance);
        }
    }
});

it.each(['AV', 'To', 'Hello', '12345'])('keeps native kerning for %s in the map font', text => {
    const ctx = document.createElement('canvas').getContext('2d')!;
    function adjustment(family: string): number {
        ctx.font = `36px ${family}`;
        const separate = [...text].reduce((width, char) => width + ctx.measureText(char).width, 0);
        return ctx.measureText(text).width - separate;
    }
    expect(adjustment(mapFontFamily('maptext'))).toBeLessThan(0);
});
