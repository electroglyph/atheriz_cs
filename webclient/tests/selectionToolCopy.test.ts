// @vitest-environment jsdom
import { describe, it, expect, afterEach } from 'vitest';
import { SelectionTool } from '../src/tools/SelectionTool';
import { encodeDocument, readDocument } from '../src/export/ansiDocument';
import { CanvasState } from '../src/state/CanvasState';
import { UndoStack } from '../src/state/UndoStack';
import { ToolContext } from '../src/tools/Tool';
import { CanvasController } from '../src/canvas/CanvasController';
import { ToolManager } from '../src/tools/ToolManager';
import { MoveTool } from '../src/tools/MoveTool';
import { GradientTool } from '../src/tools/GradientTool';
import { AppState, Cell } from '../src/types';
import { GridRenderer } from '../src/canvas/GridRenderer';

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
    selectMode: 'single',
    rotateMode: 'cw90',
    fillMode: 'brush',
    lineDiagonal: false,
    eyedropperTarget: 'fg-fg',
  };
}

function makeCtx(state: CanvasState): ToolContext {
  let selection = new Set<string>();
  const renderer = {
    getSelectedCells: () => selection,
    setSelection: (s: Set<string>) => { selection = s; },
    clearSelection: () => { selection = new Set(); },
    setPreview: () => {},
    clearPreview: () => {},
  } as unknown as GridRenderer;
  return {
    state,
    undoStack: new UndoStack(),
    renderer,
    appState: makeAppState(),
    modifiers: { shiftKey: false, altKey: false, ctrlKey: false },
  };
}

describe('SelectionTool copy across layers', () => {
  it('includes visible edges and active artwork in the same rectangle without copying hidden tiles', () => {
    const state = new CanvasState(4, 1, false);
    const source: Cell = { char: 'W', fg: [40, 50, 60], bg: [-1, -1, -1], italic: true,
      overlay: { char: '+', fg: [80, 90, 100] } };
    state.setCell(0, 0, source);
    state.addLayer();
    state.setCell(0, 0, { ...source, char: 'H' });
    state.setCell(1, 0, source);
    state.getActiveLayer().visible = false;
    state.addPasteLayer();
    const active = { ...source, char: 'A' };
    state.setCell(2, 0, active);
    const ctx = makeCtx(state);
    ctx.renderer.getRoomCells = () => new Set();
    ctx.appState.selectMode = 'rectangle';
    const select = new SelectionTool();
    try {
      select.onMouseDown(ctx, { x: 0, y: 0 });
      select.onMouseUp(ctx, { x: 3, y: 0 });
      select.onKeyDown(ctx, 'ctrl+c');
      select.onKeyDown(ctx, 'ctrl+v');
      expect(state.getCell(0, 0)).toEqual(source);
      expect(state.getCell(1, 0)?.char).toBe('');
      expect(state.getCell(2, 0)).toEqual(active);
      expect(select.getSelectedCells()).toEqual(new Set(['0,0', '1,0', '2,0']));
    } finally {
      select.destroy();
    }
  });

  it('copies the active-layer cell even when an upper layer shares the coordinate', () => {
    const state = new CanvasState(5, 5);
    state.addLayer('Content'); // becomes active layer 1
    state.setCell(1, 1, { char: 'X', fg: [255, 255, 255], bg: [0, 0, 0] }); // active layer

    // A layer ABOVE the active one shadows (1,1) with different content.
    state.addLayer('Top'); // becomes active layer 2
    state.setCell(1, 1, { char: 'Z', fg: [255, 255, 255], bg: [0, 0, 0] });
    // Make layer 1 (with 'X') active again.
    state.activeLayerIndex = 1;

    // Composite shows the upper layer's 'Z', but the active layer holds 'X'.
    expect(state.getCompositeCell(1, 1)!.char).toBe('Z');
    expect(state.getCell(1, 1)!.char).toBe('X');

    const ctx = makeCtx(state);

    // Select (1,1) on the active layer.
    const tool = new SelectionTool();
    tool.onMouseDown(ctx, { x: 1, y: 1 });
    expect(ctx.renderer.getSelectedCells().has('1,1')).toBe(true);

    tool.onKeyDown(ctx, 'ctrl+c');
    tool.onKeyDown(ctx, 'ctrl+v');

    // The pasted content must be the active layer's 'X', not the upper 'Z'.
    expect(ctx.state.getCompositeCell(1, 1)!.char).toBe('X');
  });
});

