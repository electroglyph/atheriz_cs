// @vitest-environment jsdom
import { describe, it, expect } from 'vitest';
import { MoveTool } from '../src/tools/MoveTool';
import { SelectionTool } from '../src/tools/SelectionTool';
import { CanvasState } from '../src/state/CanvasState';
import { ToolContext } from '../src/tools/Tool';
import { AppState, Cell } from '../src/types';
import { GridRenderer } from '../src/canvas/GridRenderer';
import { UndoStack } from '../src/state/UndoStack';

function makeAppState(): AppState {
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
    lineDiagonal: false,
    eyedropperTarget: 'fg-fg',
  };
}

describe('SelectionTool fits area selections', () => {
  it.each(['rectangle', 'lasso'] as const)('%s fits the art and the move lands where it was previewed', (selectMode) => {
    const state = new CanvasState(10, 10);
    const bounds = { col: 1, row: 1, w: 7, h: 7 };
    state.setServerBounds(bounds);
    const ink: Cell = { char: 'X', fg: [40, 50, 60], bg: [0, 0, 0] };
    for (const row of [2, 3]) {
      state.setCell(2, row, ink);
      state.setCell(3, row, ink);
    }

    let outline = new Set<string>();
    let preview: { col: number; row: number; cell: Cell }[] = [];
    let previewSelection: Set<string> | undefined;
    const renderer = {
      getSelectedCells: () => outline,
      getRoomCells: () => new Set<string>(),
      setSelection: (cells: Set<string>) => { outline = cells; },
      clearSelection: () => { outline = new Set(); },
      setPreview: (...[cells, move]: Parameters<GridRenderer['setPreview']>) => {
        preview = cells;
        previewSelection = move?.selection;
      },
      clearPreview: () => {},
    } as unknown as GridRenderer;
    const selection = new SelectionTool();
    const ctx: ToolContext = {
      state, renderer, selectionSync: selection, undoStack: new UndoStack(),
      appState: { ...makeAppState(), selectMode },
      modifiers: { shiftKey: false, altKey: false, ctrlKey: false },
    };
    const start = { x: 0, y: 0 };
    const end = { x: 5, y: 5 };
    selection.onMouseDown(ctx, start);
    if (selectMode === 'lasso') {
      const topRight = { x: 5, y: 0 };
      selection.onDrag(ctx, start, topRight);
      selection.onDrag(ctx, topRight, end);
      selection.onDrag(ctx, end, { x: 0, y: 5 });
      selection.onMouseUp(ctx, start);
    } else {
      selection.onDrag(ctx, start, end);
      selection.onMouseUp(ctx, end);
    }
    expect(selection.getSelectedCells()).toEqual(new Set(['2,2', '3,2', '2,3', '3,3']));

    const move = new MoveTool();
    const grab = { x: 2, y: 2 };
    const drop = { x: 6, y: 6 };
    move.onMouseDown(ctx, grab);
    move.onDrag(ctx, grab, drop);
    const destination = new Set(['6,6', '7,6', '6,7', '7,7']);
    expect(previewSelection).toEqual(destination);
    move.onMouseUp(ctx, drop);

    expect(selection.getSelectedCells()).toEqual(destination);
    expect(state.serverBounds).toEqual(bounds);
    for (const { col, row, cell } of preview) {
      expect(state.getCompositeCell(col, row)).toEqual(cell);
    }
    selection.destroy();
  });

  it('retains glyph-less room cells', () => {
    const state = new CanvasState(4, 4);
    // every cell is empty; only (1,1) is a room
    const roomCells = new Set(['1,1']);
    let selection: Set<string> = new Set();
    const renderer = {
      getSelectedCells: () => selection,
      setSelection: (s: Set<string>) => { selection = s; },
      clearSelection: () => { selection = new Set(); },
      setPreview: () => {},
      clearPreview: () => {},
      getRoomCells: () => roomCells,
    } as unknown as GridRenderer;

    const ctx: ToolContext = {
      state,
      undoStack: null as never,
      renderer,
      appState: makeAppState(),
      modifiers: { shiftKey: false, altKey: false, ctrlKey: false },
    };

    const tool = new SelectionTool();
    tool.onMouseDown(ctx, { x: 0, y: 0 });
    tool.onMouseUp(ctx, { x: 2, y: 2 });

    expect(selection).toEqual(new Set(['1,1']));
    tool.destroy();
  });

  it('allows a wholly blank rectangle to be selected', () => {
    const state = new CanvasState(4, 4);
    const roomCells = new Set<string>();
    let selection: Set<string> = new Set();
    const renderer = {
      getSelectedCells: () => selection,
      setSelection: (s: Set<string>) => { selection = s; },
      clearSelection: () => { selection = new Set(); },
      setPreview: () => {},
      clearPreview: () => {},
      getRoomCells: () => roomCells,
    } as unknown as GridRenderer;

    const ctx: ToolContext = {
      state,
      undoStack: null as never,
      renderer,
      appState: makeAppState(),
      modifiers: { shiftKey: false, altKey: false, ctrlKey: false },
    };

    const tool = new SelectionTool();
    tool.onMouseDown(ctx, { x: 0, y: 0 });
    tool.onMouseUp(ctx, { x: 2, y: 2 });

    expect(selection).toEqual(new Set(['0,0', '1,0', '2,0', '0,1', '1,1', '2,1', '0,2', '1,2', '2,2']));
    tool.destroy();
  });
});
