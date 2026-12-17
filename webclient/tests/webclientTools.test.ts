// @vitest-environment jsdom
import { describe, expect, it, vi } from 'vitest';
import { CanvasState } from '../src/state/CanvasState';
import { UndoStack } from '../src/state/UndoStack';
import { AppState, Cell } from '../src/types';
import { BrushTool } from '../src/tools/BrushTool';
import { EraserTool } from '../src/tools/EraserTool';
import { MoveTool } from '../src/tools/MoveTool';
import { GradientTool } from '../src/tools/GradientTool';
import { GridRenderer } from '../src/canvas/GridRenderer';
import { SelectionTool } from '../src/tools/SelectionTool';
import { RectangleTool } from '../src/tools/RectangleTool';
import { OvalTool } from '../src/tools/OvalTool';
import { LineTool } from '../src/tools/LineTool';
import { FillTool } from '../src/tools/FillTool';
import { RotateTool } from '../src/tools/RotateTool';
import { HEAVY_BOX, LIGHT_BOX } from '../src/utils/characters';

function makeAppState(overrides: Partial<AppState> = {}): AppState {
    return {
        activeToolId: 'select',
        rectMode: 'light',
        ovalMode: 'light',
        lineMode: 'light',
        gradientTarget: 'foreground',
        typeStyle: 'regular',
        selectedChar: 'x',
        fgColor: [255, 255, 255],
        bgColor: [0, 0, 0],
        fontFamily: 'monospace',
        gradientStops: [],
        selectMode: 'rectangle',
        rotateMode: 'cw90',
        fillMode: 'brush',
        lineDiagonal: true,
        eyedropperTarget: 'fg-fg',
        ...overrides,
    };
}

function makeRenderer(state: CanvasState, selected: Set<string> = new Set()): GridRenderer {
    let sel = selected;
    return {
        getSelectedCells: () => sel,
        setSelection: (s: Set<string>) => { sel = s; },
        clearSelection: () => { sel = new Set(); },
        setPreview: () => {},
        clearPreview: () => {},
        getRoomCells: () => new Set<string>(),
        setRoomCells: () => {},
    } as unknown as GridRenderer;
}

function makeCtx(state: CanvasState, overrides: Partial<AppState> = {}, selected?: Set<string>) {
    const appState = makeAppState(overrides);
    const renderer = makeRenderer(state, selected);
    return {
        state,
        undoStack: new UndoStack(),
        renderer,
        appState,
        modifiers: { shiftKey: false, altKey: false, ctrlKey: false },
    };
}

describe('selection flood uses index queue not shift', () => {
    it('magic wand finds large contiguous region without truncation', () => {
        const state = new CanvasState(20, 20);
        for (let y = 0; y < 10; y++) for (let x = 0; x < 10; x++) state.setCell(x, y, { char: '#', fg: [255, 255, 255], bg: [-1, -1, -1] });
        const ctx = makeCtx(state, { selectMode: 'magic' });
        const tool = new SelectionTool() as unknown as { magicSelectCells: (ctx: unknown, p: { x: number; y: number }) => Set<string> };
        const result = tool.magicSelectCells(ctx as never, { x: 0, y: 0 });
        expect(result.size).toBe(100);
    });

    it('color match finds exact region and color fuzzy respects thresholds', () => {
        const state = new CanvasState(5, 5);
        state.setCell(0, 0, { char: 'x', fg: [100, 100, 100], bg: [-1, -1, -1] });
        state.setCell(1, 0, { char: 'x', fg: [101, 101, 101], bg: [-1, -1, -1] });
        state.setCell(2, 0, { char: 'x', fg: [200, 200, 200], bg: [-1, -1, -1] });
        const ctxExact = makeCtx(state, { selectMode: 'color-match' });
        const tool = new SelectionTool() as unknown as { colorSelectCells: (ctx: unknown, p: never, f: boolean) => Set<string> };
        const exact = tool.colorSelectCells(ctxExact as never, { x: 0, y: 0 } as never, false);
        expect(exact.has('0,0')).toBe(true);
        expect(exact.has('1,0')).toBe(true);
        expect(exact.has('2,0')).toBe(false);
        const ctxFuzzy = makeCtx(state, { selectMode: 'color-fuzzy' });
        const fuzzy = tool.colorSelectCells(ctxFuzzy as never, { x: 0, y: 0 } as never, true);
        expect(fuzzy.has('0,0')).toBe(true);
    });

});

