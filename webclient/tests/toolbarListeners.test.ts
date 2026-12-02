// @ts-nocheck
// @vitest-environment jsdom
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import editorHtml from '../index.html?raw';
import { Toolbar } from '../src/ui/Toolbar';
import { UndoStack } from '../src/state/UndoStack';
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
