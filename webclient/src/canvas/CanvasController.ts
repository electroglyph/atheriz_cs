import { Point } from '../types';
import { CellMetrics } from '../utils/fontMetrics';
import { ToolManager } from '../tools/ToolManager';

export class CanvasController {
    private canvas: HTMLCanvasElement;
    private metrics: CellMetrics;
    private toolManager: ToolManager;
    private isDragging: boolean = false;
    private lastCell: Point | null = null;
    // State origin inside the canvas element, in cells (mirrors the
    // renderer's view inset). Clicks land as state coords and may sit
    // outside storage — the tools grow storage to meet them.
    private offsetX = 0;
    private offsetY = 0;

    private enterCanvas = (event: MouseEvent) => {
        if (this.toolManager.brushActive) this.toolManager.onHover(this.getCellCoord(event));
    };

    private leaveCanvas = () => {
        if (this.toolManager.brushActive) {
            this.toolManager.onMouseLeave();
            if (!this.isDragging) this.lastCell = null;
        }
    };

    private boundOnMouseDown = this.onMouseDown.bind(this);
    private boundOnMouseMove = this.onMouseMove.bind(this);
    private boundOnMouseUp = this.onMouseUp.bind(this);
    private boundOnKeyDown = this.onKeyDown.bind(this);
    private handleContextMenu = (e: Event) => e.preventDefault();

    constructor(canvas: HTMLCanvasElement, metrics: CellMetrics, toolManager: ToolManager) {
        this.canvas = canvas;
        this.metrics = metrics;
        this.toolManager = toolManager;

        // Prevent context menu
        this.canvas.addEventListener('contextmenu', this.handleContextMenu);

        this.canvas.addEventListener('mouseenter', this.enterCanvas);
        this.canvas.addEventListener('mouseleave', this.leaveCanvas);
        this.canvas.addEventListener('mousedown', this.boundOnMouseDown);

        window.addEventListener('mousemove', this.boundOnMouseMove);
        window.addEventListener('mouseup', this.boundOnMouseUp);
        window.addEventListener('keydown', this.boundOnKeyDown);
    }

    public destroy() {
        this.canvas.removeEventListener('contextmenu', this.handleContextMenu);
        this.canvas.removeEventListener('mouseenter', this.enterCanvas);
        this.canvas.removeEventListener('mouseleave', this.leaveCanvas);
        this.canvas.removeEventListener('mousedown', this.boundOnMouseDown);

        window.removeEventListener('mousemove', this.boundOnMouseMove);
        window.removeEventListener('mouseup', this.boundOnMouseUp);
        window.removeEventListener('keydown', this.boundOnKeyDown);
    }

    public updateMetrics(metrics: CellMetrics) {
        this.metrics = metrics;
    }

    /** Match the renderer's view inset (host sets this once). */
    public setStateOffset(col: number, row: number): void {
        this.offsetX = Number.isFinite(col) ? Math.max(0, Math.floor(col)) : 0;
        this.offsetY = Number.isFinite(row) ? Math.max(0, Math.floor(row)) : 0;
    }

    private getCellCoord(e: MouseEvent): Point {
        const rect = this.canvas.getBoundingClientRect();
        // Calculate coordinate ignoring scroll (boundingClient is relative to viewport)
        const x = e.clientX - rect.left;
        const y = e.clientY - rect.top;
        const maxCol = Math.max(0, Math.floor(rect.width / this.metrics.width) - 1);
        const maxRow = Math.max(0, Math.floor(rect.height / this.metrics.height) - 1);

        // Clamp to the element (the whole drawable view), then shift into
        // state coords: margin clicks legitimately land outside storage.
        return {
            x: Math.min(Math.max(Math.floor(x / this.metrics.width), 0), maxCol) - this.offsetX,
            y: Math.min(Math.max(Math.floor(y / this.metrics.height), 0), maxRow) - this.offsetY
        };
    }