describe('fill flood performance and correctness', () => {
    it('fills enclosed room and fills outside when border open', () => {
        // Pinned convention: only the transparent marker is "empty" — an
        // opaque black bg counts as ink. The canvases below therefore start
        // transparent (initializeBlack=false) so open space is floodable.
        const state = new CanvasState(5, 5, false);
        for (let x = 0; x < 5; x++) { state.setCell(x, 0, { char: '#', fg: [255, 255, 255], bg: [-1, -1, -1] }); state.setCell(x, 4, { char: '#', fg: [255, 255, 255], bg: [-1, -1, -1] }); }
        for (let y = 0; y < 5; y++) { state.setCell(0, y, { char: '#', fg: [255, 255, 255], bg: [-1, -1, -1] }); state.setCell(4, y, { char: '#', fg: [255, 255, 255], bg: [-1, -1, -1] }); }
        const ctx = makeCtx(state, { fillMode: 'brush' });
        const tool = new FillTool() as unknown as { floodFill: (ctx: unknown, p: never) => Set<string> };
        const inside = tool.floodFill(ctx as never, { x: 2, y: 2 } as never);
        expect(inside.size).toBe(9);
        const outsideTool = new FillTool() as unknown as { getOutsideEmptyCells: (ctx: unknown) => Set<string> };
        const stateOpen = new CanvasState(5, 5, false);
        const ctxOpen = makeCtx(stateOpen);
        const outside = outsideTool.getOutsideEmptyCells(ctxOpen as never);
        expect(outside.size).toBe(25);
    });

});

describe('rectangle heavy mode draws heavy box characters', () => {
    it('light vs heavy produce different corner glyphs', () => {
        const state = new CanvasState(10, 10);
        const ctxLight = makeCtx(state, { rectMode: 'light' });
        const ctxHeavy = makeCtx(state, { rectMode: 'heavy' });
        const tool = new RectangleTool() as unknown as { getRectCells: (ctx: unknown, a: never, b: never) => { col: number; row: number; cell: { char: string } }[] };
        const light = tool.getRectCells(ctxLight as never, { x: 0, y: 0 } as never, { x: 2, y: 2 } as never);
        const heavy = tool.getRectCells(ctxHeavy as never, { x: 0, y: 0 } as never, { x: 2, y: 2 } as never);
        const lightCorner = light.find(c => c.col === 0 && c.row === 0)?.cell.char;
        const heavyCorner = heavy.find(c => c.col === 0 && c.row === 0)?.cell.char;
        expect(lightCorner).toBe(LIGHT_BOX.tl);
        expect(heavyCorner).toBe(HEAVY_BOX.tl);
        expect(lightCorner).not.toBe(heavyCorner);
    });

    it('oval heavy mode draws heavy characters', () => {
        const state = new CanvasState(10, 10);
        const ctx = makeCtx(state, { ovalMode: 'heavy' });
        const tool = new OvalTool() as unknown as { getOvalCells: (ctx: unknown, a: never, b: never) => { col: number; row: number; cell: { char: string } }[] };
        const cells = tool.getOvalCells(ctx as never, { x: 0, y: 0 } as never, { x: 4, y: 4 } as never);
        expect(cells.length).toBeGreaterThan(0);
        const hasHeavy = cells.some(c => Object.values(HEAVY_BOX).includes(c.cell.char));
        expect(hasHeavy).toBe(true);
    });
});

