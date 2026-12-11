// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { ColorPickerModal } from '../src/ui/ColorPickerModal';

function pointer(target: HTMLElement, type: string, x = 0, y = 0) {
  target.dispatchEvent(new PointerEvent(type, {
    bubbles: true, button: 0, pointerId: 1, clientX: x, clientY: y,
  }));
}

describe('Color picker drag', () => {
  let modal: ColorPickerModal;
  let backdrop: HTMLElement;
  let hex: HTMLInputElement;

  beforeEach(() => {
    document.body.innerHTML = `
      <div id="color-picker-modal" class="modal hidden">
        <div>
          <canvas id="cp-sv-field"></canvas>
          <canvas id="cp-hue-bar"></canvas>
          <div id="cp-preview"></div>
          <input id="cp-r"><input id="cp-g"><input id="cp-b"><input id="cp-hex">
          <button id="cp-ok">OK</button>
          <button id="cp-cancel">Cancel</button>
        </div>
      </div>
    `;
    backdrop = document.querySelector<HTMLElement>('#color-picker-modal')!;
    hex = document.querySelector<HTMLInputElement>('#cp-hex')!;
    modal = new ColorPickerModal();
  });

  afterEach(() => {
    modal.destroy();
    document.body.innerHTML = '';
  });

  function field(id: string) {
    const canvas = document.querySelector<HTMLCanvasElement>(id)!;
    canvas.getBoundingClientRect = () => new DOMRect(100, 100, 120, 100);
    // jsdom does not implement native pointer capture.
    let capturedPointer: number | undefined;
    canvas.setPointerCapture = (id) => { capturedPointer = id; };
    canvas.hasPointerCapture = (id) => capturedPointer === id;
    canvas.releasePointerCapture = () => {
      capturedPointer = undefined;
      pointer(canvas, 'lostpointercapture');
    };
    return canvas;
  }

  it.each([
    ['#cp-sv-field', 400, -40, [255, 0, 0]],
    ['#cp-hue-bar', -40, 400, [255, 0, 0]],
  ] as const)('keeps %s drag open after an off-window release', async (id, x, y, color) => {
    const canvas = field(id);
    const result = modal.open(id === '#cp-sv-field' ? [128, 64, 64] : [0, 255, 0]);

    pointer(canvas, 'pointerdown', 160, 150);
    expect(canvas.hasPointerCapture(1)).toBe(true);
    pointer(canvas, 'pointermove', x, y);
    canvas.releasePointerCapture(1);
    backdrop.click();

    document.querySelector<HTMLButtonElement>('#cp-ok')!.click();
    await expect(result).resolves.toEqual(color);
  });

  it('stops updating the color when pointer capture is lost', () => {
    const canvas = field('#cp-sv-field');
    void modal.open([255, 0, 0]);

    pointer(canvas, 'pointerdown', 160, 150);
    const selected = hex.value;
    canvas.releasePointerCapture(1);
    pointer(canvas, 'pointermove', 400, -40);

    expect(hex.value).toBe(selected);
  });

  it('still dismisses the picker on a backdrop click', async () => {
    const result = modal.open([255, 0, 0]);
    pointer(backdrop, 'pointerdown');
    backdrop.click();
    await expect(result).resolves.toBeNull();
  });

  it('releases an active drag and removes its handlers on destroy', async () => {
    const canvas = field('#cp-sv-field');
    const result = modal.open([255, 0, 0]);
    pointer(canvas, 'pointerdown', 160, 150);

    modal.destroy();
    pointer(canvas, 'pointerdown', 160, 150);

    expect(canvas.hasPointerCapture(1)).toBe(false);
    await expect(result).resolves.toBeNull();
  });
});
