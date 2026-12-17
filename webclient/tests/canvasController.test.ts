// @ts-nocheck
// @vitest-environment jsdom
import { describe, it, expect, vi, beforeEach } from 'vitest';
import { CanvasController } from '../src/canvas/CanvasController';
import { ToolManager } from '../src/tools/ToolManager';
import { ToolContext } from '../src/tools/Tool';
import { CanvasState } from '../src/state/CanvasState';
import { UndoStack } from '../src/state/UndoStack';
import { GridRenderer } from '../src/canvas/GridRenderer';
import { AppState } from '../src/types';
import { CellMetrics } from '../src/utils/fontMetrics';

const metrics: CellMetrics = { width: 10, height: 10, font: '10px monospace' };

function makeAppState(): AppState {
  return {
    activeToolId: 'brush',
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

function makeCanvasDom() {
  const canvas = document.createElement('canvas');
  const bounds = { left: 0, top: 0, right: 100, bottom: 100, width: 100, height: 100 };
  vi.spyOn(canvas, 'getBoundingClientRect').mockReturnValue(bounds as unknown as DOMRect);
  return canvas;
}

beforeEach(() => {
  vi.restoreAllMocks();
});

describe('CanvasController tears down its global listeners', () => {
  it('exposes a destroy() that removes its global listeners', () => {
    const canvas = makeCanvasDom();
    const state = new CanvasState(10, 10);
    const tm = new ToolManager(makeContext(state));

    const controller = new CanvasController(canvas, metrics, tm);

    // Proper API surface: destroy() exists so re-creation doesn't leak handlers.
    expect(typeof (controller as any).destroy).toBe('function');

    const winRemove = vi.spyOn(window, 'removeEventListener');
    const canvasRemove = vi.spyOn(canvas, 'removeEventListener');
    (controller as any).destroy();

    for (const event of ['mousemove', 'mouseup', 'keydown']) {
      expect(winRemove).toHaveBeenCalledWith(event, expect.any(Function));
    }
    for (const event of ['mousedown', 'contextmenu']) {
      expect(canvasRemove).toHaveBeenCalledWith(event, expect.any(Function));
    }
  });

  it('does not react to input after destroy()', () => {
    const canvas = makeCanvasDom();
    const state = new CanvasState(10, 10);
    const tm = new ToolManager(makeContext(state));
    const controller = new CanvasController(canvas, metrics, tm);
    (controller as any).destroy();

    // A mousedown/pointer/key after teardown must not reach the tool manager.
    canvas.dispatchEvent(new MouseEvent('mousedown', { button: 0, clientX: 55, clientY: 55 }));
    window.dispatchEvent(new MouseEvent('mousemove', { clientX: 60, clientY: 60 }));
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Delete' }));

    const active = state.getActiveLayer();
    expect(active.cells.flat().every(c => c.char === '')).toBe(true);
  });
});

describe('strokes are clipped at the canvas edge', () => {
  it('does not paint cells outside the grid while dragging', () => {
    const canvas = makeCanvasDom();
    const state = new CanvasState(10, 10);
    const tm = new ToolManager(makeContext(state));

    new CanvasController(canvas, metrics, tm);

    // start inside at cell (5,5)
    canvas.dispatchEvent(new MouseEvent('mousedown', { button: 0, clientX: 55, clientY: 55 }));
    // drag far outside the right edge (way beyond col 9)
    window.dispatchEvent(new MouseEvent('mousemove', { clientX: 50000, clientY: 55 }));
    window.dispatchEvent(new MouseEvent('mouseup', { button: 0, clientX: 50000, clientY: 55 }));

    const active = state.getActiveLayer();
    // Proper behavior: no overflow cells written outside the grid.
    expect(active.overflowCells ? active.overflowCells.size : 0).toBe(0);
  });

  it('no longer keeps painting after the pointer leaves the canvas mid-drag', () => {
    const canvas = makeCanvasDom();
    const state = new CanvasState(10, 10);
    const tm = new ToolManager(makeContext(state));

    new CanvasController(canvas, metrics, tm);

    canvas.dispatchEvent(new MouseEvent('mousedown', { button: 0, clientX: 55, clientY: 55 }));
    window.dispatchEvent(new MouseEvent('mousemove', { clientX: 50000, clientY: 50000 }));

    // Because the pointer has left the canvas while dragging, no extra cells
    // may end up stored in the overflow map.
    const active = state.getActiveLayer();
    expect(active.overflowCells ? active.overflowCells.size : 0).toBe(0);
  });

  it('clips an off-canvas drag at the last valid cell instead of painting nothing', () => {
    const canvas = makeCanvasDom();
    const state = new CanvasState(10, 10);
    const tm = new ToolManager(makeContext(state));

    new CanvasController(canvas, metrics, tm);

    // start inside at cell (5,5), drag far past the right/bottom edges
    canvas.dispatchEvent(new MouseEvent('mousedown', { button: 0, clientX: 55, clientY: 55 }));
    window.dispatchEvent(new MouseEvent('mousemove', { clientX: 50000, clientY: 50000 }));

    const active = state.getActiveLayer();
    const boundary = active.cells[9][9];
    // The stroke should have clipped at the grid edge, painting the corner cell.
    expect(boundary.char).toBe('x');
    expect(active.overflowCells ? active.overflowCells.size : 0).toBe(0);
  });

  it('clamps coordinates that go past the top/left edges to the origin', () => {
    const canvas = makeCanvasDom();
    const state = new CanvasState(10, 10);
    const tm = new ToolManager(makeContext(state));

    new CanvasController(canvas, metrics, tm);

    canvas.dispatchEvent(new MouseEvent('mousedown', { button: 0, clientX: 55, clientY: 55 }));
    window.dispatchEvent(new MouseEvent('mousemove', { clientX: -50000, clientY: -50000 }));

    const active = state.getActiveLayer();
    const origin = active.cells[0][0];
    expect(origin.char).toBe('x');
    expect(active.overflowCells ? active.overflowCells.size : 0).toBe(0);
  });
});

describe('clicks outside the violet grid still paint', () => {
  it('paints a margin click and expands the server bounds to cover it', () => {
    const canvas = makeCanvasDom();
    const state = new CanvasState(10, 10);
    state.setServerBounds({ col: 2, row: 2, w: 4, h: 4 });
    const tm = new ToolManager(makeContext(state));

    new CanvasController(canvas, metrics, tm);

    // client (5,5) -> cell (0,0): outside the violet grid but inside the
    // viewport. The controller must pass viewport coords through untouched
    // (no bounds filtering); the brush then grows the grid to the stroke.
    canvas.dispatchEvent(new MouseEvent('mousedown', { button: 0, clientX: 5, clientY: 5 }));
    window.dispatchEvent(new MouseEvent('mouseup', { button: 0, clientX: 5, clientY: 5 }));

    expect(state.getActiveLayer().cells[0][0].char).toBe('x');
    expect(state.serverBounds.col).toBe(0);
    expect(state.serverBounds.row).toBe(0);
  });
});

function makeContext(state: CanvasState): ToolContext {
  const undoStack = new UndoStack();
  const renderer = { setPreview: () => {}, clearPreview: () => {} } as unknown as GridRenderer;
  const appState = makeAppState();
  return { state, undoStack, renderer, appState, modifiers: { shiftKey: false, altKey: false, ctrlKey: false } };
}

describe('CanvasController state inset', () => {
  it('subtracts the view inset so margin clicks land outside storage', () => {
    const canvas = makeCanvasDom();
    const state = new CanvasState(10, 10);
    const tm = new ToolManager(makeContext(state));
    const controller = new CanvasController(canvas, metrics, tm);
    controller.setStateOffset(128, 128);

    const seen: Array<{ x: number; y: number }> = [];
    tm.onMouseDown = ((cell: { x: number; y: number }) => { seen.push(cell); }) as never;
    // Element cell (5,5) minus the inset: deep in the drawable margin.
    canvas.dispatchEvent(new MouseEvent('mousedown', { button: 0, clientX: 55, clientY: 55 }));

    expect(seen).toEqual([{ x: 5 - 128, y: 5 - 128 }]);
  });

  it('paints through the inset onto the state origin', () => {
    const canvas = makeCanvasDom();
    const state = new CanvasState(10, 10);
    const tm = new ToolManager(makeContext(state));
    const controller = new CanvasController(canvas, metrics, tm);
    controller.setStateOffset(5, 5);

    // Element cell (5,5) is state (0,0): the brush paints the origin.
    canvas.dispatchEvent(new MouseEvent('mousedown', { button: 0, clientX: 55, clientY: 55 }));
    window.dispatchEvent(new MouseEvent('mouseup', { button: 0, clientX: 55, clientY: 55 }));

    expect(state.getActiveLayer().cells[0][0].char).toBe('x');
  });

  it('clamps to the element before shifting, never past it', () => {
    const canvas = makeCanvasDom();
    const state = new CanvasState(10, 10);
    const tm = new ToolManager(makeContext(state));
    const controller = new CanvasController(canvas, metrics, tm);
    controller.setStateOffset(5, 5);

    const seen: Array<{ x: number; y: number }> = [];
    tm.onMouseDown = ((cell: { x: number; y: number }) => { seen.push(cell); }) as never;
    // 100px element = 10 cells: clamped to element cell (9,9), then shifted.
    canvas.dispatchEvent(new MouseEvent('mousedown', { button: 0, clientX: 50000, clientY: 50000 }));

    expect(seen).toEqual([{ x: 4, y: 4 }]);
  });

  it('sanitizes a garbage inset back to zero', () => {
    const canvas = makeCanvasDom();
    const state = new CanvasState(10, 10);
    const tm = new ToolManager(makeContext(state));
    const controller = new CanvasController(canvas, metrics, tm);
    controller.setStateOffset(NaN, -3);

    const seen: Array<{ x: number; y: number }> = [];
    tm.onMouseDown = ((cell: { x: number; y: number }) => { seen.push(cell); }) as never;
    canvas.dispatchEvent(new MouseEvent('mousedown', { button: 0, clientX: 55, clientY: 55 }));

    expect(seen).toEqual([{ x: 5, y: 5 }]);
  });
});
describe('brush cursor on the canvas', () => {
  function mountBrush() {
    const canvas = makeCanvasDom();
    document.body.append(canvas);
    const state = new CanvasState(10, 10);
    const ctx = makeContext(state);
    ctx.renderer = new GridRenderer(canvas, state, metrics, 1);
    const controller = new CanvasController(canvas, metrics, new ToolManager(ctx));
    const surface = canvas.getContext('2d')!;
    const pixel = (x: number, y: number) => Array.from(surface.getImageData(x, y, 1, 1).data);
    const send = (type: string, x: number) => canvas.dispatchEvent(new MouseEvent(type, {
      bubbles: true, clientX: x, clientY: 45,
    }));
    return { ctx, pixel, send, dispose: () => { controller.destroy(); canvas.remove(); } };
  }

  it('outlines the hovered tile in white without editing the map', () => {
    const { ctx, pixel, send, dispose } = mountBrush();
    try {
      const before = pixel(40, 45);
      send('mousemove', 45);
      expect(pixel(40, 45)).toEqual([255, 255, 255, 255]);
      expect(ctx.state.getCell(4, 4)?.char).toBe('');
      expect(ctx.undoStack.canUndo()).toBe(false);
      send('mouseleave', 45);
      expect(pixel(40, 45)).toEqual(before);
    } finally { dispose(); }
  });

  it('moves the outline with the drag and leaves the painted tiles behind', () => {
    const { ctx, pixel, send, dispose } = mountBrush();
    try {
      send('mousedown', 45);
      send('mousemove', 65);
      expect(pixel(40, 45)).not.toEqual(pixel(60, 45));
      expect(pixel(60, 45)).toEqual([255, 255, 255, 255]);
      send('mouseup', 65);
      send('mouseleave', 65);
      expect(pixel(40, 45)).toEqual(pixel(60, 45));
      expect(ctx.state.getCell(6, 4)?.char).toBe(ctx.appState.selectedChar);
    } finally { dispose(); }
  });
});