describe('line junction dead code removed and sorted keys correct', () => {
    it('diagonal line still bridges without gaps', () => {
        const tool = new LineTool() as unknown as { buildCells: (ctx: unknown, pts: { x: number; y: number }[]) => { col: number; row: number; cell: { char: string } }[] };
        const ctx = { appState: makeAppState({ lineMode: 'light', lineDiagonal: true }), state: new CanvasState(20, 20), undoStack: new UndoStack(), renderer: makeRenderer(new CanvasState(20, 20)), modifiers: { shiftKey: false, altKey: false, ctrlKey: false } } as unknown as never;
        const cells = tool.buildCells(ctx, [{ x: 0, y: 0 }, { x: 1, y: 1 }, { x: 2, y: 2 }]);
        expect(cells.length).toBe(3);
        for (const c of cells) expect(c.cell.char).not.toBe('');
    });

    it('orthogonal line uses box characters', () => {
        const tool = new LineTool() as unknown as { buildCells: (ctx: unknown, pts: { x: number; y: number }[]) => { col: number; row: number; cell: { char: string } }[] };
        const ctx = { appState: makeAppState({ lineMode: 'light', lineDiagonal: false }), state: new CanvasState(20, 20), undoStack: new UndoStack(), renderer: makeRenderer(new CanvasState(20, 20)), modifiers: { shiftKey: false, altKey: false, ctrlKey: false } } as unknown as never;
        const cells = tool.buildCells(ctx, [{ x: 0, y: 0 }, { x: 2, y: 0 }]);
        expect(cells.every(c => c.cell.char === LIGHT_BOX.h)).toBe(true);
    });
});

describe('rotate aspect uses measured metrics not hardcoded', () => {
    it('free rotation still produces preview cells', () => {
        const state = new CanvasState(6, 6);
        state.setCell(2, 2, { char: 'x', fg: [255, 255, 255], bg: [-1, -1, -1] });
        state.setCell(3, 2, { char: 'x', fg: [255, 255, 255], bg: [-1, -1, -1] });
        let preview: unknown = null;
        const renderer = {
            getSelectedCells: () => new Set(['2,2', '3,2']),
            setSelection: () => {},
            clearSelection: () => {},
            setPreview: (c: unknown) => { preview = c; },
            clearPreview: () => {},
        } as unknown as GridRenderer;
        const ctx = {
            state,
            undoStack: new UndoStack(),
            renderer,
            appState: makeAppState({ rotateMode: 'free' }),
            modifiers: { shiftKey: false, altKey: false, ctrlKey: false },
        };
        const tool = new RotateTool();
        tool.onMouseDown(ctx as never, { x: 2, y: 2 });
        tool.onDrag(ctx as never, { x: 2, y: 2 }, { x: 3, y: 3 });
        expect(preview).not.toBeNull();
        expect(Array.isArray(preview)).toBe(true);
        expect((preview as unknown[]).length).toBeGreaterThan(0);
    });
});

describe.each([GradientTool, FillTool].map(Tool => ({ name: Tool.name, Tool })))('$name selection', ({ Tool }) => {
    it.each([
        ['linear', 0.5],
        ['radial', Math.sqrt(0.3125)],
        ['diamond', 0.75],
        ['reflected', 0.5],
        ['conic', Math.atan2(10, 20) / (2 * Math.PI)],
        ['rings', Math.sqrt(0.3125)],
    ] as const)('%s uses the distant pointer origin across a disjoint selection', (gradientPattern, fraction) => {
        const state = new CanvasState(3, 1);
        const ctx = makeCtx(state, { gradientPattern, fillMode: 'gradient', gradientTarget: 'background' },
            new Set(['0,0', '2,0']));
        const tool = new Tool();
        const preview = vi.spyOn(ctx.renderer, 'setPreview');
        const start = { x: -20, y: -10 };
        const end = { x: 20, y: -10 };
        tool.onMouseDown(ctx, start);
        tool.onDrag(ctx, start, end);
        const cells = preview.mock.lastCall![0];
        expect(cells.map(c => c.col)).toEqual([0, 2]);
        const value = Math.round(255 * fraction);
        expect(cells[0].cell.bg).toEqual([value, value, value]);
        tool.onMouseUp(ctx, end);
        for (const { col, cell } of cells) expect(state.getCell(col, 0)).toEqual(cell);
        expect(state.getCell(1, 0)?.bg).toEqual([0, 0, 0]);
        expect(state.serverBounds).toEqual({ col: 0, row: 0, w: 3, h: 1 });
    });

    it.each(['foreground', 'background'] as const)('applies only the %s gradient on bright backgrounds', gradientTarget => {
        const state = new CanvasState(3, 1);
        const tile: Cell = { char: '#', fg: [12, 15, 20], bg: [225, 230, 242] };
        const blank = { ...tile, char: ' ' };
        state.setCell(0, 0, tile);
        state.setCell(1, 0, blank);
        state.setCell(2, 0, tile);
        const ctx = makeCtx(state, { fillMode: 'gradient', gradientTarget, gradientStops: [[200, 0, 0], [0, 160, 0]] }, new Set(['0,0', '1,0']));
        const preview = vi.spyOn(ctx.renderer, 'setPreview');
        const tool = new Tool();
        const start = { x: 0, y: 0 };
        const end = { x: 1, y: 0 };
        tool.onMouseDown(ctx, start);
        tool.onDrag(ctx, start, end);
        tool.onMouseUp(ctx, end);

        const [first, last] = ctx.appState.gradientStops;
        const expected = gradientTarget === 'foreground' ? { ...tile, fg: first } : { ...tile, bg: first };
        expect(state.getCell(0, 0)).toEqual(expected);
        expect(state.getCell(1, 0)).toEqual(gradientTarget === 'foreground' ? { ...blank, fg: last } : { ...blank, bg: last });
        expect(state.getCell(2, 0)).toEqual(tile);
        expect(preview.mock.lastCall?.[0]).toContainEqual({ col: 0, row: 0, cell: expected });
        expect(preview.mock.lastCall?.[2]).toEqual({ start, end });
    });
});

