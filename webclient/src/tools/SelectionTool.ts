import { Tool, ToolContext, SelectionSync } from './Tool';
import { Point, Cell, Color, SelectMode } from '../types';
import { cellEquals, cellHasContent } from '../utils/colors';
import { LIGHT_CHARS, ROUNDED_CHARS, DOUBLE_CHARS, HEAVY_CHARS } from '../utils/characters';
import { GridRenderer } from '../canvas/GridRenderer';
import { getLinePoints } from '../utils/geometry';
import { parseCellKey } from '../utils/cellKeys';
import { ensureToolCapacity } from '../canvas/ensureCapacity';

function luminance(c: Color): number {
    return (c[0] * 0.299 + c[1] * 0.587 + c[2] * 0.114) / 255;
}

function rgbToHsl(r: number, g: number, b: number): [number, number, number] {
    r /= 255; g /= 255; b /= 255;
    const max = Math.max(r, g, b), min = Math.min(r, g, b);
    let h = 0, s = 0;
    const l = (max + min) / 2;
    if (max !== min) {
        const d = max - min;
        s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        if (max === r) h = ((g - b) / d + (g < b ? 6 : 0)) / 6;
        else if (max === g) h = ((b - r) / d + 2) / 6;
        else h = ((r - g) / d + 4) / 6;
    }
    return [h * 360, s, l];
}

function hueDistance(h1: number, h2: number): number {
    const d = Math.abs(h1 - h2);
    return Math.min(d, 360 - d);
}

function key(col: number, row: number): string {
    return `${col},${row}`;
}

const LIGHT_ROUNDED_CHARS = new Set([...LIGHT_CHARS, ...ROUNDED_CHARS]);

export class SelectionTool implements Tool, SelectionSync {
    private selectedCells: Set<string> = new Set();
    private clipboard: {
        cells: { col: number; row: number; cell: Cell }[];
        minCol: number;
        minRow: number;
        maxCol: number;
        maxRow: number;
    } | null = null;
    private anchor: Point | null = null;
    private lassoPath: Point[] = [];
    private lastRenderer: GridRenderer | null = null;
    // Mode captured at mousedown and reused for the whole gesture, so
    // switching rect/lasso mid-drag cannot crash on a mismatched path.
    private pendingMode: SelectMode | null = null;
    // Per-instance ESC listener (registered on construction, removed on
    // destroy) so discarding a SelectionTool never leaves a stale handler
    // behind and two live tools never fight over one global slot.
    private escapeHandler: ((e: KeyboardEvent) => void) | null = null;

    constructor(private readonly recordSelection?: () => void) {
        this.attachEscapeHandler();
    }

    private attachEscapeHandler(): void {
        if (this.escapeHandler) return;
        if (typeof window === 'undefined') return;
        this.escapeHandler = (e: KeyboardEvent) => {
            if (e.key === 'Escape' && this.hasSelection) {
                this.anchor = null;
                this.lassoPath = [];
                this.pendingMode = null;
                this.deselect();
                e.preventDefault();
                e.stopPropagation();
            }
        };
        window.addEventListener('keydown', this.escapeHandler);
    }

    /**
     * Detach the ESC listener and drop transient gesture state. Call when
     * the tool is discarded so no window handler or anchor lingers.
     */
    public destroy(): void {
        if (this.escapeHandler && typeof window !== 'undefined') {
            window.removeEventListener('keydown', this.escapeHandler);
        }
        this.escapeHandler = null;
        this.anchor = null;
        this.lassoPath = [];
        this.pendingMode = null;
    }

    public get hasSelection(): boolean {
        return this.selectedCells.size > 0;
    }

    /** Snapshot of the selected canvas cells ("col,row"). */
    public getSelectedCells(): Set<string> {
        return new Set(this.selectedCells);
    }

    /** Selection-change feed for side panels (e.g. the room editor follows
     * the selected room). Fired from every committed mutation. */
    public onSelectionChange(listener: (cells: Set<string>) => void): void {
        this.selectionListeners.add(listener);
    }

    private selectionListeners = new Set<(cells: Set<string>) => void>();

    private notifySelection(): void {
        const snapshot = this.getSelectedCells();
        for (const listener of this.selectionListeners) listener(snapshot);
    }

    private getInkColor(cell: Cell): Color {
        const hasBg = cell.bg[0] !== -1;
        if (!cell.char || cell.char.trim() === '') {
            return hasBg ? [...cell.bg] as Color : [0, 0, 0];
        }
        const fgLum = luminance(cell.fg);
        const bgLum = hasBg ? luminance(cell.bg) : -1;
        return (hasBg && bgLum > fgLum) ? [...cell.bg] as Color : [...cell.fg] as Color;
    }

