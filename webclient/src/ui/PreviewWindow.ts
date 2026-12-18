import { Terminal } from '@xterm/xterm';
import '@xterm/xterm/css/xterm.css';
import type { Cell } from '../types';
import { CanvasState } from '../state/CanvasState';
import { buildCompositeAnsiPreview } from '../export/AnsiPreview';
import { measureCellMetrics, CellMetrics } from '../utils/fontMetrics';
import { isKreativeSquare } from '../utils/kreativeSquare';
import { drawMosaic, isMosaic } from '../utils/mosaic';
import { closeOtherModals } from './modalHelper';

const PREVIEW_MAX_FONT_SIZE = 20;
const PREVIEW_MIN_FONT_SIZE = 2;

export function pickPreviewFontSize(
    measure: (fontSize: number) => CellMetrics,
    width: number,
    height: number,
    availW: number,
    availH: number,
): number {
    let firstFit = -1;
    for (let fs = PREVIEW_MAX_FONT_SIZE; fs >= PREVIEW_MIN_FONT_SIZE; fs--) {
        const m = measure(fs);
        // Non-finite metrics (NaN from a failed measure) must never count
        // as fitting: comparisons against NaN are false, so without this
        // guard a broken measure would select an arbitrary size.
        if (!Number.isFinite(m.width) || !Number.isFinite(m.height)) continue;
        if (m.width * width > availW || m.height * height > availH) continue;
        if (Number.isInteger(m.advance)) return fs;
        if (firstFit === -1) firstFit = fs;
    }
    return firstFit === -1 ? PREVIEW_MIN_FONT_SIZE : firstFit;
}

// Geometric shapes and legacy symbols can occur between mosaic blocks
// in the same image. Keep their backgrounds on the same pixel grid.
function isTile(text: string): boolean {
    const code = text.codePointAt(0);
    return code !== undefined && (isMosaic(text) || (code >= 0x25a0 && code <= 0x25ff)
        || (code >= 0x1fb00 && code <= 0x1fbff) || (code >= 0x1cc00 && code <= 0x1cebf));
}

export function isPreviewTile(cell: Cell): boolean {
    // Converters also encode solid tiles as spaces with a background.
    // Sending those spaces to the terminal leaves seams next to mosaics.
    return isTile(cell.char) || isTile(cell.overlay?.char ?? '')
        || (!cell.char.trim() && !cell.overlay && !cell.underline && cell.bg.some(channel => channel > 0));
}

// Use one set of device-pixel edges for foreground and background. A terminal span
// can round a fractional column differently from a canvas rectangle.
export function drawPreviewTile(ctx: CanvasRenderingContext2D, cell: Cell, col: number, row: number,
    cols: number, rows: number, font: string): void {
    const x = Math.round(col * ctx.canvas.width / cols);
    const y = Math.round(row * ctx.canvas.height / rows);
    const w = Math.round((col + 1) * ctx.canvas.width / cols) - x;
    const h = Math.round((row + 1) * ctx.canvas.height / rows) - y;
    ctx.fillStyle = cell.bg[0] < 0 ? '#000' : `rgb(${cell.bg.join(',')})`;
    ctx.fillRect(x, y, w, h);
    for (const layer of [cell, cell.overlay]) {
        if (!layer?.char) continue;
        ctx.fillStyle = `rgb(${layer.fg.join(',')})`;
        if (isMosaic(layer.char)) {
            drawMosaic(ctx, layer.char, x, y, w, h);
        } else {
            ctx.save();
            ctx.beginPath();
            ctx.rect(x, y, w, h);
            ctx.clip();
            ctx.font = `${cell.italic ? 'italic ' : ''}${cell.bold ? 'bold ' : ''}${font}`;
            ctx.fillText(layer.char, x + w / 2, y + h / 2, w);
            ctx.restore();
        }
    }
}

export class PreviewWindow {
    private modal: HTMLElement;
    private termContainer: HTMLElement = document.createElement('div');
    private terminal: Terminal | null = null;
    private getState: () => CanvasState;
    private getFont: () => string;

    private win!: HTMLElement;
    private titleBar!: HTMLElement;
    private dragging = false;
    private dragStartX = 0;
    private dragStartY = 0;
    private winStartLeft = 0;
    private winStartTop = 0;
    private winW = 0;
    private winH = 0;