describe('map editor gestures', () => {
    const start = { x: 0, y: 0 };
    const end = { x: 1, y: 0 };
    const black: Cell = { char: ' ', fg: [30, 40, 50], bg: [0, 0, 0] };

    it('keeps a growing chain of lines in one undo step', () => {
        const state = new CanvasState(2, 1);
        state.setCell(0, 0, { ...black, char: 'a' });
        const ctx = makeCtx(state);
        ctx.undoStack.setCurrentState(state);
        const tool = new LineTool();
        tool.onMouseDown(ctx, start);
        tool.onDrag(ctx, start, end);
        tool.onMouseUp(ctx, end);
        tool.onDrag(ctx, end, { x: 3, y: 0 });
        tool.onMouseUp(ctx, { x: 3, y: 0 });
        tool.destroy(ctx);
        expect(ctx.undoStack.undo()?.getCell(0, 0)?.char).toBe('a');
    });

    it.each([BrushTool, EraserTool].map(Tool => ({ name: Tool.name, Tool })))('$name covers newly inserted cells on the left', ({ Tool }) => {
        const state = new CanvasState(2, 1);
        const ctx = makeCtx(state);
        state.setCell(-1, 0, { ...black, char: 'a' });
        const tool = new Tool();
        tool.onMouseDown(ctx, start);
        tool.onDrag(ctx, start, { x: -1, y: 0 });
        expect(state.getCell(0, 0)?.char).toBe(tool instanceof BrushTool ? ctx.appState.selectedChar : '');
    });

    it.each([RectangleTool, OvalTool].map(Tool => ({ name: Tool.name, Tool })))('$name grows to fit the constrained shape', ({ Tool }) => {
        const state = new CanvasState(4, 1);
        const ctx = makeCtx(state);
        ctx.modifiers.shiftKey = true;
        const tool = new Tool();
        tool.onMouseDown(ctx, start);
        tool.onMouseUp(ctx, { x: 3, y: 0 });
        expect(state.serverBounds.h).toBe(4);
        expect(state.getActiveLayer().cells[3].some(cell => cell.char)).toBe(true);
    });

    it.each(['move', 'flip'])('%s includes opaque black on a transparent layer', action => {
        const state = new CanvasState(3, 1);
        state.addLayer();
        state.setCell(0, 0, black);
        state.setCell(1, 0, { ...black, char: 'x' });
        const ctx = makeCtx(state);
        if (action === 'flip') new RotateTool().applyTransform(ctx, 'flip-h');
        else {
            const move = new MoveTool();
            move.onMouseDown(ctx, start);
            move.onMouseUp(ctx, end);
        }
        expect(state.getCell(1, 0)).toEqual(black);
    });

    it('starts a gradient fill at the pointer after growing left', () => {
        const state = new CanvasState(2, 1);
        state.addLayer();
        const ctx = makeCtx(state, { fillMode: 'gradient', gradientTarget: 'background' });
        const tool = new FillTool();
        tool.onMouseDown(ctx, { x: -1, y: 0 });
        tool.onMouseUp(ctx, end);
        expect(state.getCell(0, 0)?.bg).toEqual([0, 0, 0]);
        expect(state.getCell(1, 0)?.bg).toEqual([255, 255, 255]);
    });
});

