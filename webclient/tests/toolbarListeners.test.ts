// @ts-nocheck
// @vitest-environment jsdom
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import editorHtml from '../index.html?raw';
import { GridRenderer } from '../src/canvas/GridRenderer';
import { CanvasState } from '../src/state/CanvasState';
import { Toolbar } from '../src/ui/Toolbar';
import { UndoStack } from '../src/state/UndoStack';
import { GradientTool } from '../src/tools/GradientTool';
import { SelectionTool } from '../src/tools/SelectionTool';
import { ToolManager } from '../src/tools/ToolManager';
import { AppState, RectMode, OvalMode, LineMode, GradientTarget, TypeStyle, SelectMode, RotateMode, FillMode, EyedropperTarget } from '../src/types';

const TOOL_IDS = [
  'tool-brush', 'tool-erase', 'tool-type', 'tool-text', 'tool-rect',
  'tool-oval', 'tool-line', 'tool-gradient', 'tool-fill', 'tool-eyedropper',
  'tool-select', 'tool-move', 'tool-rotate',
];

const SELECT_IDS = [
  'type-style-select', 'rect-mode-select', 'oval-mode-select', 'line-mode-select',
  'gradient-target-select', 'fill-mode-select', 'eyedropper-target-select',
  'select-mode-select', 'rotate-mode-select', 'font-select',
];

function makeAppState(): AppState {
  return {
    activeToolId: 'brush',
    rectMode: 'stroke' as RectMode,
    ovalMode: 'stroke' as OvalMode,
    lineMode: 'normal' as LineMode,
    gradientTarget: 'background' as GradientTarget,
    typeStyle: 'normal' as TypeStyle,
    selectedChar: '█',
    fgColor: [255, 255, 255],
    bgColor: [0, 0, 0],
    fontFamily: 'Unifont',
    gradientStops: [[0, 0, 0], [255, 255, 255]],
    selectMode: 'rect' as SelectMode,
    rotateMode: 'free' as RotateMode,
    fillMode: 'all' as FillMode,
    lineDiagonal: false,
    eyedropperTarget: 'fg' as EyedropperTarget,
  };
}

function setupDom() {
  const els: Record<string, HTMLElement> = {};
  for (const id of TOOL_IDS) {
    const el = document.createElement('button');
    el.id = id;
    document.body.appendChild(el);
    els[id] = el;
  }
  for (const id of SELECT_IDS) {
    const el = document.createElement('select');
    el.id = id;
    document.body.appendChild(el);
    els[id] = el;
  }
  for (const id of ['btn-undo', 'btn-redo', 'btn-export']) {
    const el = document.createElement('button');
    el.id = id;
    document.body.appendChild(el);
    els[id] = el;
  }
  return els;
}

describe('Toolbar window keydown listener lifecycle', () => {
  let els: Record<string, HTMLElement>;
  let removeSpy: ReturnType<typeof vi.spyOn>;

  beforeEach(() => {
    els = setupDom();
    removeSpy = vi.spyOn(window, 'removeEventListener');
  });

  afterEach(() => {
    document.body.innerHTML = '';
    vi.restoreAllMocks();
  });

  it('removes its window keydown listener on destroy()', () => {
    const toolbar = new Toolbar(
      makeAppState(),
      new UndoStack(),
      () => {},
      () => {},
      () => {},
    );

    toolbar.destroy();

    const keydownRemovals = removeSpy.mock.calls.filter((call) => call[0] === 'keydown');
    expect(keydownRemovals.length).toBe(1);
  });
});

