import { Terminal } from '@xterm/headless';
import { describe, expect, it } from 'vitest';
import { CanvasState } from '../src/state/CanvasState';
import { AnsiExporter } from '../src/export/AnsiExporter';
import { detectAnsiDimensions, parseAnsiToCells, parseAnsiToState } from '../src/utils/ansiParser';
import { buildCompositeAnsiPreview } from '../src/export/AnsiPreview';
import * as fs from 'node:fs';
import * as path from 'node:path';

it('imports the final xterm overlays after overwrites, clears and a last-column write', async () => {
    const mark = '\x1b[>63007;20;30;40+z';
    const input = 'ABC' + mark + '\x1b[1;1H' + mark + 'X\x1b[1;2H' + mark + '\x1b[>0+z';
    const flat = await parseAnsiToCells(input, 3, 1);
    const layered = await parseAnsiToState(input, 3, 1);
    for (const cells of [flat, layered.layers[0].cells[0]]) {
        expect(cells.map(cell => cell.char)).toEqual(['X', 'B', 'C']);
        expect(cells.map(cell => cell.overlay)).toEqual([undefined, undefined, { char: '\uF61F', fg: [20, 30, 40] }]);
    }
});

it('round-trips cell overlays in an overlay-only layer and places them after the preview terrain', async () => {
    const state = new CanvasState(3, 2);
    state.setCell(2, 1, { char: 'T', fg: [1, 2, 3], bg: [4, 5, 6] });
    state.addLayer('Marks', false);
    state.activeLayerIndex = 1;
    const overlay = { char: '\uF61F', fg: [20, 30, 40] as [number, number, number] };
    state.setCell(2, 1, { char: '', fg: [204, 204, 204], bg: [-1, -1, -1], overlay });
    const preview = buildCompositeAnsiPreview(state);
    expect(preview.indexOf('T')).toBeLessThan(preview.indexOf('\x1b[2;3H\x1b[>63007;20;30;40+z'));
    const previewCells = await parseAnsiToCells(preview, 3, 2);
    expect(previewCells[5]).toMatchObject({ char: 'T', bg: [4, 5, 6], overlay });
    const loaded = await parseAnsiToState(AnsiExporter.export(state), 3, 2);
    expect(loaded.layers[1].cells[1][2]).toMatchObject({ char: '', bg: [-1, -1, -1], overlay });
    expect(loaded.getCompositeCell(2, 1)).toMatchObject({ char: 'T', bg: [4, 5, 6], overlay });
});

describe('canvas state cloning with overflow cells', () => {
    it('deep clones overflow cell objects', () => {
        const state = new CanvasState(2, 2);
        state.setCell(5, 5, { char: 'X', fg: [255, 0, 0], bg: [0, 255, 0] });
        const clone = state.clone();
        const originalCell = state.getCell(5, 5)!;
        originalCell.fg = [0, 0, 255];
        originalCell.bg = [255, 255, 0];
        originalCell.char = 'Y';
        const clonedCell = clone.getCell(5, 5)!;
        expect(clonedCell.char).toBe('X');
        expect(clonedCell.fg).toEqual([255, 0, 0]);
        expect(clonedCell.bg).toEqual([0, 255, 0]);
    });

    it('cloning preserves negative coordinates independently', () => {
        const state = new CanvasState(3, 3);
        state.setCell(-1, -1, { char: 'A', fg: [100, 100, 100], bg: [10, 20, 30] });
        const clone = state.clone();
        state.setCell(-1, -1, { char: 'B', fg: [200, 200, 200], bg: [40, 50, 60] });
        expect(clone.getCell(-1, -1)!.char).toBe('A');
        expect(clone.getCell(-1, -1)!.fg).toEqual([100, 100, 100]);
    });

    it('modifying cloned overflow does not affect original', () => {
        const state = new CanvasState(2, 2);
        state.setCell(10, 10, { char: 'Q', fg: [1, 2, 3], bg: [4, 5, 6] });
        const clone = state.clone();
        const c = clone.getCell(10, 10)!;
        c.char = 'Z';
        c.fg = [9, 9, 9];
        expect(state.getCell(10, 10)!.char).toBe('Q');
        expect(state.getCell(10, 10)!.fg).toEqual([1, 2, 3]);
    });
});

describe('canvas resizing with promoted layers', () => {
    it('grows a promoted layer opaque: index 0 is the background', () => {
        const state = new CanvasState(2, 2);
        state.addLayer('Overlay', false);
        expect(state.layers[0].cells[0][0].bg).toEqual([0, 0, 0]);
        expect(state.layers[1].cells[0][0].bg).toEqual([-1, -1, -1]);
        state.layers.splice(0, 1);
        state.activeLayerIndex = 0;
        expect(state.layers[0].cells[0][0].bg).toEqual([-1, -1, -1]);
        state.resize(4, 4);
        // The original cell keeps its transparent bg, but the layer is now
        // index 0 (the background), so newly grown cells default to opaque
        // black — matching the exporter's background raster invariant.
        expect(state.layers[0].cells[0][0].bg).toEqual([-1, -1, -1]);
        expect(state.layers[0].cells[3][3].bg).toEqual([0, 0, 0]);
        expect(state.layers[0].cells[2][3].bg).toEqual([0, 0, 0]);
    });

    it('keeps new cells opaque for true background layer', () => {
        const state = new CanvasState(2, 2);
        expect(state.layers[0].cells[0][0].bg).toEqual([0, 0, 0]);
        state.resize(4, 4);
        expect(state.layers[0].cells[3][3].bg).toEqual([0, 0, 0]);
    });

    it('migrates overflow cells that fit into new bounds', () => {
        const state = new CanvasState(2, 2);
        state.setCell(3, 0, { char: 'X', fg: [255, 0, 0], bg: [0, 0, 0] });
        expect(state.getCell(3, 0)!.char).toBe('X');
        state.resize(4, 2);
        expect(state.getCell(3, 0)!.char).toBe('X');
        expect(state.getActiveLayer().overflowCells?.has('3,0')).toBe(false);
    });
});