    private selectionWithModifiers(ctx: ToolContext, cells: Set<string>): Set<string> {
        if (ctx.modifiers.altKey || ctx.modifiers.ctrlKey) {
            const next = this.getSelectedCells();
            for (const cell of cells) {
                if (ctx.modifiers.altKey) next.delete(cell);
                else next.add(cell);
            }
            return next;
        }
        return cells;
    }

    private applyModifiers(ctx: ToolContext, cells: Set<string>): void {
        const next = this.selectionWithModifiers(ctx, cells);
        if (next.size !== this.selectedCells.size || [...next].some(cell => !this.selectedCells.has(cell))) {
            this.recordSelection?.();
        }
        this.setSelection(next);
    }

    onMouseDown(ctx: ToolContext, cell: Point): void {
        this.lastRenderer = ctx.renderer;
        const mode = ctx.appState.selectMode;
        this.pendingMode = mode;

        if (mode === 'single') {
            this.applyModifiers(ctx, new Set([key(cell.x, cell.y)]));
            return;
        }

        if (mode === 'magic') {
            const cells = this.magicSelectCells(ctx, cell);
            this.applyModifiers(ctx, cells);
            return;
        }

        if (mode === 'color-match') {
            const cells = this.colorSelectCells(ctx, cell, false);
            this.applyModifiers(ctx, cells);
            return;
        }

        if (mode === 'color-fuzzy') {
            const cells = this.colorSelectCells(ctx, cell, true);
            this.applyModifiers(ctx, cells);
            return;
        }

        if (!ctx.modifiers.ctrlKey && !ctx.modifiers.altKey) {
            ctx.renderer.clearSelection();
        }

        if (mode === 'rectangle') {
            this.anchor = cell;
        } else if (mode === 'lasso') {
            this.anchor = cell;
            this.lassoPath = [cell];
        }
    }

    onDrag(ctx: ToolContext, _from: Point, to: Point): void {
        // Reuse the mousedown mode: the live appState mode may have changed
        // mid-gesture (e.g. a toolbar click), which must not reinterpret an
        // in-progress rectangle as a lasso or vice versa.
        const mode = this.pendingMode ?? ctx.appState.selectMode;
        if (!this.anchor) return;

        if (mode === 'rectangle') {
            ctx.renderer.setSelection(this.selectionWithModifiers(ctx, this.fitArea(ctx, this.getRectCells(this.anchor, to))));
        } else if (mode === 'lasso') {
            this.extendLasso(to);
            ctx.renderer.setSelection(this.selectionWithModifiers(ctx, this.fitArea(ctx, this.getLassoCells())));
        }
    }

    onMouseUp(ctx: ToolContext, cell: Point): void {
        // See onDrag: the mousedown mode wins over a mid-gesture switch.
        const mode = this.pendingMode ?? ctx.appState.selectMode;
        this.pendingMode = null;
        const anchor = this.anchor;
        if (!anchor) return;

        if (mode === 'rectangle') {
            if (cell.x === anchor.x && cell.y === anchor.y) {
                if (!ctx.modifiers.ctrlKey && !ctx.modifiers.altKey) {
                    this.deselect(ctx);
                } else {
                    ctx.renderer.setSelection(this.selectedCells);
                }
            } else {
                this.applyModifiers(ctx, this.fitArea(ctx, this.getRectCells(anchor, cell)));
            }
            this.anchor = null;
        } else if (mode === 'lasso') {
            this.extendLasso(cell);
            this.applyModifiers(ctx, this.fitArea(ctx, this.getLassoCells()));
            this.anchor = null;
            this.lassoPath = [];
        }
    }

    onHover(_ctx: ToolContext, _cell: Point): void {}

    onMouseLeave(_ctx: ToolContext): void {}

    onKeyDown(ctx: ToolContext, keyStr: string): boolean {
        if (keyStr === 'Escape') {
            // ESC aborts the in-progress gesture as well as the selection.
            this.anchor = null;
            this.lassoPath = [];
            this.pendingMode = null;
            this.deselect(ctx);
            return true;
        }
        if (keyStr === 'Delete') {
            return this.deleteSelected(ctx);
        }
        if (keyStr === 'ctrl+c') {
            return this.copySelected(ctx);
        }
        if (keyStr === 'ctrl+v') {
            return this.pasteClipboard(ctx);
        }
        return false;
    }

    public deselect(ctx?: ToolContext): void {
        if (this.hasSelection) this.recordSelection?.();
        this.clearSelection(ctx);
    }

