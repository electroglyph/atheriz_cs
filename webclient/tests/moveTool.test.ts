import { describe, it, expect } from 'vitest';
import { MoveTool } from '../src/tools/MoveTool';
import { CanvasState } from '../src/state/CanvasState';
import { UndoStack } from '../src/state/UndoStack';
import { ToolContext } from '../src/tools/Tool';
import { AppState } from '../src/types';
import { GridRenderer } from '../src/canvas/GridRenderer';

function makeAppState(): AppState {
  return {
    activeToolId: 'move',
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
    selectMode: 'single',
    rotateMode: 'cw90',
    fillMode: 'brush',
    lineDiagonal: false,
    eyedropperTarget: 'fg-fg',
  };
}

describe('MoveTool operates on the correct layer', () => {
  it('previews the composited source and destination when moving a transparent layer', () => {
    const state = new CanvasState(5, 5);
    state.setCell(1, 1, { char: 'B', fg: [50, 50, 50], bg: [10, 20, 30] });
    state.setCell(2, 1, { char: '', fg: [50, 50, 50], bg: [30, 20, 10] });
    state.addLayer('foreground');
    state.setCell(1, 1, { char: 'A', fg: [255, 255, 255], bg: [-1, -1, -1] });
    let preview: Parameters<GridRenderer['setPreview']>[0] = [];
    const renderer = {
      getSelectedCells: () => new Set(['1,1']),
      setSelection: () => {},
      setPreview: (cells: typeof preview) => { preview = cells; },
      clearPreview: () => {},
    } as unknown as GridRenderer;
    const ctx: ToolContext = {
      state, undoStack: new UndoStack(), renderer, appState: makeAppState(),
      modifiers: { shiftKey: false, altKey: false, ctrlKey: false },
    };
    const tool = new MoveTool();
    tool.onMouseDown(ctx, { x: 1, y: 1 });
    tool.onDrag(ctx, { x: 1, y: 1 }, { x: 2, y: 1 });
    expect(preview.map(({ cell }) => cell.char)).toEqual(['B', 'A']);
    tool.onMouseUp(ctx, { x: 2, y: 1 });
    expect(preview.map(({ col, row }) => state.getCompositeCell(col, row))).toEqual(preview.map(({ cell }) => cell));
  });

  it('matches the drop at the storage cap after inserting rows at the top', () => {
    const state = new CanvasState(CanvasState.MAX_DIMENSION, 3);
    const edge = state.width - 1;
    state.setCell(edge - 1, 0, { char: 'A', fg: [255, 255, 255], bg: [0, 0, 0] });
    state.setCell(edge, 0, { char: 'B', fg: [255, 255, 255], bg: [0, 0, 0] });
    let selection = new Set([`${edge - 1},0`, `${edge},0`]);
    let preview: Parameters<GridRenderer['setPreview']>[0] = [];
    let outline: Parameters<GridRenderer['setPreview']>[1];
    const renderer = {
      getSelectedCells: () => selection,
      setSelection: (cells: Set<string>) => { selection = cells; },
      setPreview: (...[cells, move]: Parameters<GridRenderer['setPreview']>) => { preview = cells; outline = move; },
      clearPreview: () => {},
    } as unknown as GridRenderer;
    const ctx: ToolContext = {
      state, undoStack: new UndoStack(), renderer, appState: makeAppState(),
      modifiers: { shiftKey: false, altKey: false, ctrlKey: false },
    };
    const tool = new MoveTool();
    const start = { x: edge - 1, y: 0 };
    const end = { x: edge, y: -1 };
    tool.onMouseDown(ctx, start);
    tool.onDrag(ctx, start, end);
    expect(outline?.selection).toEqual(new Set([`${edge},-1`]));
    expect(preview.filter(({ cell }) => cell.char).map(({ cell }) => cell.char)).toEqual(['A']);
    tool.onMouseUp(ctx, end);
    expect(selection).toEqual(new Set([`${edge},0`]));
    expect(preview.map(({ col, row }) => state.getCompositeCell(col, row + 1))).toEqual(preview.map(({ cell }) => cell));
    expect(state.serverBounds).toEqual({ ...outline?.bounds, row: 0 });
    expect(ctx.undoStack.depth).toBe(1);
  });

  it('moves content on the active layer', () => {
    const state = new CanvasState(5, 5);
    state.addLayer('foreground'); // becomes active layer 1
    state.setCell(1, 1, { char: 'A', fg: [255, 255, 255], bg: [0, 0, 0] });

    // Selection built from the active layer points at (1,1).
    let selection = new Set(['1,1']);
    const renderer = {
      getSelectedCells: () => selection,
      getRoomCells: () => new Set<string>(),
      setSelection: (s: Set<string>) => { selection = s; },
      clearSelection: () => { selection = new Set(); },
      setPreview: () => {},
      clearPreview: () => {},
    } as unknown as GridRenderer;

    const ctx: ToolContext = {
      state,
      undoStack: new UndoStack(),
      renderer,
      appState: makeAppState(),
      modifiers: { shiftKey: false, altKey: false, ctrlKey: false },
    };

    const tool = new MoveTool();
    tool.onMouseDown(ctx, { x: 1, y: 1 });
    tool.onMouseUp(ctx, { x: 2, y: 1 });

    // The 'A' on the active layer should now be at (2,1), origin cleared.
    const comp = state.getCompositeCell(2, 1)!;
    expect(comp.char).toBe('A');
    expect(state.getCompositeCell(1, 1)!.char).toBe('');
  });

  it('does not move content on a non-active layer when the active layer is empty', () => {
    const state = new CanvasState(5, 5);
    // Content lives on the background layer (index 0).
    state.setCell(1, 1, { char: 'A', fg: [255, 255, 255], bg: [0, 0, 0] });

    // A different (upper) layer is active; it contains no content.
    state.addLayer('foreground'); // becomes active layer 1

    let selection = new Set(['1,1']);
    const renderer = {
      getSelectedCells: () => selection,
      getRoomCells: () => new Set<string>(),
      setSelection: (s: Set<string>) => { selection = s; },
      clearSelection: () => { selection = new Set(); },
      setPreview: () => {},
      clearPreview: () => {},
    } as unknown as GridRenderer;

    const ctx: ToolContext = {
      state,
      undoStack: new UndoStack(),
      renderer,
      appState: makeAppState(),
      modifiers: { shiftKey: false, altKey: false, ctrlKey: false },
    };

    const tool = new MoveTool();
    tool.onMouseDown(ctx, { x: 1, y: 1 });
    tool.onMouseUp(ctx, { x: 2, y: 1 });

    // Selection points at a cell that is only on the non-active layer, so
    // nothing on the active layer moves.
    expect(state.getCompositeCell(1, 1)!.char).toBe('A');
  });

  it('reports moved cells through onCellsMoved', () => {
    const state = new CanvasState(5, 5);
    state.addLayer('foreground');
    state.setCell(1, 1, { char: 'A', fg: [255, 255, 255], bg: [0, 0, 0] });
    state.setCell(2, 1, { char: 'B', fg: [255, 255, 255], bg: [0, 0, 0] });

    let selection = new Set(['1,1', '2,1']);
    const renderer = {
      getSelectedCells: () => selection,
      getRoomCells: () => new Set<string>(),
      setSelection: (s: Set<string>) => { selection = s; },
      clearSelection: () => { selection = new Set(); },
      setPreview: () => {},
      clearPreview: () => {},
    } as unknown as GridRenderer;

    const moved: { fromCol: number; fromRow: number; toCol: number; toRow: number }[] = [];
    const ctx: ToolContext = {
      state,
      undoStack: new UndoStack(),
      renderer,
      appState: makeAppState(),
      modifiers: { shiftKey: false, altKey: false, ctrlKey: false },
      onCellsMoved: (m) => moved.push(...m),
    };

    const tool = new MoveTool();
    tool.onMouseDown(ctx, { x: 1, y: 1 });
    tool.onMouseUp(ctx, { x: 3, y: 2 });

    expect(moved).toEqual([
      { fromCol: 1, fromRow: 1, toCol: 3, toRow: 2 },
      { fromCol: 2, fromRow: 1, toCol: 4, toRow: 2 },
    ]);
  });

  it('reports empty selected cells so glyph-less rooms move with the selection', () => {
    const state = new CanvasState(5, 5);
    state.addLayer('foreground');
    state.setCell(1, 1, { char: '#', fg: [255, 255, 255], bg: [0, 0, 0] });
    // (2,1) is a selected but completely empty room cell

    let selection = new Set(['1,1', '2,1']);
    const renderer = {
      getSelectedCells: () => selection,
      getRoomCells: () => new Set<string>(),
      setSelection: (s: Set<string>) => { selection = s; },
      clearSelection: () => { selection = new Set(); },
      setPreview: () => {},
      clearPreview: () => {},
    } as unknown as GridRenderer;

    const moved: { fromCol: number; fromRow: number; toCol: number; toRow: number }[] = [];
    const ctx: ToolContext = {
      state,
      undoStack: new UndoStack(),
      renderer,
      appState: makeAppState(),
      modifiers: { shiftKey: false, altKey: false, ctrlKey: false },
      onCellsMoved: (m) => moved.push(...m),
    };

    const tool = new MoveTool();
    tool.onMouseDown(ctx, { x: 1, y: 1 });
    tool.onMouseUp(ctx, { x: 3, y: 1 });

    expect(moved).toEqual([
      { fromCol: 1, fromRow: 1, toCol: 3, toRow: 1 },
      { fromCol: 2, fromRow: 1, toCol: 4, toRow: 1 },
    ]);
  });
});