describe('Map editor gradient selection', () => {
  let toolbar: Toolbar;
  let selection: SelectionTool;
  let tools: ToolManager;
  let renderer: GridRenderer;
  let state: CanvasState;
  const left = { x: 0, y: 0 };
  const right = { x: 2, y: 0 };
  const originalColor = [40, 50, 60];
  const stops = [[240, 80, 40], [40, 90, 210]];

  beforeEach(() => {
    document.body.innerHTML = new DOMParser().parseFromString(editorHtml, 'text/html').body.innerHTML;
    state = new CanvasState(3, 1, false);
    for (let col = 0; col < state.width; col++) {
      state.setCell(col, 0, { char: 'X', fg: originalColor, bg: [-1, -1, -1] });
    }
    const appState = { ...makeAppState(), selectMode: 'single', gradientTarget: 'foreground', gradientStops: stops };
    const undoStack = new UndoStack();
    renderer = new GridRenderer(document.createElement('canvas'), state, {
      width: 8, height: 16, font: '16px monospace', advance: 8,
    });
    selection = new SelectionTool();
    tools = new ToolManager({
      state, renderer, undoStack, appState,
      modifiers: { shiftKey: false, altKey: false, ctrlKey: false },
    });
    tools.addTool('select', selection);
    tools.addTool('gradient', new GradientTool());
    toolbar = new Toolbar(appState, undoStack, () => {}, () => {}, () => {});
    toolbar.clearSelectionCallback = () => selection.clearSelection();
    document.getElementById('tool-select').click();
    tools.onMouseDown(left);
    tools.onMouseUp(left);
    tools.updateModifiers(false, false, true);
    tools.onMouseDown(right);
    tools.onMouseUp(right);
    tools.updateModifiers(false, false, false);
  });

  afterEach(() => {
    toolbar.destroy();
    selection.destroy();
    vi.restoreAllMocks();
    document.body.replaceChildren();
  });

  it('keeps the selection outline when clicking Gradient', () => {
    document.getElementById('tool-gradient').click();
    expect(renderer.getSelectedCells()).toEqual(new Set(['0,0', '2,0']));
  });

  it('previews the gradient only on selected tiles', () => {
    document.getElementById('tool-gradient').click();
    const preview = vi.spyOn(renderer, 'setPreview');
    tools.onMouseDown(left);
    tools.onDrag(left, right);
    const [cells] = preview.mock.lastCall!;
    expect(cells.map(({ col, cell }) => [col, cell.fg])).toEqual([[0, stops[0]], [2, stops[1]]]);
  });

  it('keeps a gradient inside its original selection when Escape clears the outline mid-drag', () => {
    document.getElementById('tool-gradient').click();
    const preview = vi.spyOn(renderer, 'setPreview');
    tools.onMouseDown(left);
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    expect(renderer.getSelectedCells().size).toBe(0);
    tools.onDrag(left, right);
    expect(preview.mock.lastCall![0].map(cell => cell.col)).toEqual([0, 2]);
    tools.onMouseUp(right);
    expect([0, 1, 2].map(col => state.getCell(col, 0)?.fg)).toEqual([stops[0], originalColor, stops[1]]);
  });

  it('applies the gradient only to selected tiles', () => {
    document.getElementById('tool-gradient').click();
    tools.onMouseDown(left);
    tools.onDrag(left, right);
    tools.onMouseUp(right);
    expect([0, 1, 2].map(col => state.getCell(col, 0)?.fg)).toEqual([stops[0], originalColor, stops[1]]);
  });
});

describe('Map editor tool options', () => {
  let toolbar: Toolbar;
  beforeEach(() => {
    document.body.innerHTML = new DOMParser().parseFromString(editorHtml, 'text/html').body.innerHTML;
    toolbar = new Toolbar(makeAppState(), new UndoStack(), () => {}, () => {}, () => {});
  });
  afterEach(() => {
    toolbar.destroy();
    document.body.replaceChildren();
  });

  it('updates the sizing label when switching between font faces', () => {
    const select = document.getElementById('font-select');
    const label = document.getElementById('display-font-label');
    for (const option of Array.from(select.options).reverse()) {
      select.value = option.value;
      select.dispatchEvent(new Event('change'));
      expect(label.textContent).toBe(option.label);
    }
  });

  it('switches the options row with the drawing tool', () => {
    document.getElementById('tool-line').click();
    const diagonal = document.getElementById('line-diagonal-checkbox').closest('label');
    expect(diagonal.hidden).toBe(false);
    document.getElementById('tool-select').click();
    expect(diagonal.hidden).toBe(true);
    expect(document.getElementById('select-mode-select').closest('label').hidden).toBe(false);
  });

  it('shows gradient stops when fill uses a gradient', () => {
    document.getElementById('tool-fill').click();
    const gradient = document.getElementById('gradient-options');
    expect(gradient.hidden).toBe(true);
    const mode = document.getElementById('fill-mode-select');
    mode.value = 'gradient';
    mode.dispatchEvent(new Event('change'));
    expect(gradient.hidden).toBe(false);
  });

  it('applies a fixed transform only after the builder chooses Apply', () => {
    toolbar.onRotateAction = vi.fn();
    document.getElementById('tool-rotate').click();
    const mode = document.getElementById('rotate-mode-select');
    mode.value = 'ccw90';
    mode.dispatchEvent(new Event('change'));
    expect(toolbar.onRotateAction).not.toHaveBeenCalled();
    document.getElementById('apply-transform').click();
    expect(toolbar.onRotateAction).toHaveBeenCalledWith('ccw90');
  });
});