    public clearSelection(ctx?: ToolContext): void {
        this.selectedCells = new Set();
        const renderer = ctx?.renderer ?? this.lastRenderer;
        if (renderer) {
            renderer.clearSelection();
        }
        this.notifySelection();
    }

    /**
     * Replace the selection with translated coordinates (used by Move/Rotate
     * after they move the renderer outline) so later Delete/Copy act on the
     * moved cells instead of the stale pre-move ones.
     */
    public setSelection(cells: Set<string>): void {
        this.selectedCells = new Set(cells);
        this.lastRenderer?.setSelection(this.selectedCells);
        this.notifySelection();
    }

    private getRectCells(from: Point, to: Point): Set<string> {
        const cells = new Set<string>();
        const minX = Math.min(from.x, to.x);
        const maxX = Math.max(from.x, to.x);
        const minY = Math.min(from.y, to.y);
        const maxY = Math.max(from.y, to.y);
        for (let y = minY; y <= maxY; y++) {
            for (let x = minX; x <= maxX; x++) {
                cells.add(key(x, y));
            }
        }
        return cells;
    }

    private fitArea(ctx: ToolContext, cells: Set<string>): Set<string> {
        if (ctx.modifiers.altKey) return cells;
        const rooms = ctx.renderer.getRoomCells();
        const baseLayer = ctx.state.activeLayerIndex === 0;
        let minCol = Infinity, minRow = Infinity, maxCol = -Infinity, maxRow = -Infinity;
        const coords = [];
        for (const cellKey of cells) {
            const point = parseCellKey(cellKey);
            if (!point) continue;
            const { col, row } = point;
            coords.push({ col, row, cellKey });
            const cell = ctx.state.getCell(col, row);
            if (rooms.has(cellKey) || (cell && cellHasContent(cell, baseLayer))) {
                minCol = Math.min(minCol, col);
                minRow = Math.min(minRow, row);
                maxCol = Math.max(maxCol, col);
                maxRow = Math.max(maxRow, row);
            }
        }
        // A wholly empty area can still be selected for painting or creating rooms.
        if (minCol === Infinity) return cells;
        return new Set(coords.filter(({ col, row }) =>
            col >= minCol && col <= maxCol && row >= minRow && row <= maxRow).map(({ cellKey }) => cellKey));
    }

    private extendLasso(to: Point): void {
        const last = this.lassoPath.at(-1);
        if (last) {
            const segment = getLinePoints(last, to);
            for (let i = 1; i < segment.length; i++) this.lassoPath.push(segment[i]);
        } else {
            this.lassoPath = [to];
        }
    }

    private getLassoCells(): Set<string> {
        const first = this.lassoPath[0];
        const last = this.lassoPath.at(-1)!;
        return this.scanlineFill([...this.lassoPath, ...getLinePoints(last, first).slice(1)]);
    }

    /**
     * Executes a polygon scanline fill algorithm using the Ray Casting method.
     * It scans the bounding box row by row, toggling whether cells are "inside" 
     * or "outside" the polygon based on segment intersections.
     */
    private scanlineFill(path: Point[]): Set<string> {
        const result = new Set<string>();

        if (path.length < 3) {
            for (const p of path) result.add(key(p.x, p.y));
            return result;
        }

        let minRow = Infinity, maxRow = -Infinity;
        let minCol = Infinity, maxCol = -Infinity;
        for (const p of path) {
            if (p.y < minRow) minRow = p.y;
            if (p.y > maxRow) maxRow = p.y;
            if (p.x < minCol) minCol = p.x;
            if (p.x > maxCol) maxCol = p.x;
        }

        const n = path.length;
        for (let row = minRow; row <= maxRow; row++) {
            const intersections: number[] = [];
            for (let i = 0, j = n - 1; i < n; j = i++) {
                const { x: xi, y: yi } = path[i];
                const { x: xj, y: yj } = path[j];
                if ((yi > row) !== (yj > row)) {
                    intersections.push(xi + (row - yi) / (yj - yi) * (xj - xi));
                }
            }
            intersections.sort((a, b) => a - b);
            let crossing = 0;
            for (let col = minCol; col <= maxCol; col++) {
                while (crossing < intersections.length && col > intersections[crossing]) crossing++;
                if (crossing % 2 !== 0) result.add(key(col, row));
            }
        }

        for (const p of path) {
            result.add(key(p.x, p.y));
        }

        return result;
    }