    private boundWindowMouseMove = (e: MouseEvent) => {
        if (!this.dragging) return;

        let newLeft = this.winStartLeft + e.clientX - this.dragStartX;
        let newTop = this.winStartTop + e.clientY - this.dragStartY;

        // Simple boundary clamping to keep it on screen
        const maxX = window.innerWidth - this.winW;
        const maxY = window.innerHeight - this.winH;

        newLeft = Math.max(0, Math.min(newLeft, maxX));
        newTop = Math.max(0, Math.min(newTop, maxY));

        this.win.style.left = newLeft + 'px';
        this.win.style.top = newTop + 'px';
    };

    private boundWindowMouseUp = () => {
        if (this.dragging) {
            this.dragging = false;
            this.titleBar.style.cursor = 'grab';
        }
    };

    private boundWindowKeyDown = (e: KeyboardEvent) => {
        if (e.key === 'Escape' && this.isOpen()) this.close();
    };

    private boundCloseClick = () => this.close();
    private boundBackdropClick = (e: MouseEvent) => {
        if (e.target === this.modal) this.close();
    };
    private boundTitleMouseDown = (e: MouseEvent) => {
        this.onTitleMouseDown(e);
    };
    private closeBtn: HTMLButtonElement | null = null;

    constructor(getState: () => CanvasState, getFont: () => string) {
        this.getState = getState;
        this.getFont = getFont;
        this.modal = this.buildModal();
        document.body.appendChild(this.modal);
    }

    public destroy() {
        window.removeEventListener('mousemove', this.boundWindowMouseMove);
        window.removeEventListener('mouseup', this.boundWindowMouseUp);
        window.removeEventListener('keydown', this.boundWindowKeyDown);
        if (this.closeBtn) this.closeBtn.removeEventListener('click', this.boundCloseClick);
        this.titleBar.removeEventListener('mousedown', this.boundTitleMouseDown);
        this.modal.removeEventListener('click', this.boundBackdropClick);
        if (this.terminal) {
            this.terminal.dispose();
            this.terminal = null;
        }
        this.modal.remove();
    }

    private buildModal(): HTMLElement {
        const modal = document.createElement('div');
        modal.id = 'preview-window';
        modal.style.cssText = `
            display: none;
            position: fixed;
            inset: 0;
            z-index: 9999;
            background: rgba(0,0,0,0.85);
            align-items: center;
            justify-content: center;
        `;

        const win = document.createElement('div');
        win.style.cssText = `
            display: flex;
            flex-direction: column;
            background: #1a1a1a;
            border: 1px solid #444;
            border-radius: 8px;
            box-shadow: 0 8px 40px rgba(0,0,0,0.8);
            overflow: hidden;
            max-width: 96vw;
            max-height: 96vh;
        `;

        // Title bar
        const titleBar = document.createElement('div');
        titleBar.style.cssText = `
            display: flex;
            align-items: center;
            justify-content: space-between;
            padding: 8px 14px;
            background: #111;
            border-bottom: 1px solid #333;
            user-select: none;
            cursor: grab;
            height: 34px;
            box-sizing: border-box;
        `;
        const title = document.createElement('span');
        title.textContent = 'Preview';
        title.style.cssText = 'color:#ccc; font-family: sans-serif; font-size: 13px; font-weight: 600;';

        const closeBtn = document.createElement('button');
        closeBtn.textContent = '✕';
        closeBtn.title = 'Close';
        closeBtn.style.cssText = `
            background: none; border: none; color: #888; font-size: 16px;
            cursor: pointer; padding: 2px 6px; border-radius: 4px; line-height: 1;
        `;
        closeBtn.onmouseenter = () => closeBtn.style.color = '#fff';
        closeBtn.onmouseleave = () => closeBtn.style.color = '#888';
        closeBtn.addEventListener('click', this.boundCloseClick);
        this.closeBtn = closeBtn;

        titleBar.appendChild(title);
        titleBar.appendChild(closeBtn);

        // Drag-to-move
        titleBar.addEventListener('mousedown', this.boundTitleMouseDown);

        this.win = win;
        this.titleBar = titleBar;

        window.addEventListener('mousemove', this.boundWindowMouseMove);
        window.addEventListener('mouseup', this.boundWindowMouseUp);

        // Terminal container
        this.termContainer = document.createElement('div');
        this.termContainer.style.cssText = 'overflow: hidden; padding: 10px;';

        win.appendChild(titleBar);
        win.appendChild(this.termContainer);
        modal.appendChild(win);

        // Close on backdrop click
        modal.addEventListener('click', this.boundBackdropClick);

        // Close on Escape
        window.addEventListener('keydown', this.boundWindowKeyDown);

        return modal;
    }