describe('map editor color isolation', () => {
    const point = { x: 0, y: 0 };
    const tile: Cell = { char: 'X', fg: [22, 34, 56], bg: [245, 224, 200], overlay: { char: '+', fg: [91, 87, 34] } };

    it.each([GradientTool, FillTool].map(Tool => ({ name: Tool.name, Tool })))('$name colors only the overlay in overlay mode', ({ Tool }) => {
        const state = new CanvasState(1, 1);
        state.setCell(0, 0, tile);
        const ctx = makeCtx(state, { drawOverlay: true, fillMode: 'gradient', gradientTarget: 'both' }, new Set(['0,0']));
        const tool = new Tool();
        tool.onMouseDown(ctx, point);
        tool.onMouseUp(ctx, point);
        const cell = state.getCell(0, 0)!;
        expect(cell.overlay?.fg).not.toEqual(tile.overlay?.fg);
        expect(cell).toEqual({ ...tile, overlay: { ...tile.overlay, fg: cell.overlay?.fg } });
    });

    it('keeps pasted overlay colors independent of the source and clipboard', () => {
        const state = new CanvasState(1, 1);
        state.setCell(0, 0, tile);
        const ctx = makeCtx(state, { selectMode: 'single' });
        const selection = new SelectionTool();
        selection.onMouseDown(ctx, point);
        selection.onKeyDown(ctx, 'ctrl+c');
        state.getCell(0, 0)!.overlay!.fg[0] = 1;
        selection.onKeyDown(ctx, 'ctrl+v');
        expect(state.getCell(0, 0)).toEqual(tile);
        state.getCell(0, 0)!.overlay!.fg[0] = 2;
        selection.onKeyDown(ctx, 'ctrl+v');
        expect(state.getCell(0, 0)).toEqual(tile);
    });

    it('filling a selection from outside the canvas leaves the grid size alone', () => {
        const state = new CanvasState(1, 1);
        const ctx = makeCtx(state, {}, new Set(['0,0']));
        new FillTool().onMouseDown(ctx, { x: 5, y: 3 });
        expect(state.getCell(0, 0)?.char).toBe(ctx.appState.selectedChar);
        expect(state.serverBounds).toEqual({ col: 0, row: 0, w: 1, h: 1 });
    });

    it.each(['foreground', 'background', 'gradient'] as const)('repeating a %s fill adds no undo step', fillMode => {
        const state = new CanvasState(1, 1);
        state.setCell(0, 0, tile);
        const ctx = makeCtx(state, { fillMode }, new Set(['0,0']));
        const tool = new FillTool();
        for (let i = 0; i < 2; i++) {
            tool.onMouseDown(ctx, point);
            tool.onMouseUp(ctx, point);
        }
        expect(ctx.undoStack.depth).toBe(1);
    });
});