    /**
     * Floods contiguous, matching characters or colors acting as a "Magic Wand".
     */
    private magicSelectCells(ctx: ToolContext, cell: Point): Set<string> {
        const composite = ctx.state.getCell(cell.x, cell.y);
        if (!composite) return new Set([key(cell.x, cell.y)]);

        const ch = composite.char || ' ';
        const isSpace = ch.trim() === '';

        let category: string | null = null;
        if (!isSpace) {
            if (LIGHT_ROUNDED_CHARS.has(ch)) {
                category = 'light-rounded';
            } else if (DOUBLE_CHARS.has(ch)) {
                category = 'double';
            } else if (HEAVY_CHARS.has(ch)) {
                category = 'heavy';
            }
        }

        const inkColor = this.getInkColor(composite);

        const visited = new Set<string>();
        const queue: Point[] = [{ x: cell.x, y: cell.y }];
        let qIdx = 0;
        visited.add(key(cell.x, cell.y));

        const match = (c: number, r: number): boolean => {
            const comp = ctx.state.getCell(c, r);
            if (!comp) return false;
            
            const compCh = comp.char || ' ';
            const compIsSpace = compCh.trim() === '';

            if (isSpace) {
                if (!compIsSpace) return false;
            } else {
                if (compIsSpace) return false;
                if (category) {
                    if (category === 'light-rounded') return LIGHT_ROUNDED_CHARS.has(compCh);
                    if (category === 'double') return DOUBLE_CHARS.has(compCh);
                    if (category === 'heavy') return HEAVY_CHARS.has(compCh);
                    return false;
                }
                if (compCh !== ch) return false;
            }

            const cInkColor = this.getInkColor(comp);
            return cInkColor[0] === inkColor[0] && cInkColor[1] === inkColor[1] && cInkColor[2] === inkColor[2];
        };

        while (qIdx < queue.length) {
            const p = queue[qIdx++]!;
            for (const [dx, dy] of [[0, -1], [0, 1], [-1, 0], [1, 0]]) {
                const nx = p.x + dx;
                const ny = p.y + dy;
                const nk = key(nx, ny);
                if (visited.has(nk)) continue;
                if (nx < 0 || nx >= ctx.state.width || ny < 0 || ny >= ctx.state.height) continue;
                if (match(nx, ny)) {
                    visited.add(nk);
                    queue.push({ x: nx, y: ny });
                }
            }
        }

        return visited;
    }

    private colorSelectCells(ctx: ToolContext, cell: Point, fuzzy: boolean): Set<string> {
        const composite = ctx.state.getCell(cell.x, cell.y);
        if (!composite) return new Set([key(cell.x, cell.y)]);

        const inkColor = this.getInkColor(composite);
        const inkHsl = rgbToHsl(inkColor[0], inkColor[1], inkColor[2]);

        const FUZZY_HUE_THRESHOLD = 45;
        const FUZZY_SAT_THRESHOLD = 0.3;
        const FUZZY_LUM_THRESHOLD = 0.35;
        const EXACT_THRESHOLD = 3;

        const match = (c: number, r: number): boolean => {
            const comp = ctx.state.getCell(c, r);
            if (!comp) return false;

            const compInk = this.getInkColor(comp);

            if (!fuzzy) {
                return Math.abs(compInk[0] - inkColor[0]) <= EXACT_THRESHOLD &&
                       Math.abs(compInk[1] - inkColor[1]) <= EXACT_THRESHOLD &&
                       Math.abs(compInk[2] - inkColor[2]) <= EXACT_THRESHOLD;
            }

            const compHsl = rgbToHsl(compInk[0], compInk[1], compInk[2]);

            if (inkHsl[1] < 0.08 && compHsl[1] < 0.08) {
                return Math.abs(compHsl[2] - inkHsl[2]) <= FUZZY_LUM_THRESHOLD;
            }

            return hueDistance(compHsl[0], inkHsl[0]) <= FUZZY_HUE_THRESHOLD &&
                   Math.abs(compHsl[1] - inkHsl[1]) <= FUZZY_SAT_THRESHOLD;
        };

        const visited = new Set<string>();
        const queue: Point[] = [{ x: cell.x, y: cell.y }];
        let qIdx2 = 0;
        visited.add(key(cell.x, cell.y));

        while (qIdx2 < queue.length) {
            const p = queue[qIdx2++]!;
            for (const [dx, dy] of [[0, -1], [0, 1], [-1, 0], [1, 0]]) {
                const nx = p.x + dx;
                const ny = p.y + dy;
                const nk = key(nx, ny);
                if (visited.has(nk)) continue;
                if (nx < 0 || nx >= ctx.state.width || ny < 0 || ny >= ctx.state.height) continue;
                if (match(nx, ny)) {
                    visited.add(nk);
                    queue.push({ x: nx, y: ny });
                }
            }
        }

        visited.add(key(cell.x, cell.y));
        return visited;
    }

