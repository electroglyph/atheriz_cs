// @ts-nocheck
// @vitest-environment jsdom
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import editorHtml from '../index.html?raw';
import { CanvasController } from '../src/canvas/CanvasController';
import { GridRenderer } from '../src/canvas/GridRenderer';
import { CanvasState } from '../src/state/CanvasState';
import { GradientPicker } from '../src/ui/GradientPicker';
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
    new GradientPicker('gradient-picker-container', appState);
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

  it('uses the radial swatch and the actual click in the canvas margin', () => {
    document.getElementById('tool-gradient').click();
    const buttons = Array.from(document.querySelectorAll('.gradient-patterns button'));
    const radial = buttons.find(button => button.textContent === 'Radial');
    radial.click();
    expect(radial.getAttribute('aria-pressed')).toBe('true');
    const canvas = document.getElementById('main-canvas');
    vi.spyOn(canvas, 'getBoundingClientRect').mockReturnValue(new DOMRect(0, 0, 480, 480));
    const controller = new CanvasController(canvas, { width: 8, height: 8 }, tools);
    controller.setStateOffset(20, 20);
    try {
      canvas.dispatchEvent(new MouseEvent('mousedown', { clientX: 164, clientY: 4 }));
      window.dispatchEvent(new MouseEvent('mousemove', { clientX: 404, clientY: 4 }));
      window.dispatchEvent(new MouseEvent('mouseup', { clientX: 404, clientY: 4 }));
      expect(state.getCell(0, 0).fg).toEqual([107, 87, 153]);
      expect(state.getCell(1, 0).fg).toEqual(originalColor);
      expect(state.getCell(2, 0).fg).not.toEqual(stops[1]);
    } finally {
      controller.destroy();
    }
  });

  it('keeps the selection outline when clicking Gradient', () => {
    document.getElementById('tool-gradient').click();
    expect(renderer.getSelectedCells()).toEqual(new Set(['0,0', '2,0']));
  });

  it('uses the modifier held at release for a rectangle selection', () => {
    const canvas = document.getElementById('main-canvas');
    vi.spyOn(canvas, 'getBoundingClientRect').mockReturnValue(new DOMRect(0, 0, 24, 16));
    const controller = new CanvasController(canvas, { width: 8, height: 16 }, tools);
    try {
      const mode = document.getElementById('select-mode-select');
      mode.value = 'rectangle';
      mode.dispatchEvent(new Event('change'));
      canvas.dispatchEvent(new MouseEvent('mousedown', { clientX: 4, clientY: 8 }));
      window.dispatchEvent(new MouseEvent('mousemove', { clientX: 12, clientY: 8 }));
      window.dispatchEvent(new MouseEvent('mouseup', { clientX: 12, clientY: 8, altKey: true, ctrlKey: true }));
      expect(renderer.getSelectedCells()).toEqual(new Set(['2,0']));
    } finally {
      controller.destroy();
    }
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

  it('hides the pointer only over the main canvas while brushing', () => {
    const style = document.createElement('style');
    style.textContent = readFileSync(resolve(import.meta.dirname, '../src/style.css'), 'utf8');
    document.head.append(style);
    try {
      const brush = document.getElementById('tool-brush');
      const canvas = document.getElementById('main-canvas');
      brush.click();
      expect(getComputedStyle(canvas).cursor).toBe('none');
      expect(getComputedStyle(brush).cursor).not.toBe('none');
      document.getElementById('tool-erase').click();
      expect(getComputedStyle(canvas).cursor).not.toBe('none');
    } finally {
      style.remove();
    }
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

  it('shows a plus beside the Select icon while Ctrl is held without moving the mouse', () => {
    const select = document.getElementById('tool-select');
    const badge = select.querySelector('.selection-modifier');
    select.click();
    expect(badge.hidden).toBe(true);

    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Control', ctrlKey: true }));
    expect(badge.hidden).toBe(false);
    expect(badge.textContent).toBe('+');

    window.dispatchEvent(new KeyboardEvent('keyup', { key: 'Control' }));
    expect(badge.hidden).toBe(true);
  });

  it('updates the Select cursor modifier on key changes without moving the mouse', () => {
    document.getElementById('tool-select').click();
    const modifier = () => document.body.dataset.selectionModifier;
    expect(modifier()).toBeUndefined();

    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Control', ctrlKey: true }));
    expect(modifier()).toBe('add');
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Alt', altKey: true, ctrlKey: true }));
    expect(modifier()).toBe('subtract');
    window.dispatchEvent(new KeyboardEvent('keyup', { key: 'Alt', ctrlKey: true }));
    expect(modifier()).toBe('add');
    window.dispatchEvent(new KeyboardEvent('keyup', { key: 'Control' }));
    expect(modifier()).toBeUndefined();
  });

  it('shows the selection subtraction badge when Alt and Ctrl are both held', () => {
    const select = document.getElementById('tool-select');
    const badge = select.querySelector('.selection-modifier');
    select.click();
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Alt', altKey: true, ctrlKey: true }));
    expect(badge.hidden).toBe(false);
    expect(badge.textContent).toBe('−');

    window.dispatchEvent(new KeyboardEvent('keyup', { key: 'Alt', ctrlKey: true }));
    expect(badge.textContent).toBe('+');
  });

  it.each(['select', 'rect', 'oval'])('cancels both Alt events when using the %s tool', (tool) => {
    document.getElementById('tool-' + tool).click();
    const press = new KeyboardEvent('keydown', { key: 'Alt', altKey: true, cancelable: true });
    const release = new KeyboardEvent('keyup', { key: 'Alt', cancelable: true });
    expect(window.dispatchEvent(press)).toBe(false);
    expect(window.dispatchEvent(release)).toBe(false);
  });

  it('cancels release of a drawing Alt press after switching tools', () => {
    document.getElementById('tool-select').click();
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Alt', altKey: true, cancelable: true }));
    document.getElementById('tool-brush').click();
    expect(window.dispatchEvent(new KeyboardEvent('keyup', { key: 'Alt', cancelable: true }))).toBe(false);
  });

  it('allows Alt in editor controls and tools without an Alt action', () => {
    const input = document.getElementById('color-adjust-hue');
    const press = () => new KeyboardEvent('keydown', { key: 'Alt', altKey: true, bubbles: true, cancelable: true });
    const release = () => new KeyboardEvent('keyup', { key: 'Alt', bubbles: true, cancelable: true });

    expect(window.dispatchEvent(press())).toBe(true);
    expect(window.dispatchEvent(release())).toBe(true);

    document.getElementById('tool-select').click();
    expect(input.dispatchEvent(press())).toBe(true);
    expect(input.dispatchEvent(release())).toBe(true);
    expect(window.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowLeft', altKey: true, cancelable: true }))).toBe(true);
  });

  it('clears the selection badge on blur and hides it while another tool is active', () => {
    const select = document.getElementById('tool-select');
    const badge = select.querySelector('.selection-modifier');
    select.click();
    window.dispatchEvent(new MouseEvent('mousemove', { ctrlKey: true }));
    expect(badge.hidden).toBe(false);

    document.getElementById('tool-brush').click();
    expect(badge.hidden).toBe(true);
    expect(document.body.dataset.selectionModifier).toBeUndefined();
    select.click();
    expect(badge.hidden).toBe(false);

    window.dispatchEvent(new Event('blur'));
    expect(badge.hidden).toBe(true);
    expect(document.body.dataset.selectionModifier).toBeUndefined();
  });

  it('shows gradient stops when fill uses a gradient', () => {
    document.getElementById('tool-fill').click();
    const gradient = document.getElementById('gradient-options');
    expect(gradient.hidden).toBe(true);
    const mode = document.getElementById('fill-mode-select');
    mode.value = 'gradient';
    mode.dispatchEvent(new Event('change'));
    expect(gradient.hidden).toBe(false);
    const target = document.getElementById('gradient-target-select');
    expect(target.closest('label').hidden).toBe(false);
    target.value = 'background';
    target.dispatchEvent(new Event('change'));
    expect(mode.closest('label').hidden).toBe(false);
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

describe('gradient pattern thumbnails', () => {
  it('renders distinct graphics and redraws them in the chosen colors', () => {
    const container = document.createElement('div');
    container.id = 'pattern-test';
    document.body.append(container);
    try {
      const picker = new GradientPicker(container.id, makeAppState());
      const images = () => Array.from(container.querySelectorAll('canvas'), canvas => canvas.toDataURL());
      const original = images();
      expect(new Set(original).size).toBe(6);
      picker.setStops([[255, 0, 0], [0, 0, 255]]);
      expect(images().every((image, i) => image !== original[i])).toBe(true);
    } finally {
      container.remove();
    }
  });
});