describe('ansi dimensions detection with trailing newline', () => {
    it('uses header when present even with trailing newline', () => {
        const s = '\x1b[8;5;10t\x1b[2J\x1b[Hhello\nworld\n';
        expect(detectAnsiDimensions(s)).toEqual({ width: 10, height: 5 });
    });

    it('does not count trailing empty line for plain text', () => {
        expect(detectAnsiDimensions('hello\nworld')).toEqual({ width: 5, height: 2 });
        expect(detectAnsiDimensions('hello\nworld\n')).toEqual({ width: 5, height: 2 });
        expect(detectAnsiDimensions('hello\nworld\n\n')).toEqual({ width: 5, height: 2 });
        expect(detectAnsiDimensions('a\nb\nc\n')).toEqual({ width: 1, height: 3 });
        expect(detectAnsiDimensions('single')).toEqual({ width: 6, height: 1 });
        expect(detectAnsiDimensions('single\n')).toEqual({ width: 6, height: 1 });
    });

    it('strips ansi before measuring', () => {
        const s = '\x1b[31mhello\x1b[0m\nworld\n';
        expect(detectAnsiDimensions(s)).toEqual({ width: 5, height: 2 });
    });
});

describe('ansi export background handling for sparse layers', () => {
    it('does not spill previous overlay bg onto transparent char', async () => {
        const state = new CanvasState(3, 1);
        // background is black already
        state.addLayer('Overlay', false);
        state.activeLayerIndex = 1;
        // first overlay cell with red bg
        state.setCell(0, 0, { char: 'A', fg: [255, 255, 255], bg: [255, 0, 0] });
        // second overlay cell with transparent bg
        state.setCell(1, 0, { char: 'B', fg: [255, 255, 255], bg: [-1, -1, -1] });
        const out = AnsiExporter.export(state);
        const terminal = new Terminal({ cols: 3, rows: 2, allowProposedApi: true });
        try {
            await new Promise<void>((resolve) => terminal.write(out, resolve));
            const painted = terminal.buffer.active.getLine(0)?.getCell(0);
            const transparent = terminal.buffer.active.getLine(0)?.getCell(1);
            expect(painted?.getBgColor()).toBe(0xff0000);
            expect(transparent?.getChars()).toBe('B');
            expect(transparent?.getBgColor()).toBe(0);
        } finally {
            terminal.dispose();
        }
    });

    it('keeps a background-only overlay editable after ANSI export', async () => {
        const state = new CanvasState(2, 1);
        state.setCell(0, 0, { char: 'A', fg: [255, 0, 0], bg: [0, 0, 0] });
        state.addLayer('Color', false);
        state.setCell(0, 0, { char: '', fg: [0, 0, 0], bg: [0, 0, 255] });

        const imported = await parseAnsiToState(AnsiExporter.export(state), 2, 1);
        expect(imported.layers).toHaveLength(2);
        expect(imported.layers[1].cells[0][0].char).toBe('');
        expect(imported.getCompositeCell(0, 0)).toMatchObject({ char: 'A', bg: [0, 0, 255] });
    });

    it('exports background layer fully with resolved black for transparent sentinel', () => {
        const state = new CanvasState(2, 1);
        // delete background and promote overlay with transparent bg
        state.addLayer('Overlay', false);
        state.layers.splice(0, 1);
        state.activeLayerIndex = 0;
        state.setCell(0, 0, { char: 'X', fg: [255, 0, 0], bg: [-1, -1, -1] });
        const out = AnsiExporter.export(state);
        // background layer (now promoted) transparent should be resolved to black
        expect(out).toContain('\x1b[48;2;0;0;0m');
        expect(out).toContain('X');
    });

    it('places a sparse overlay at its canvas coordinates', async () => {
        const state = new CanvasState(5, 5);
        state.addLayer('Overlay', false);
        state.activeLayerIndex = 1;
        state.setCell(4, 4, { char: 'Z', fg: [10, 20, 30], bg: [-1, -1, -1] });
        const out = AnsiExporter.export(state);
        expect((await parseAnsiToCells(out, 5, 5))[24].char).toBe('Z');
        expect(out).toContain('Z');
    });
});

describe('client download handling', () => {
    it('appends link to DOM before click', () => {
        const p = path.resolve(import.meta.dirname, '../src/webclient/main.ts');
        const content = fs.readFileSync(p, 'utf-8');
        const fnStart = content.indexOf('function downloadText');
        const fn = content.slice(fnStart, fnStart + 800);
        expect(fn).toContain('document.body.appendChild(link)');
        expect(fn).toContain('document.body.removeChild(link)');
        expect(fn.indexOf('appendChild')).toBeLessThan(fn.indexOf('link.click()'));
    });

    it('exporter download also appends and cleans up', () => {
        const p = path.resolve(import.meta.dirname, '../src/export/AnsiExporter.ts');
        const content = fs.readFileSync(p, 'utf-8');
        expect(content).toContain('document.body.appendChild(a)');
        expect(content).toContain('document.body.removeChild(a)');
    });
});

describe('room data logging gate', () => {
    it('is gated behind dev flag', () => {
        const p = path.resolve(import.meta.dirname, '../src/mapedit.ts');
        const content = fs.readFileSync(p, 'utf-8');
        const idx = content.indexOf('export function logRoomData');
        const snippet = content.slice(idx, idx + 400);
        expect(snippet).toContain('import.meta');
        expect(snippet).toContain('DEV');
        expect(snippet).toContain('return;');
    });
});