    private onTitleMouseDown(e: MouseEvent) {
        if (this.closeBtn && e.target === this.closeBtn) return;
        this.dragging = true;

        // 1. Capture the current rendered position FIRST
        const rect = this.win.getBoundingClientRect();
        this.winW = rect.width;
        this.winH = rect.height;
        this.winStartLeft = rect.left;
        this.winStartTop = rect.top;

        // 2. Now switch to absolute positioning and remove flex centering.
        // This prevents the window from jumping to the top-left before we capture it.
        this.modal.style.alignItems = 'flex-start';
        this.modal.style.justifyContent = 'flex-start';

        this.win.style.position = 'absolute';
        this.win.style.left = this.winStartLeft + 'px';
        this.win.style.top = this.winStartTop + 'px';
        this.win.style.margin = '0';

        this.dragStartX = e.clientX;
        this.dragStartY = e.clientY;

        this.titleBar.style.cursor = 'grabbing';
        e.preventDefault();
    }

    private isOpen(): boolean {
        return this.modal.style.display !== 'none';
    }

    public open() {
        closeOtherModals('preview-window');
        const state = this.getState();
        const fontFamily = this.getFont();

        // Ensure we reset styles to default for centering calculation
        const win = this.modal.firstElementChild as HTMLElement;
        if (win) {
            win.style.position = '';
            win.style.left = '';
            win.style.top = '';
            win.style.margin = '';
        }
        this.modal.style.alignItems = 'center';
        this.modal.style.justifyContent = 'center';

        // Calculate the best font size that fits 90% of the viewport accurately
        // Padding: window padding (20) + win padding (20)
        const availW = window.innerWidth  * 0.90 - 40; 
        // Title bar (34) + win padding (20) + modal padding/buffer
        const availH = window.innerHeight * 0.90 - 70; 

        // Use the same font metrics as the editor grid so the preview renders
        // at an integral pixel scale; fractional advances anti-alias bitmap
        // fonts into mush and the preview colors no longer match the editor.
        // The preview shows what the server gets: the violet grid only.
        const grid = state.serverBounds ?? { col: 0, row: 0, w: state.width, h: state.height };
        const fontSize = pickPreviewFontSize((fs) => measureCellMetrics(fontFamily, fs), grid.w, grid.h, availW, availH);

        if (this.terminal) {
            this.terminal.dispose();
            this.terminal = null;
        } else {
            this.termContainer.innerHTML = '';
        }

        const term = new Terminal({
            cols: grid.w,
            rows: grid.h,
            fontSize,
            fontFamily,
            squareCells: isKreativeSquare(fontFamily),
            theme: {
                background: '#000000',
                foreground: '#cccccc',
            },
            allowTransparency: false,
            scrollback: 0,
            cursorStyle: 'bar',
            cursorBlink: false,
            disableStdin: true,
        });

        this.modal.style.display = 'flex';
        term.open(this.termContainer);
        this.terminal = term;

        // The terminal measures text by its advance. Mosaic glyphs from a
        // fallback font can have a different advance, so paint those tiles
        // at the terminal's actual cell boundaries.
        const screen = term.screenElement;
        const rect = screen?.getBoundingClientRect();
        const tiles = document.createElement('canvas');
        const ctx = tiles.getContext('2d');
        if (!screen || !rect?.width || !rect.height || !ctx) {
            term.write(buildCompositeAnsiPreview(state));
            return;
        }
        const scale = window.devicePixelRatio || 1;
        const font = `${fontSize * scale}px ${fontFamily}`;
        const ansi = buildCompositeAnsiPreview(state, false, (cell, col, row) => {
            if (!isPreviewTile(cell)) return false;
            if (!tiles.parentNode) {
                tiles.width = Math.round(rect.width * scale);
                tiles.height = Math.round(rect.height * scale);
                tiles.style.cssText = 'position:absolute;inset:0;width:100%;height:100%;pointer-events:none;z-index:2';
                tiles.setAttribute('aria-hidden', 'true');
                screen.appendChild(tiles);
                ctx.textAlign = 'center';
                ctx.textBaseline = 'middle';
            }
            drawPreviewTile(ctx, cell, col, row, grid.w, grid.h, font);
            return true;
        });
        term.write(ansi);
    }

    public close() {
        this.modal.style.display = 'none';
        if (this.terminal) {
            this.terminal.dispose();
            this.terminal = null;
        }
    }
}