    private deleteSelected(ctx: ToolContext): boolean {
        if (this.selectedCells.size === 0) return false;
        const layer = ctx.state.getActiveLayer();
        // The background layer has no transparency: clear it to opaque black
        // instead of the transparent sentinel so the base raster stays solid.
        const clearBg: Color = ctx.state.activeLayerIndex === 0 ? [0, 0, 0] : [-1, -1, -1];
        // Noop guard: only cells that actually differ from the cleared state
        // are rewritten, and an already-empty selection pushes no undo entry.
        const targets: { col: number; row: number }[] = [];
        for (const k of this.selectedCells) {
            const parsed = parseCellKey(k);
            if (!parsed) continue;
            const col = parsed.col;
            const row = parsed.row;
            if (col >= 0 && col < ctx.state.width && row >= 0 && row < ctx.state.height) {
                const cleared: Cell = { char: '', fg: [204, 204, 204], bg: [...clearBg] as Color };
                if (!cellEquals(layer.cells[row][col], cleared)) {
                    targets.push({ col, row });
                }
            }
        }
        if (targets.length === 0) return false;
        ctx.undoStack.push(ctx.state);
        for (const t of targets) {
            layer.cells[t.row][t.col] = {
                char: '',
                fg: [204, 204, 204] as Color,
                bg: [...clearBg] as Color
            };
        }
        this.clearSelection(ctx);
        ctx.state.notify();
        return true;
    }

    private copySelected(_ctx: ToolContext): boolean {
        if (this.selectedCells.size === 0) return false;

        let minCol = Infinity, minRow = Infinity;
        let maxCol = -Infinity, maxRow = -Infinity;
        for (const k of this.selectedCells) {
            const parsed = parseCellKey(k);
            if (!parsed) continue;
            const col = parsed.col;
            const row = parsed.row;
            if (col < minCol) minCol = col;
            if (col > maxCol) maxCol = col;
            if (row < minRow) minRow = row;
            if (row > maxRow) maxRow = row;
        }

        const cells: { col: number; row: number; cell: Cell }[] = [];
        for (const k of this.selectedCells) {
            const parsed = parseCellKey(k);
            if (!parsed) continue;
            const col = parsed.col;
            const row = parsed.row;
            const composite = _ctx.state.getCell(col, row);
            if (composite) {
                cells.push({
                    col,
                    row,
                    cell: {
                        ...composite,
                        fg: [...composite.fg] as Color,
                        bg: [...composite.bg] as Color,
                        bold: composite.bold,
                        italic: composite.italic,
                        underline: composite.underline
                    }
                });
            }
        }

        this.clipboard = { cells, minCol, minRow, maxCol, maxRow };
        return true;
    }

    private pasteClipboard(ctx: ToolContext): boolean {
        if (!this.clipboard) return false;
        this.lastRenderer = ctx.renderer;
        // Grow the viewport past the violet line instead of clipping the
        // paste; only 2048-capped cells are still dropped. The helper
        // pushes undo when the grid grows, so skip the usual push then.
        const cap = ensureToolCapacity(ctx, this.clipboard.cells.map((item) => ({ col: item.col, row: item.row })));
        if (!cap.pushed) ctx.undoStack.push(ctx.state);

        // Reuse the top layer when it is already a paste target instead of
        // stacking a new 'Pasted' layer per paste.
        const layers = ctx.state.layers;
        const top = layers[layers.length - 1];
        if (!top || top.name !== 'Pasted') {
            ctx.state.addLayer('Pasted');
        } else {
            ctx.state.activeLayerIndex = layers.length - 1;
        }
        const layer = ctx.state.getActiveLayer();

        const pasted = new Set<string>();
        // Paint in the post-growth frame (see BrushTool.onMouseDown).
        const sh = cap.shift;
        for (const item of this.clipboard.cells) {
            const col = item.col + sh.col;
            const row = item.row + sh.row;
            if (!cap.dropped.has(key(col, row))) {
                layer.cells[row][col] = {
                    ...item.cell,
                    fg: [...item.cell.fg] as Color,
                    bg: [...item.cell.bg] as Color,
                    bold: item.cell.bold,
                    italic: item.cell.italic,
                    underline: item.cell.underline
                };
                pasted.add(key(col, row));
            }
        }

        // Keep absolute coords, but select the pasted content afterwards so
        // a follow-up move/delete acts on it instead of stale cells.
        if (pasted.size > 0) {
            this.setSelection(pasted);
        } else {
            this.clearSelection(ctx);
        }
        ctx.state.notify();
        return true;
    }
}
