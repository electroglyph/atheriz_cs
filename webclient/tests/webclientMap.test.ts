import { describe, expect, it } from 'vitest';
import { Terminal } from '@xterm/headless';
import { MAP_CLEAR_SEQUENCE, mergeBackgrounds, parseBackground, renderMap } from '../src/webclient/map';
import { asMapPayload } from '../src/webclient/payload';

type OverlayCell = { overlay?: { codePoint: number; rgb: number } };

function writeMap(term: Terminal, payload: Parameters<typeof renderMap>[0]): Promise<void> {
    return new Promise((resolve) => term.write(MAP_CLEAR_SEQUENCE + renderMap(payload, term.cols, term.rows), resolve));
}

describe('webclient map renderer', () => {
    it('layers wire-format markers over terrain and highlights and clears them on redraw', async () => {
        const term = new Terminal({ cols: 20, rows: 6, allowProposedApi: true });
        const payload = asMapPayload({
            map: '\x1b[38;2;25;50;75mabc\x1b[0m\ndef',
            min_x: 10,
            max_y: 20,
            pos: [1, 0],
            symbol: '\x1b[38;2;100;101;102m@\x1b[0m',
            show_legend: false,
            legend: [
                ['x', 'Exit', [11, 20]],
                ['\x1b[38;2;10;20;30m𜸂\x1b[0m', 'Shrine', [12, 20]],
            ],
            background: { color: [1, 2, 3], coords: [[11, 20]] },
        });
        try {
            await writeMap(term, payload);
            const terrain = term.buffer.active.getLine(2)!;
            const player = terrain.getCell(9)!;
            expect(player.getChars()).toBe('b');
            expect(player.getFgColor()).toBe(0x19324b);
            expect(player.getBgColor()).toBe(0x010203);
            expect((player as OverlayCell).overlay).toEqual({ codePoint: 64, rgb: 0x646566 });
            const shrine = terrain.getCell(10)!;
            expect(shrine.getChars()).toBe('c');
            expect(shrine.getFgColor()).toBe(0x19324b);
            expect((shrine as OverlayCell).overlay).toEqual({ codePoint: '𜸂'.codePointAt(0), rgb: 0x0a141e });

            await writeMap(term, { ...payload, pos: [0, 1], legend: [] });
            expect((term.buffer.active.getLine(2)!.getCell(9) as OverlayCell).overlay).toBeUndefined();
            expect((term.buffer.active.getLine(2)!.getCell(10) as OverlayCell).overlay).toBeUndefined();
            expect((term.buffer.active.getLine(3)!.getCell(8) as OverlayCell).overlay?.codePoint).toBe(64);
        } finally {
            term.dispose();
        }
    });

    it('draws legend swatches as overlays on the legend background', async () => {
        const term = new Terminal({ cols: 20, rows: 6, allowProposedApi: true });
        try {
            await writeMap(term, { map: 'a', legend: [{ symbol: '\x1b[48;2;4;5;6;38;2;7;8;9mX\x1b[0m', desc: 'Exit' }] });
            const row = term.buffer.active.getLine(3)!;
            const text = row.translateToString();
            expect(text).toContain('│   = Exit │');
            const swatch = row.getCell(text.indexOf('│') + 2)!;
            expect(swatch.getChars()).toBe(' ');
            expect(swatch.getBgColor()).toBe(0x040506);
            expect((swatch as OverlayCell).overlay).toEqual({ codePoint: 88, rgb: 0x070809 });
        } finally {
            term.dispose();
        }
    });

    it('keeps marker columns aligned when the crop cuts through a wide terrain glyph', async () => {
        const term = new Terminal({ cols: 5, rows: 3, allowProposedApi: true });
        try {
            await writeMap(term, {
                map: '界abcdefg',
                pos: [2, 0],
                symbol: '@',
                min_x: 10,
                max_y: 0,
                show_legend: false,
                legend: [
                    { symbol: 'W', desc: 'Cropped', coords: [10, 0] },
                    { symbol: 'A', desc: 'Visible', coords: [11, 0] },
                    { symbol: 'F', desc: 'Beyond crop', coords: [16, 0] },
                ],
            });
            const row = term.buffer.active.getLine(1)!;
            expect(row.translateToString()).toBe(' abcd');
            expect((row.getCell(0) as OverlayCell).overlay).toBeUndefined();
            expect((row.getCell(1) as OverlayCell).overlay?.codePoint).toBe(65);
            expect((row.getCell(2) as OverlayCell).overlay?.codePoint).toBe(64);
            expect((row.getCell(4) as OverlayCell).overlay).toBeUndefined();
        } finally {
            term.dispose();
        }
    });

    it('places terrain overlays after cropping and gives player and room markers priority', async () => {
        const term = new Terminal({ cols: 5, rows: 3, allowProposedApi: true });
        const flower = '\x1b[>62010;230;200;130+z';
        try {
            await writeMap(term, {
                map: `${flower}界${flower}a${flower}b${flower}cde${flower}fg`,
                pos: [2, 0],
                symbol: '@',
                min_x: 10,
                max_y: 0,
                show_legend: false,
                legend: [{ symbol: 'R', desc: 'Room', coords: [11, 0] }],
            });
            const row = term.buffer.active.getLine(1)!;
            expect(row.translateToString()).toBe(' abcd');
            expect((row.getCell(0) as OverlayCell).overlay).toBeUndefined();
            expect((row.getCell(1) as OverlayCell).overlay?.codePoint).toBe(82);
            expect((row.getCell(2) as OverlayCell).overlay?.codePoint).toBe(64);
            expect((row.getCell(3) as OverlayCell).overlay).toEqual({ codePoint: 0xf23a, rgb: 0xe6c882 });
            expect((row.getCell(4) as OverlayCell).overlay).toBeUndefined();
        } finally {
            term.dispose();
        }
    });

    it('crops a large map around the player without dropping ANSI state', () => {
        const output = renderMap({
            map: '\x1b[31m0123456789\x1b[0m',
            min_x: 0,
            max_y: 0,
            pos: [8, 0],
            symbol: '@',
        }, 5, 3);

        expect(output).toContain('56789');
        expect(output).toContain('\x1b[2;4H\x1b[>64;255;255;255+z');
        expect(output).toContain('\x1b[0m');
    });

    it('accumulates background updates with the same color', () => {
        const merged = mergeBackgrounds(
            { color: [1, 2, 3], coords: [[0, 0]] },
            { color: [1, 2, 3], coords: [[1, 0]] },
        );
        expect(merged).toEqual({ color: [1, 2, 3], coords: [[0, 0], [1, 0]] });
    });

    it('replaces the color at a coordinate when it is updated', () => {
        const merged = mergeBackgrounds(
            { color: [1, 2, 3], coords: [[0, 0]] },
            { color: [4, 5, 6], coords: [[0, 0]] },
        );
        expect(merged).toEqual({ color: [4, 5, 6], coords: [[0, 0]] });
    });

    it('exposes the legacy map clear sequence for recording', () => {
        expect(MAP_CLEAR_SEQUENCE).toBe('\x1b[2J\x1b[3J\x1b[H');
    });

    it('parses both single and array background payloads', () => {
        expect(parseBackground([
            { color: [1, 2, 3], coords: [[0, 0]] },
            { color: [4, 5, 6], coords: [[1, 0]] },
        ])).toEqual([
            { color: [1, 2, 3], coords: [[0, 0]] },
            { color: [4, 5, 6], coords: [[1, 0]] },
        ]);
    });

    it('renders accumulated backgrounds with distinct colors', () => {
        const output = renderMap({
            map: 'ab',
            max_y: 0,
            background: [
                { color: [1, 2, 3], coords: [[0, 0]] },
                { color: [4, 5, 6], coords: [[1, 0]] },
            ],
        }, 10, 4);
        expect(output).toContain('\x1b[48;2;1;2;3m');
        expect(output).toContain('\x1b[48;2;4;5;6m');
    });

    it('renders map rows with cursor positioning and bounds legend width', () => {
        const output = renderMap({
            map: 'abc\ndef',
            max_y: 1,
            legend: [
                { symbol: 'x', desc: 'A very long description' },
                { symbol: 'y', desc: 'Exit' },
            ],
        }, 12, 8);
        expect(output).toMatch(/\x1b\[\d+;\d+H/);
        expect(output.split('\r\n')).toHaveLength(1);
    });

    it('keeps every legend line inside the terminal width with a rectangular box', () => {
        const output = renderMap({
            map: Array.from({ length: 27 }, () => '#'.repeat(62)).join('\n'),
            max_y: 26,
            pos: [31, 13],
            symbol: '@',
            area: 'The Western Reaches of Eldermoor',
            legend: Array.from({ length: 14 }, (_, index) => ({
                symbol: String.fromCharCode(97 + index),
                desc: `A dusty trail leading ${['north', 'south', 'east', 'west'][index % 4]}ward`,
            })),
        }, 62, 28);
        const lines = output.split(/\x1b\[\d+;\d+H/).map((line) => line.replace(/\x1b\[[0-?]*[ -/]*[@-~]/g, ''));
        const maxLine = Math.max(...lines.map((line) => line.length));
        expect(maxLine).toBeLessThanOrEqual(62);
        const legendLines = lines.filter((line) => line.includes('╭') || line.includes('│') || line.includes('╰'));
        const widths = [...new Set(legendLines.map((line) => line.trimEnd().length))];
        expect(widths).toHaveLength(1);
        const rowNumbers = [...output.matchAll(/\x1b\[(\d+);\d+H/g)].map((match) => Number(match[1]));
        expect(Math.max(...rowNumbers)).toBeLessThanOrEqual(28);
    });

    it('treats the player position as already relative to the map string', () => {
        const output = renderMap({
            map: 'abc\ndef\nghi',
            pos: [1, 2],
            symbol: '@',
            min_x: 10,
            max_y: 20,
            show_legend: false,
        }, 20, 10);
        expect(output).toContain('ghi');
        expect(output).toContain('\x1b[6;10H\x1b[>64;255;255;255+z');
    });

    it('recolors duplicate legend symbols and combines same-coordinate descriptions', () => {
        const output = renderMap({
            map: 'x',
            max_y: 0,
            legend: [
                { symbol: 'x', desc: 'Door', coords: [0, 0] },
                { symbol: 'x', desc: 'Exit', coords: [0, 0] },
            ],
        }, 30, 12);
        expect(output).toContain('Door, Exit');
        expect(output).toContain('\x1b[48;2;');
    });

    it('counts duplicate descriptions at the same coordinate', () => {
        const output = renderMap({
            map: 'x',
            max_y: 0,
            legend: [
                { symbol: 'x', desc: 'Door', coords: [0, 0] },
                { symbol: 'x', desc: 'Door', coords: [0, 0] },
            ],
        }, 30, 12);
        expect(output).toContain('Door (2)');
        expect(output).not.toContain('Door, Door');
    });

    it('counts only the duplicate descriptions in a combined legend entry', () => {
        const output = renderMap({
            map: 'x',
            max_y: 0,
            legend: [
                { symbol: 'x', desc: 'Door', coords: [0, 0] },
                { symbol: 'x', desc: 'Door', coords: [0, 0] },
                { symbol: 'x', desc: 'Exit', coords: [0, 0] },
            ],
        }, 30, 12);
        expect(output).toContain('Door (2), Exit');
    });

    it('fits a combined legend description to the available columns', () => {
        const longDesc = 'The quick brown fox jumps over the lazy dog';
        const render = (columns: number) => renderMap({
            map: 'x',
            max_y: 0,
            legend: [
                { symbol: 'x', desc: longDesc, coords: [0, 0] },
                { symbol: 'x', desc: longDesc, coords: [0, 0] },
                { symbol: 'x', desc: 'Backdoor', coords: [0, 0] },
            ],
        }, columns, 12);
        expect(render(100)).toContain(`${longDesc} (2), Backdoor`);
        const output = render(58);
        expect(output).toContain(`${longDesc} (2)...`);
        expect(output).not.toContain('Backdoor');
    });

    it('places grouped legend entries before entries without coordinates', () => {
        const output = renderMap({
            map: 'x',
            max_y: 0,
            legend: [
                { symbol: 'z', desc: 'Exit' },
                { symbol: 'x', desc: 'Door', coords: [0, 0] },
                { symbol: 'x', desc: 'Door', coords: [0, 0] },
                { symbol: 'p', desc: 'Portal' },
            ],
        }, 30, 12);
        expect(output.indexOf('Door (2)')).toBeGreaterThan(-1);
        expect(output.indexOf('Door (2)')).toBeLessThan(output.indexOf('Exit'));
        expect(output.indexOf('Exit')).toBeLessThan(output.indexOf('Portal'));
    });

    it('keeps the first two entry colors when merging three duplicates', () => {
        const output = renderMap({
            map: 'x',
            max_y: 0,
            legend: [
                { symbol: '\x1b[38;2;255;0;0mX\x1b[0m', desc: 'Door', coords: [0, 0] },
                { symbol: '\x1b[38;2;0;255;0mX\x1b[0m', desc: 'Door', coords: [0, 0] },
                { symbol: '\x1b[38;2;0;0;255mX\x1b[0m', desc: 'Door', coords: [0, 0] },
            ],
        }, 30, 12);
        expect(output).toContain('Door (3)');
        expect(output).toContain('\x1b[48;2;255;0;0m');
        expect(output).not.toContain('\x1b[38;2;0;0;255m');
    });

    it('uses the legacy dark blue background for uncolored merged symbols', () => {
        const output = renderMap({
            map: 'x',
            max_y: 0,
            legend: [
                { symbol: 'x', desc: 'Door', coords: [0, 0] },
                { symbol: 'y', desc: 'Exit', coords: [0, 0] },
            ],
        }, 30, 12);
        expect(output).toContain('\x1b[48;2;30;60;120m');
        expect(output).toContain('\x1b[>120;190;190;190+z');
    });

    it('truncates a legend entry wider than the terminal', () => {
        const output = renderMap({
            map: 'x',
            legend: [{ symbol: 'x', desc: 'This description is much too long' }],
        }, 12, 10);
        expect(output).not.toContain('This description is much too long');
    });

    it('keeps a legend with astral symbols rectangular (one cell per codepoint)', () => {
        const output = renderMap({
            map: '#'.repeat(30) + '\n' + '#'.repeat(30),
            max_y: 1,
            pos: [1, 1],
            symbol: '🯅',
            area: 'Town',
            legend: [
                { symbol: '𜸂', desc: 'shrine of light' },
                { symbol: '󿀎', desc: 'shadow guild' },
                { symbol: '󿳤', desc: 'general store' },
            ],
        }, 40, 12);
        const lines = output.split(/\x1b\[\d+;\d+H/).map((line) => line.replace(/\x1b\[[0-?]*[ -/]*[@-~]/g, ''));
        const legendLines = lines.filter((line) => line.includes('╭') || line.includes('│') || line.includes('╰'));
        const widths = [...new Set(legendLines.map((line) => [...line.trimEnd()].length))];
        expect(widths).toHaveLength(1);
    });

    it('places the player symbol at the correct column after astral symbols', () => {
        const output = renderMap({
            map: 'ab🯅cd',
            max_y: 0,
            pos: [3, 0],
            symbol: '@',
            show_legend: false,
        }, 20, 5);
        expect(output).toContain('ab🯅cd');
        expect(output).toContain('\x1b[3;11H\x1b[>64;255;255;255+z');
    });
});
