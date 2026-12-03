import { expect, it } from 'vitest';
import { Terminal } from '@xterm/headless';
import { AnsiExporter, LAYER_BOUNDARY_MARKER } from '../src/export/AnsiExporter';
import { documentPicture, readDocument } from '../src/export/ansiDocument';
import { CanvasState } from '../src/state/CanvasState';
import { parseAnsiToState } from '../src/utils/ansiParser';

it('consumes every metadata frame without changing screen, scrollback, cursor or replies', async () => {
    const canvas = new CanvasState(4, 2);
    canvas.setCell(1, 0, { char: 'R', fg: [1, 2, 3], bg: [4, 5, 6] });
    canvas.addLayer();
    canvas.layers[1].visible = false;
    canvas.setCell(0, 1, { char: '秘密\x1b\\\x07'.repeat(1200), fg: [0, 0, 0], bg: [-1, -1, -1] });
    const file = AnsiExporter.export(canvas);
    async function playback(bytes: string) {
        const term = new Terminal({ cols: 8, rows: 4, allowProposedApi: true });
        const replies: string[] = [];
        term.onData(s => replies.push(s));
        try {
            await new Promise<void>(done => term.write(bytes, done));
            const buffer = term.buffer.active;
            return { lines: Array.from({ length: buffer.length }, (_, i) => buffer.getLine(i)?.translateToString()),
                cursor: [buffer.cursorX, buffer.cursorY], replies };
        } finally {
            term.dispose();
        }
    }
    expect(await playback(file)).toEqual(await playback(documentPicture(file)));
    expect(readDocument(file)?.state.layers).toEqual(canvas.layers);
    expect(() => readDocument(file.slice(0, -50))).toThrow();
});

it('still opens cursor-delimited layered ANSI from earlier exports', async () => {
    const state = await parseAnsiToState('AB' + LAYER_BOUNDARY_MARKER + '\x1b[1;2HX', 2, 1);
    expect(state.layers.map(layer => layer.cells[0].map(c => c.char))).toEqual([['A', 'B'], ['', 'X']]);
});