describe('tile clipboard shortcuts', () => {
  const selection = new Set(['0,0', '2,0']);
  const tile: Cell = {
    char: '╬', fg: [14, 23, 50], bg: [200, 184, 133], bold: true, underline: true, italic: true,
    overlay: { char: '+', fg: [190, 12, 27] },
  };
  let controller: CanvasController;
  let select: SelectionTool;

  function setup() {
    const state = new CanvasState(3, 1);
    state.setCell(0, 0, tile);
    state.setCell(1, 0, tile);
    state.setCell(2, 0, { char: ' ', fg: [1, 2, 3], bg: [-1, -1, -1] });
    const ctx = makeCtx(state);
    select = new SelectionTool();
    ctx.selectionSync = select;
    ctx.undoStack = new UndoStack(select);
    ctx.undoStack.setCurrentState(state);
    const tools = new ToolManager(ctx);
    tools.addTool('select', select);
    tools.addTool('move', new MoveTool());
    tools.addTool('gradient', new GradientTool());
    controller = new CanvasController(document.createElement('canvas'),
      { width: 10, height: 10, font: '10px monospace', advance: 10 }, tools);
    tools.onMouseDown({ x: 0, y: 0 });
    tools.updateModifiers(false, false, true);
    tools.onMouseDown({ x: 2, y: 0 });
    return ctx;
  }

  function shortcut(key: string, target: EventTarget = window) {
    const event = new KeyboardEvent('keydown', { key, ctrlKey: true, bubbles: true, cancelable: true });
    target.dispatchEvent(event);
    return event.defaultPrevented;
  }

  afterEach(() => {
    controller.destroy();
    select.destroy();
    document.body.replaceChildren();
  });

  it('keeps moving each paste after older undo entries are evicted', () => {
    const ctx = setup();
    shortcut('c');
    const move = new MoveTool();
    const start = { x: 0, y: 0 };
    const end = { x: 1, y: 0 };
    for (let i = 0; i < 70; i++) {
      shortcut('v');
      move.onMouseDown(ctx, start);
      move.onDrag(ctx, start, end);
      move.onMouseUp(ctx, end);
      expect(ctx.state.activeLayerIndex).toBe(i + 1);
      expect(ctx.state.getCell(1, 0)).toEqual(tile);
      expect(ctx.state.getCell(0, 0)?.char).toBe('');
    }
    expect(ctx.undoStack.undo()!.getCell(0, 0)).toEqual(tile);
    expect(select.getSelectedCells()).toEqual(selection);
    expect(ctx.undoStack.redo()!.getCell(1, 0)).toEqual(tile);
    expect(select.getSelectedCells()).toEqual(new Set(['1,0', '3,0']));
  });

  it('previews a copy over identical artwork and undoes the drop and growth together', () => {
    const ctx = setup();
    shortcut('c');
    const move = new MoveTool();
    const start = { x: 0, y: 0 };
    const end = { x: 1, y: 0 };
    let preview: Parameters<GridRenderer['setPreview']>[0] = [];
    ctx.renderer.setPreview = cells => { preview = cells; };
    move.onMouseDown(ctx, start);
    move.onMouseUp(ctx, start);
    move.onMouseDown(ctx, start);
    move.onDrag(ctx, start, end);
    expect(ctx.state.layers).toHaveLength(1);
    expect(preview.map(item => item.col)).toEqual([1, 3]);
    move.onMouseUp(ctx, end);
    expect(ctx.state.getCell(1, 0)).toEqual(tile);
    expect(ctx.state.getCell(3, 0)).toEqual(ctx.state.layers[0].cells[0][2]);
    expect(select.getSelectedCells()).toEqual(new Set(['1,0', '3,0']));
    for (const item of preview) expect(ctx.state.getCompositeCell(item.col, item.row)).toEqual(item.cell);
    const before = ctx.undoStack.undo()!;
    expect(before.layers).toHaveLength(1);
    expect(before.width).toBe(3);
    expect(select.getSelectedCells()).toEqual(selection);
    expect(ctx.undoStack.redo()?.getCell(1, 0)).toEqual(tile);
  });

  it.each(['redo', 'ANSI reload'])('keeps pasted artwork separate from rooms after %s', restore => {
    const ctx = setup();
    shortcut('c');
    shortcut('v');
    if (restore === 'redo') {
      ctx.undoStack.undo();
      ctx.state = ctx.undoStack.redo()!;
    } else {
      ctx.state = readDocument(encodeDocument(ctx.state))!.state;
    }
    ctx.renderer.getRoomCells = () => new Set(['0,0']);
    const moves: unknown[] = [];
    ctx.onCellsMoved = batch => moves.push(...batch);
    const move = new MoveTool();
    move.onMouseDown(ctx, { x: 0, y: 0 });
    move.onMouseUp(ctx, { x: 1, y: 0 });
    expect(ctx.state.layers).toHaveLength(2);
    expect(ctx.state.getCell(0, 0)?.char).toBe('');
    expect(ctx.state.getCell(1, 0)).toEqual(tile);
    expect(moves).toEqual([]);
  });

  it('moves the current layer after a layer switch and retains the clipboard', () => {
    const ctx = setup();
    shortcut('c');
    ctx.state.addLayer();
    ctx.state.setCell(0, 0, { ...tile, char: 'Z' });
    const move = new MoveTool();
    move.onMouseDown(ctx, { x: 0, y: 0 });
    move.onMouseUp(ctx, { x: 1, y: 0 });
    expect(ctx.state.layers).toHaveLength(2);
    expect(ctx.state.getCell(1, 0)?.char).toBe('Z');
    shortcut('v');
    expect(ctx.state.getCell(0, 0)).toEqual(tile);
  });

  it('moves a new selection normally while keeping the previous copy available for paste', () => {
    const ctx = setup();
    shortcut('c');
    select.setSelection(new Set(['1,0']));
    const move = new MoveTool();
    move.onMouseDown(ctx, { x: 1, y: 0 });
    move.onMouseUp(ctx, { x: 2, y: 0 });
    expect(ctx.state.layers).toHaveLength(1);
    expect(ctx.state.getCell(1, 0)?.char).toBe('');
    expect(ctx.state.getCell(2, 0)).toEqual(tile);
    shortcut('v');
    expect(select.getSelectedCells()).toEqual(selection);
  });

  it('copies a sparse selection in Move and pastes its original attributes in Gradient', () => {
    const ctx = setup();
    ctx.appState.activeToolId = 'move';
    expect(shortcut('c')).toBe(true);
    const source = ctx.state.getCell(0, 0)!;
    source.char = 'x';
    source.fg[1] = 0;
    source.bg[2] = 0;
    source.overlay!.fg[0] = 0;
    select.clearSelection(ctx);
    ctx.appState.activeToolId = 'gradient';
    expect(shortcut('v')).toBe(true);
    expect(ctx.state.getCell(0, 0)).toEqual(tile);
    expect(ctx.state.getCell(1, 0)?.char).toBe('');
    expect(ctx.state.getCell(2, 0)).toEqual(ctx.state.layers[0].cells[0][2]);
    expect(ctx.renderer.getSelectedCells()).toEqual(selection);
  });

  it('undo and redo remove and restore just the latest pasted layer', () => {
    const ctx = setup();
    shortcut('c');
    shortcut('v');
    const first = ctx.state.getActiveLayer().id;
    shortcut('v');
    const second = ctx.state.getActiveLayer().id;
    expect(ctx.undoStack.undo()?.getActiveLayer().id).toBe(first);
    const restored = ctx.undoStack.redo()!;
    expect(restored.getActiveLayer().id).toBe(second);
    expect(restored.getCell(0, 0)).toEqual(tile);
    expect(ctx.undoStack.depth).toBe(2);
  });

  it('avoids pasting an empty layer or stale artwork after copying only transparent cells', () => {
    const ctx = setup();
    shortcut('c');
    ctx.state.addPasteLayer();
    select.setSelection(new Set(['2,0']));
    expect(shortcut('c')).toBe(false);
    expect(shortcut('v')).toBe(false);
    expect(ctx.state.layers).toHaveLength(2);
  });

  it('keeps native clipboard shortcuts available when editing text or without tile data', () => {
    const ctx = setup();
    const input = document.createElement('textarea');
    document.body.append(input);
    expect(shortcut('c', input)).toBe(false);
    expect(shortcut('v')).toBe(false);
    select.clearSelection(ctx);
    expect(shortcut('c')).toBe(false);
    expect(ctx.state.layers).toHaveLength(1);
  });

  it('handles clipboard shortcuts while a tool mode dropdown has focus', () => {
    const ctx = setup();
    const mode = document.createElement('select');
    document.body.append(mode);
    mode.focus();
    expect(shortcut('c', mode)).toBe(true);
    expect(shortcut('v', mode)).toBe(true);
    expect(ctx.state.layers).toHaveLength(2);
  });
});