describe('map selection by color', () => {
    const mark: Cell = { char: 'x', fg: [160, 0, 0], bg: [255, 255, 255] };

    it.each(['magic', 'color-match', 'color-fuzzy'] as const)('%s distinguishes different glyph colors on white', selectMode => {
        const state = new CanvasState(2, 1);
        state.setCell(0, 0, mark);
        state.setCell(1, 0, { ...mark, fg: [0, 0, 180] });
        const ctx = makeCtx(state, { selectMode });
        new SelectionTool().onMouseDown(ctx, { x: 0, y: 0 });
        expect(ctx.renderer.getSelectedCells()).toEqual(new Set(['0,0']));
    });

    it.each(['magic', 'color-match', 'color-fuzzy'] as const)('%s follows overlays across different base tiles', selectMode => {
        const state = new CanvasState(3, 1);
        const overlay = { char: '+', fg: mark.fg };
        state.setCell(0, 0, { ...mark, overlay });
        state.setCell(1, 0, { ...mark, char: 'y', fg: [0, 0, 220], overlay });
        state.setCell(2, 0, mark);
        const ctx = makeCtx(state, { selectMode, drawOverlay: true });
        new SelectionTool().onMouseDown(ctx, { x: 0, y: 0 });
        expect(ctx.renderer.getSelectedCells()).toEqual(new Set(['0,0', '1,0']));
    });

    it('keeps transparent blanks separate from opaque black', () => {
        const state = new CanvasState(2, 1);
        state.addLayer();
        state.setCell(1, 0, { ...mark, char: '', bg: [0, 0, 0] });
        const ctx = makeCtx(state, { selectMode: 'color-match' });
        new SelectionTool().onMouseDown(ctx, { x: 1, y: 0 });
        expect(ctx.renderer.getSelectedCells()).toEqual(new Set(['1,0']));
    });
});

it('free rotation of a single tile leaves the grid and undo history intact', () => {
    const state = new CanvasState(1, 1);
    state.setCell(0, 0, { char: 'x', fg: [120, 80, 60], bg: [0, 0, 0] });
    const ctx = makeCtx(state, { rotateMode: 'free' });
    const tool = new RotateTool();
    tool.onMouseDown(ctx, { x: 1, y: 0 });
    tool.onMouseUp(ctx, { x: -1, y: 0 });
    expect(state.serverBounds).toEqual({ col: 0, row: 0, w: 1, h: 1 });
    expect(ctx.undoStack.canUndo()).toBe(false);
});

it('undo restores the entire eraser drag across the top edge', () => {
    const state = new CanvasState(1, 2);
    state.setCell(0, 0, { char: 'A', fg: [80, 90, 10], bg: [0, 0, 0] });
    const ctx = makeCtx(state);
    ctx.undoStack.setCurrentState(state);
    const tool = new EraserTool();
    tool.onMouseDown(ctx, { x: 0, y: 0 });
    tool.onDrag(ctx, { x: 0, y: 0 }, { x: 0, y: -2 });
    tool.onMouseUp(ctx, { x: 0, y: 0 });
    expect(state.height).toBe(4);
    const restored = ctx.undoStack.undo()!;
    expect(restored.height).toBe(2);
    expect(restored.getCell(0, 0)?.char).toBe('A');
});

it('canceling a line leaves later edits in the undo history', () => {
    const state = new CanvasState(3, 1);
    const ctx = makeCtx(state);
    ctx.undoStack.setCurrentState(state);
    const line = new LineTool();
    line.onMouseDown(ctx, { x: 0, y: 0 });
    line.onMouseDown(ctx, { x: 1, y: 0 });
    new BrushTool().onMouseDown(ctx, { x: 2, y: 0 });
    line.onKeyDown(ctx, 'Escape');
    expect(ctx.state.getCell(2, 0)?.char).toBe(ctx.appState.selectedChar);
    expect(ctx.undoStack.undo()?.getCell(1, 0)?.char).toBeTruthy();
    line.destroy(ctx);
});

describe('gradient geometry', () => {
    it.each([
        ['linear', 0, 0, 255],
        ['radial', 128, 128, 255],
        ['reflected', 128, 0, 255],
        ['diamond', 128, 128, 255],
        ['conic', 128, 64, 0],
        ['rings', 128, 128, 0],
    ] as const)('%s handles tiles behind, beside and beyond the drag', (gradientPattern, behind, beside, beyond) => {
        const state = new CanvasState(6, 2);
        const ctx = makeCtx(state, { gradientPattern, gradientTarget: 'background' });
        const tool = new GradientTool();
        tool.onMouseDown(ctx, { x: 1, y: 0 });
        tool.onMouseUp(ctx, { x: 3, y: 0 });
        expect(state.getCell(0, 0)?.bg[0]).toBe(behind);
        expect(state.getCell(1, 1)?.bg[0]).toBe(beside);
        expect(state.getCell(5, 0)?.bg[0]).toBe(beyond);
    });
});