    private onMouseDown(e: MouseEvent) {
        if (e.button !== 0) return; // Only left click for now
        // Refresh modifiers on mousedown too: a shift/alt/ctrl held before
        // the press would otherwise be invisible until the next mousemove.
        this.toolManager.updateModifiers(e.shiftKey, e.altKey, e.ctrlKey);
        this.isDragging = true;
        const cell = this.getCellCoord(e);
        this.lastCell = cell;
        
        this.toolManager.onMouseDown(cell);
        if (this.toolManager.brushActive) this.toolManager.onHover(cell);
    }

    private onMouseMove(e: MouseEvent) {
        // Need to pass keyboard modifiers during tracking sometimes
        this.toolManager.updateModifiers(e.shiftKey, e.altKey, e.ctrlKey);

        if (!this.isDragging && e.target !== this.canvas) {
            if (this.lastCell) this.toolManager.onMouseLeave();
            this.lastCell = null;
            return;
        }

        const rect = this.canvas.getBoundingClientRect();

        // Check if mouse is hovering canvas at all to conditionally trigger un-hover
        if (e.clientX < rect.left || e.clientX > rect.right || 
            e.clientY < rect.top || e.clientY > rect.bottom) {
            if (!this.isDragging) {
                if (this.lastCell) this.toolManager.onMouseLeave();
                this.lastCell = null;
                return;
            }
        }

        const cell = this.getCellCoord(e);

        if (this.isDragging) {
            if (this.lastCell && (this.lastCell.x !== cell.x || this.lastCell.y !== cell.y)) {
                this.toolManager.onDrag(this.lastCell, cell);
                this.lastCell = cell;
                if (this.toolManager.brushActive && e.target === this.canvas) this.toolManager.onHover(cell);
            }
        } else {
            if (!this.lastCell || this.lastCell.x !== cell.x || this.lastCell.y !== cell.y) {
                this.toolManager.onHover(cell);
                this.lastCell = cell;
            }
        }
    }

    private onMouseUp(e: MouseEvent) {
        // End the drag on ANY mouseup: a release with a different button
        // (or a button value lost across window blur) must not leave the
        // controller stuck in isDragging. Only mousedown filters by button.
        if (!this.isDragging) return;
        this.isDragging = false;
        this.toolManager.updateModifiers(e.shiftKey, e.altKey, e.ctrlKey);
        const cell = this.getCellCoord(e);
        this.lastCell = null;
        
        this.toolManager.onMouseUp(cell);
        
        const rect = this.canvas.getBoundingClientRect();
        if (e.target === this.canvas && e.clientX >= rect.left && e.clientX <= rect.right &&
            e.clientY >= rect.top && e.clientY <= rect.bottom) {
            this.lastCell = this.getCellCoord(e);
            this.toolManager.onHover(this.lastCell);
        } else {
            this.toolManager.onMouseLeave();
        }
    }

    private onKeyDown(e: KeyboardEvent) {
        if (e.target instanceof HTMLInputElement || e.target instanceof HTMLTextAreaElement ||
            (e.target instanceof HTMLElement && e.target.isContentEditable)) return;
        if (e.target instanceof HTMLSelectElement && !(e.ctrlKey && /^[cv]$/i.test(e.key))) return;

        let keyToPass: string | null = null;
        
        // Enter is intentionally NOT forwarded: no tool handles it, and
        // passing it through risks colliding with dialog/button activation.
        if (e.key === 'Escape' || e.key === 'Delete') {
            keyToPass = e.key;
        } else if (e.ctrlKey) {
            // Normalize ctrl+shift variants down to ctrl+<key> and include
            // ctrl+x (cut) so tools see them; tools that ignore a combo
            // return false and the event is left alone (no preventDefault).
            const k = e.key.toLowerCase();
            if (k === 'c' || k === 'v' || k === 'x') {
                keyToPass = `ctrl+${k}`;
            }
        }

        if (keyToPass && this.toolManager.onKeyDown(keyToPass)) {
            e.preventDefault();
            e.stopPropagation();
        }
    }
}
