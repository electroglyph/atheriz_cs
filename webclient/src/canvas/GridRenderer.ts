import { drawMosaic, isMosaic } from '../utils/mosaic';
import { CanvasState } from '../state/CanvasState';
import { CellMetrics } from '../utils/fontMetrics';
import { parseCellKey } from '../utils/cellKeys';
import { Cell, Color, Point, ServerBounds } from '../types';

/** Violet server-grid outline: the rect actually sent back to the server. */
export const SERVER_BOUNDS_COLOR = '#A855F7';

/**
 * State origin inside the drawable surface, in cells. The canvas element
 * always covers the whole scroller viewport with the stored map sitting
 * at this inset, so every visible grid square is drawable surface: there
 * is no separate look-but-don't-touch margin. Clicks map through this
 * inset (CanvasController subtracts it) and land as state coords that
 * may sit outside storage — the tools already grow storage in all four
 * directions, so drawing anywhere just works.
 */
export const STATE_ORIGIN_MARGIN = 128;

/** Right/bottom keep past storage when the view auto-covers, in cells. */
const VIEW_STATE_MARGIN = 32;

/** Overscan past the visible scroll area when the view grows, in px. */
const VIEW_OVERSCAN_PX = 256;

interface CellRect {
    left: number;
    top: number;
    right: number;
    bottom: number;
}

export interface CanvasViewSize {
    viewCols: number;
    viewRows: number;
}

/** Cells of breathing room between the viewport edge and the content
 * when the host auto-scrolls content into view. */
const CONTENT_SCROLL_MARGIN_CELLS = 3;

export interface ContentScroll {
    scrollLeft: number;
    scrollTop: number;
}

/**
 * Pure scroll math: put the top-left of the given state rect in view
 * with a small margin, clamped at zero. The host applies it after load
 * and New — without this the editor opens staring at empty margin while
 * the map sits at the view inset, off-screen.
 */
export function planContentScroll(args: {
    offsetCol: number;
    offsetRow: number;
    rectCol: number;
    rectRow: number;
    cellW: number;
    cellH: number;
}): ContentScroll {
    const cw = Number.isFinite(args.cellW) && args.cellW > 0 ? args.cellW : 1;
    const ch = Number.isFinite(args.cellH) && args.cellH > 0 ? args.cellH : 1;
    return {
        scrollLeft: Math.max(0, (args.offsetCol + args.rectCol) * cw - CONTENT_SCROLL_MARGIN_CELLS * cw),
        scrollTop: Math.max(0, (args.offsetRow + args.rectRow) * ch - CONTENT_SCROLL_MARGIN_CELLS * ch),
    };
}

/**
 * Pure planner for the drawable surface size. The view only ever grows:
 * it must cover the state rect at its inset plus a margin, and the
 * scrolled viewport plus overscan. Never shrinks (shrinking would jump
 * the scroll position and strand storage outside the element).
 */
export function planCanvasView(args: {
    stateW: number;
    stateH: number;
    offsetCol: number;
    offsetRow: number;
    viewCols: number;
    viewRows: number;
    scrollX: number;
    scrollY: number;
    clientW: number;
    clientH: number;
    cellW: number;
    cellH: number;
}): CanvasViewSize {
    let needCols = Math.max(args.viewCols, args.offsetCol + args.stateW + VIEW_STATE_MARGIN);
    let needRows = Math.max(args.viewRows, args.offsetRow + args.stateH + VIEW_STATE_MARGIN);
    if (Number.isFinite(args.cellW) && args.cellW > 0) {
        needCols = Math.max(needCols,
            Math.ceil((args.scrollX + args.clientW + VIEW_OVERSCAN_PX) / args.cellW));
    }
    if (Number.isFinite(args.cellH) && args.cellH > 0) {
        needRows = Math.max(needRows,
            Math.ceil((args.scrollY + args.clientH + VIEW_OVERSCAN_PX) / args.cellH));
    }
    return {
        viewCols: Math.max(1, Math.floor(needCols)),
        viewRows: Math.max(1, Math.floor(needRows)),
    };
}

/**
 * Exterior boundary edges of a room-cell set, in cell units. An edge
 * between two room cells is interior (drawn by neither side once the
 * union is stroked); only edges facing a non-room cell are returned, so
 * a deleted interior square can never keep an outline: its border
 * pixels belong to no room anymore. Each edge is [x1, y1, x2, y2].
 */
export function roomBoundaryEdges(cells: Set<string>): Array<[number, number, number, number]> {
    const present = new Set<string>();
    const coords: Array<{ col: number; row: number }> = [];
    for (const key of cells) {
        const parsed = parseCellKey(key);
        if (!parsed || present.has(key)) continue;
        present.add(key);
        coords.push(parsed);
    }
    const edges: Array<[number, number, number, number]> = [];
    for (const { col, row } of coords) {
        if (!present.has(`${col},${row - 1}`)) edges.push([col, row, col + 1, row]);
        if (!present.has(`${col},${row + 1}`)) edges.push([col, row + 1, col + 1, row + 1]);
        if (!present.has(`${col - 1},${row}`)) edges.push([col, row, col, row + 1]);
        if (!present.has(`${col + 1},${row}`)) edges.push([col + 1, row, col + 1, row + 1]);
    }
    return edges;
}

interface PreviewCell {
    col: number;
    row: number;
    cell: Cell;
    overlayOnly?: boolean;
    brushCursor?: boolean;
}

export class GridRenderer {
    private canvas: HTMLCanvasElement;
    private ctx: CanvasRenderingContext2D;
    private state: CanvasState;
    private metrics: CellMetrics;

    // Optional overlays for previewing tool actions
    private previewCells = new Map<string, PreviewCell>();
    private gradientGuide?: { start: Point; end: Point };
    private previewBounds: CellRect | null = null;
    private movePreview: { selection: Set<string>; bounds?: ServerBounds; rooms?: Set<string> } | undefined;
    private selectedCells: Set<string> = new Set();
    private roomCells: Set<string> = new Set();
    private roomColor: string = '#00CCCC';
    private roomVisible: boolean = true;
    // Violet outline of the server grid: the rect actually sent to the server.
    private serverBounds: ServerBounds | null = null;
    // Drawable surface in cells. Defaults to the storage size at origin
    // (0,0): first paint and unit tests behave exactly like the old
    // storage-sized canvas until the host sets a real view.
    private viewCols: number;
    private viewRows: number;
    // State origin inside the surface, in cells. Fixed once set: left/top
    // inserts shift content within storage, so the origin never moves.
    private offsetCol = 0;
    private offsetRow = 0;

    private renderBound = () => this.render();
    /** Fixed ratio for tests; production follows window.devicePixelRatio. */
    private fixedPixelRatio: number | null = null;

    constructor(canvas: HTMLCanvasElement, state: CanvasState, metrics: CellMetrics, devicePixelRatio?: number) {
        this.canvas = canvas;
        const ctx = canvas.getContext('2d', { alpha: false }); // Optimize for no transparency
        if (!ctx) throw new Error("Could not get 2D context");
        this.ctx = ctx;
        this.state = state;
        this.metrics = metrics;
        this.serverBounds = { ...state.serverBounds };
        this.viewCols = state.width;
        this.viewRows = state.height;
        if (devicePixelRatio !== undefined) this.fixedPixelRatio = devicePixelRatio;

        // Resize the actual canvas element based on state * metrics
        this.resize();
        this.state.onChange(this.renderBound);
        if (this.fixedPixelRatio === null) this.watchPixelRatio();
    }

    /** Backing-store scale: crisp on HiDPI and OS-scaled displays. */
    private currentPixelRatio(): number {
        if (this.fixedPixelRatio !== null) return this.fixedPixelRatio;
        if (typeof window !== 'undefined' && typeof window.devicePixelRatio === 'number' &&
            Number.isFinite(window.devicePixelRatio) && window.devicePixelRatio > 0) {
            return window.devicePixelRatio;
        }
        return 1;
    }

    /** Re-render when the display scale changes (zoom, monitor move). */
    private watchPixelRatio(): void {
        if (typeof window === 'undefined' || typeof window.matchMedia !== 'function') return;
        const mq = window.matchMedia(`(resolution: ${this.currentPixelRatio()}dppx)`);
        const onChange = (): void => {
            mq.removeEventListener?.('change', onChange);
            this.resize();
            this.watchPixelRatio();
        };
        mq.addEventListener?.('change', onChange);
    }

    public resize() {
        // The backing store scales with the device pixel ratio while the
        // element stays CSS-px sized: without this the browser upscales a
        // CSS-px bitmap on scaled displays and every canvas line reads
        // softer than the scroller's CSS grid around it. Drawing stays in
        // CSS px under setTransform. The element spans the whole drawable
        // view (viewport coverage), not just storage.
        const dpr = this.currentPixelRatio();
        const cssW = this.viewCols * this.metrics.width;
        const cssH = this.viewRows * this.metrics.height;
        this.canvas.width = Math.max(1, Math.round(cssW * dpr));
        this.canvas.height = Math.max(1, Math.round(cssH * dpr));
        this.canvas.style.width = `${cssW}px`;
        this.canvas.style.height = `${cssH}px`;

        // Setting width/height resets context state, so re-apply transform + font
        this.ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
        this.ctx.font = this.metrics.font;
        this.ctx.textBaseline = "middle";
        this.ctx.textAlign = "center";
        
        this.render();
    }

    public updateState(newState: CanvasState) {
        this.state.offChange(this.renderBound);
        this.state = newState;
        this.serverBounds = { ...newState.serverBounds };
        this.state.onChange(this.renderBound);
        // The view persists across swaps (no scroll jumps) but must still
        // cover the new storage at the fixed inset.
        this.coverState();
        this.resize();
    }

    public updateMetrics(metrics: CellMetrics) {
        this.metrics = metrics;
        this.resize();
    }

    /** Fix the state origin inside the surface (host sets this once from
     * STATE_ORIGIN_MARGIN). Content shifts; the element size is untouched
     * unless the state no longer fits, which coverState repairs. */
    public setViewOrigin(col: number, row: number): void {
        this.offsetCol = Number.isFinite(col) ? Math.max(0, Math.floor(col)) : 0;
        this.offsetRow = Number.isFinite(row) ? Math.max(0, Math.floor(row)) : 0;
        this.coverState();
        this.resize();
    }

    /** Current state origin, for host scroll math (mirrors setViewOrigin). */
    public getViewOrigin(): { offsetCol: number; offsetRow: number } {
        return { offsetCol: this.offsetCol, offsetRow: this.offsetRow };
    }

    /** Grow the view to cover storage at the inset (expand-only). */
    private coverState(): void {
        // No viewport info here (NaN cell dims skip the coverage term):
        // this only repairs the storage half of the invariant.
        const need = planCanvasView({
            stateW: this.state.width,
            stateH: this.state.height,
            offsetCol: this.offsetCol,
            offsetRow: this.offsetRow,
            viewCols: this.viewCols,
            viewRows: this.viewRows,
            scrollX: 0,
            scrollY: 0,
            clientW: 0,
            clientH: 0,
            cellW: NaN,
            cellH: NaN,
        });
        this.viewCols = need.viewCols;
        this.viewRows = need.viewRows;
    }

    /** Grow the view to cover storage plus the scrolled viewport
     * (expand-only). Deliberately state-free: margin extension pushes no
     * undo entry and marks nothing dirty. Returns true when the element
     * was resized. */
    public ensureViewForViewport(scrollX: number, scrollY: number, clientW: number, clientH: number): boolean {
        const need = planCanvasView({
            stateW: this.state.width,
            stateH: this.state.height,
            offsetCol: this.offsetCol,
            offsetRow: this.offsetRow,
            viewCols: this.viewCols,
            viewRows: this.viewRows,
            scrollX,
            scrollY,
            clientW,
            clientH,
            cellW: this.metrics.width,
            cellH: this.metrics.height,
        });
        if (need.viewCols === this.viewCols && need.viewRows === this.viewRows) return false;
        this.viewCols = need.viewCols;
        this.viewRows = need.viewRows;
        this.resize();
        return true;
    }

    private cursorCanvas?: HTMLCanvasElement;
    private cursorCell?: PreviewCell;

    public setCursorCanvas(canvas: HTMLCanvasElement) {
        canvas.hidden = true;
        if (canvas.getContext('2d', { alpha: false })) this.cursorCanvas = canvas;
    }

    // Keep pointer motion off the large map bitmap. Draw the tile and its
    // neighbors with the same grid, outline and glyph rules as the map.
    private paintCursor(canvas: HTMLCanvasElement, cell: PreviewCell) {
        const col = this.offsetCol + cell.col;
        const row = this.offsetRow + cell.row;
        if (col < 0 || row < 0 || col >= this.viewCols || row >= this.viewRows) {
            canvas.hidden = true;
            return;
        }
        const { width, height } = this.metrics;
        const dpr = this.currentPixelRatio();
        const left = Math.max(0, col - 1);
        const top = Math.max(0, row - 1);
        const right = Math.min(this.viewCols, col + 2);
        const bottom = Math.min(this.viewRows, row + 2);
        const x = Math.round(left * width * dpr);
        const y = Math.round(top * height * dpr);
        const w = Math.round(right * width * dpr) - x;
        const h = Math.round(bottom * height * dpr) - y;
        if (canvas.width !== w) canvas.width = w;
        if (canvas.height !== h) canvas.height = h;
        canvas.style.width = `${w / dpr}px`;
        canvas.style.height = `${h / dpr}px`;
        canvas.style.transform = `translate(${x / dpr}px, ${y / dpr}px)`;
        const ctx = canvas.getContext('2d')!;
        ctx.setTransform(dpr, 0, 0, dpr, -x, -y);
        ctx.textBaseline = 'middle';
        ctx.textAlign = 'center';
        this.paint(Math.max(0, left - 1), Math.max(0, top - 1),
            Math.min(this.viewCols, right + 1), Math.min(this.viewRows, bottom + 1), ctx, cell);
        canvas.hidden = false;
    }

    public setPreview(
        cells: PreviewCell[],
        move?: { selection: Set<string>; bounds?: ServerBounds; rooms?: Set<string> },
        guide?: { start: Point; end: Point },
    ) {
        if (this.cursorCanvas) {
            if (cells.length === 1 && !move && !guide) {
                if (this.previewBounds || this.movePreview) this.setPreview([]);
                this.cursorCell = cells[0];
                this.paintCursor(this.cursorCanvas, cells[0]);
                return;
            }
            this.cursorCanvas.hidden = true;
            this.cursorCell = undefined;
        }
        this.gradientGuide = guide;
        const previous = this.previewBounds;
        const previousMove = this.movePreview;
        this.movePreview = move;
        const footprint: CellRect = { left: Infinity, top: Infinity, right: -Infinity, bottom: -Infinity };
        this.previewCells.clear();
        const include = (col: number, row: number) => {
            const x = this.offsetCol + col;
            const y = this.offsetRow + row;
            footprint.left = Math.min(footprint.left, x);
            footprint.top = Math.min(footprint.top, y);
            footprint.right = Math.max(footprint.right, x + 1);
            footprint.bottom = Math.max(footprint.bottom, y + 1);
        };
        if (guide) {
            include(guide.start.x, guide.start.y);
            include(guide.end.x, guide.end.y);
        }
        for (const c of cells) {
            this.previewCells.set(`${c.col},${c.row}`, c);
            include(c.col, c.row);
        }
        for (const key of move?.selection ?? []) {
            const point = parseCellKey(key);
            if (point) include(point.col, point.row);
        }
        const next = footprint.left === Infinity ? null : footprint;
        this.previewBounds = next;
        // Paint overlapping previews once. A jump across the map needs
        // only the old and new footprints.
        if (previousMove?.bounds || move?.bounds || previousMove?.rooms || move?.rooms ||
            Boolean(previousMove) !== Boolean(move)) {
            this.render();
        } else if (previous && next && previous.left <= next.right && next.left <= previous.right &&
            previous.top <= next.bottom && next.top <= previous.bottom) {
            this.repaintPreview({
                left: Math.min(previous.left, next.left), top: Math.min(previous.top, next.top),
                right: Math.max(previous.right, next.right), bottom: Math.max(previous.bottom, next.bottom),
            });
        } else {
            if (previous) this.repaintPreview(previous);
            if (next) this.repaintPreview(next);
        }
    }

    private repaintPreview(rect: CellRect): void {
        // Include glyph overhang and both sides of boundary strokes.
        const left = Math.max(0, rect.left - 1);
        const top = Math.max(0, rect.top - 1);
        const right = Math.min(this.viewCols, rect.right + 1);
        const bottom = Math.min(this.viewRows, rect.bottom + 1);
        if (left >= right || top >= bottom) return;
        if (left === 0 && top === 0 && right === this.viewCols && bottom === this.viewRows) {
            this.render();
            return;
        }
        const { width, height } = this.metrics;
        this.ctx.save();
        this.ctx.beginPath();
        this.ctx.rect(left * width, top * height, (right - left) * width, (bottom - top) * height);
        this.ctx.clip();
        this.paint(Math.max(0, left - 1), Math.max(0, top - 1),
            Math.min(this.viewCols, right + 1), Math.min(this.viewRows, bottom + 1));
        this.ctx.restore();
    }

    public clearPreview() {
        if (this.cursorCell || this.previewBounds || this.movePreview) this.setPreview([]);
    }

    public setSelection(cells: Set<string>) {
        // Defensive copy: callers keep mutating their set after handing it
        // over, which would otherwise poison the renderer's outline state.
        this.selectedCells = new Set(cells);
        this.render();
    }

    public getSelectedCells(): Set<string> {
        return this.selectedCells;
    }

    public clearSelection() {
        if (this.selectedCells.size > 0) {
            this.selectedCells = new Set();
            this.render();
        }
    }

    public setRoomCells(cells: Set<string>) {
        this.roomCells = cells;
        this.render();
    }

    public getRoomCells(): Set<string> {
        return this.roomCells;
    }

    public setRoomColor(color: string) {
        this.roomColor = color;
        this.render();
    }

    public setRoomVisible(visible: boolean) {
        this.roomVisible = visible;
        this.render();
    }

    /** Refresh the violet server-grid outline (null hides it). */
    public setServerBounds(rect: ServerBounds | null) {
        this.serverBounds = rect ? { ...rect } : null;
        this.render();
    }

    public render() {
        this.paint(0, 0, this.viewCols, this.viewRows);
        if (this.cursorCanvas && this.cursorCell) this.paintCursor(this.cursorCanvas, this.cursorCell);
    }

    private paint(left: number, top: number, right: number, bottom: number, ctx = this.ctx, cursor?: PreviewCell) {
        const { width, height } = this.metrics;
        const ox = this.offsetCol * width;
        const oy = this.offsetRow * height;

        ctx.fillStyle = '#000000';
        ctx.fillRect(left * width, top * height, (right - left) * width, (bottom - top) * height);

        const bgColors = new Map<string, Path2D>();
        const scale = this.currentPixelRatio();
        const mosaics: { text: string; x: number; y: number; color: string }[] = [];
        const chars = new Map<string, {text: string, x: number, y: number}[]>();
        const overlays: { text: string; x: number; y: number; color: Color; opacity: number }[] = [];
        const underlines: {x: number, y: number, w: number, color: string}[] = [];

        const addBg = (col: number, row: number, r: number, g: number, b: number) => {
            // Transparent markers and plain black both show the cleared canvas.
            if (r < 0 || g < 0 || b < 0) return;
            if (r === 0 && g === 0 && b === 0) return;
            const key = `rgb(${r},${g},${b})`;
            let path = bgColors.get(key);
            if (!path) {
                path = new Path2D();
                bgColors.set(key, path);
            }
            path.rect(col * width, row * height, width, height);
        };

        const addChar = (col: number, row: number, char: string, r: number, g: number, b: number, opacity: number = 1.0, bold?: boolean, italic?: boolean, underline?: boolean) => {
            if (!char || char === ' ') return;
            const color = opacity === 1 ? `rgb(${r},${g},${b})` : `rgba(${r},${g},${b},${opacity})`;
            if (isMosaic(char)) {
                mosaics.push({ text: char, x: col * width, y: row * height, color });
            } else {
                const key = `${color}|${bold ? 'b' : ''}${italic ? 'i' : ''}`;
                let list = chars.get(key);
                if (!list) {
                    list = [];
                    chars.set(key, list);
                }
                list.push({ text: char, x: col * width + width / 2, y: row * height + height / 2 });
            }

            if (underline) {
                underlines.push({ x: col * width, y: row * height + height - 2, w: width, color });
            }
        };

        let brushCursor: PreviewCell | undefined;
        // The grid covers empty margins, but only storage and tool previews contain ink.
        const boundsToPaint = cursor ? { left, top, right, bottom } : this.previewBounds;
        const firstCol = Math.max(left, Math.min(this.offsetCol, boundsToPaint?.left ?? Infinity));
        const firstRow = Math.max(top, Math.min(this.offsetRow, boundsToPaint?.top ?? Infinity));
        const endCol = Math.min(right, Math.max(this.offsetCol + this.state.width, boundsToPaint?.right ?? 0));
        const endRow = Math.min(bottom, Math.max(this.offsetRow + this.state.height, boundsToPaint?.bottom ?? 0));
        for (let row = firstRow; row < endRow; row++) {
            for (let col = firstCol; col < endCol; col++) {
                const scol = col - this.offsetCol;
                const srow = row - this.offsetRow;
                const preview = cursor
                    ? (cursor.col === scol && cursor.row === srow ? cursor : undefined)
                    : this.previewCells.get(`${scol},${srow}`);
                const cell = preview?.cell ?? this.state.getCompositeCell(scol, srow);
                if (!cell) continue;
                if (preview?.brushCursor) brushCursor = preview;
                const opacity = preview && !preview.brushCursor && !this.movePreview ? 0.7 : 1.0;

                // Resolve the transparent-background marker on the preview path
                // exactly like getCompositeCell does, so a raw transparent
                // preview cell never emits invalid CSS such as rgb(-1,-1,-1).
                const bg: Color = cell.bg[0] === -1 ? [0, 0, 0] : cell.bg;
                addBg(col, row, bg[0], bg[1], bg[2]);
                addChar(col, row, cell.char, cell.fg[0], cell.fg[1], cell.fg[2], preview?.overlayOnly ? 1 : opacity, cell.bold, cell.italic, cell.underline);
                if (cell.overlay) {
                    overlays.push({
                        text: cell.overlay.char,
                        x: col * width + width / 2,
                        y: row * height + height / 2,
                        color: cell.overlay.fg,
                        opacity,
                    });
                }
            }
        }

        for (const [color, path] of bgColors.entries()) {
            ctx.fillStyle = color;
            ctx.fill(path);
        }

        // Foreground and background can trade places between adjacent
        // mosaic tiles. Keep both beneath the same unbroken editor grid.
        for (const tile of mosaics) {
            ctx.fillStyle = tile.color;
            drawMosaic(ctx, tile.text, tile.x, tile.y, width, height, scale);
        }

        // Enhance grid lines over everything but text.
        // Half-pixel boundaries keep 1px strokes crisp: integer coords
        // would straddle two pixels and smear into a dimmer 2px line.
        ctx.strokeStyle = '#222';
        ctx.lineWidth = 1;
        ctx.beginPath();
        for (let col = Math.max(1, left); col < right; col++) {
            ctx.moveTo(col * width + 0.5, top * height);
            ctx.lineTo(col * width + 0.5, bottom * height);
        }
        for (let row = Math.max(1, top); row < bottom; row++) {
            ctx.moveTo(left * width, row * height + 0.5);
            ctx.lineTo(right * width, row * height + 0.5);
        }
        ctx.stroke();

        // Violet server-grid outline, under the room and selection overlays.
        const bounds = this.movePreview?.bounds ?? this.serverBounds;
        if (bounds) {
            ctx.strokeStyle = SERVER_BOUNDS_COLOR;
            ctx.lineWidth = 2;
            ctx.strokeRect(ox + bounds.col * width, oy + bounds.row * height, bounds.w * width, bounds.h * height);
        }

        const cellsInPaint = (cells: Set<string>): Set<string> => {
            if ((right - left) * (bottom - top) >= cells.size) return cells;
            const visible = new Set<string>();
            for (let y = top; y < bottom; y++) {
                for (let x = left; x < right; x++) {
                    const key = `${x - this.offsetCol},${y - this.offsetRow}`;
                    if (cells.has(key)) visible.add(key);
                }
            }
            return visible;
        };
        const strokeCellOutlines = (cells: Set<string>) => {
            ctx.beginPath();
            for (const key of cells) {
                const parsed = parseCellKey(key);
                if (!parsed) continue;
                const col = parsed.col;
                const row = parsed.row;
                const x = ox + col * width;
                const y = oy + row * height;
                ctx.moveTo(x, y);
                ctx.lineTo(x + width, y);
                ctx.moveTo(x + width, y);
                ctx.lineTo(x + width, y + height);
                ctx.moveTo(x + width, y + height);
                ctx.lineTo(x, y + height);
                ctx.moveTo(x, y + height);
                ctx.lineTo(x, y);
            }
            ctx.stroke();
        };

        const roomCells = this.movePreview?.rooms ?? this.roomCells;
        if (this.roomVisible && roomCells.size > 0) {
            // Subtle fill first, so every room cell — interior ones included —
            // reads as a room and a deletion visibly empties the square.
            ctx.save();
            ctx.globalAlpha = 0.16;
            ctx.fillStyle = this.roomColor;
            const rooms = cellsInPaint(roomCells);
            for (const key of rooms) {
                const parsed = parseCellKey(key);
                if (!parsed) continue;
                ctx.fillRect(ox + parsed.col * width, oy + parsed.row * height, width, height);
            }
            ctx.restore();
            // Union boundary, not per-cell boxes: shared edges belong to no
            // room once drawn, so a deleted square keeps no outline.
            ctx.strokeStyle = this.roomColor;
            ctx.lineWidth = 2;
            ctx.beginPath();
            for (const [x1, y1, x2, y2] of roomBoundaryEdges(rooms)) {
                ctx.moveTo(ox + x1 * width, oy + y1 * height);
                ctx.lineTo(ox + x2 * width, oy + y2 * height);
            }
            ctx.stroke();
        }

        const selection = this.movePreview?.selection ?? this.selectedCells;
        if (selection.size > 0) {
            ctx.strokeStyle = '#FFCC00';
            ctx.lineWidth = 2;
            strokeCellOutlines(cellsInPaint(selection));
        }

        const baseFont = this.metrics.font;

        for (const [key, list] of chars.entries()) {
            const [colorKey] = key.split('|');
            const hasBold = key.includes('|b');
            const hasItalic = key.includes('i');
            let fontStr = '';
            if (hasBold && hasItalic) fontStr = `bold italic ${baseFont}`;
            else if (hasBold) fontStr = `bold ${baseFont}`;
            else if (hasItalic) fontStr = `italic ${baseFont}`;
            else fontStr = baseFont;

            ctx.font = fontStr;
            ctx.fillStyle = colorKey;
            for (const item of list) {
                ctx.fillText(item.text, item.x, item.y);
            }
        }

        if (underlines.length > 0) {
            ctx.lineWidth = 1;
            for (const ul of underlines) {
                ctx.beginPath();
                ctx.strokeStyle = ul.color;
                ctx.moveTo(ul.x, ul.y);
                ctx.lineTo(ul.x + ul.w, ul.y);
                ctx.stroke();
            }
        }

        ctx.font = baseFont;
        for (const { text, x, y, color, opacity } of overlays) {
            ctx.save();
            ctx.beginPath();
            ctx.rect(x - width / 2, y - height / 2, width, height);
            ctx.clip();
            ctx.fillStyle = `rgba(${color.join(',')},${opacity})`;
            if (isMosaic(text)) drawMosaic(ctx, text, x - width / 2, y - height / 2, width, height, scale);
            else ctx.fillText(text, x, y, width);
            ctx.restore();
        }

        if (brushCursor) {
            ctx.save();
            ctx.strokeStyle = '#fff';
            ctx.lineWidth = 1;
            ctx.strokeRect(ox + brushCursor.col * width + 0.5, oy + brushCursor.row * height + 0.5,
                width - 1, height - 1);
            ctx.restore();
        }

        if (this.gradientGuide) {
            const { start, end } = this.gradientGuide;
            const x = ox + (start.x + 0.5) * width;
            const y = oy + (start.y + 0.5) * height;
            const ex = ox + (end.x + 0.5) * width;
            const ey = oy + (end.y + 0.5) * height;
            ctx.save();
            ctx.beginPath();
            ctx.moveTo(x, y);
            ctx.lineTo(ex, ey);
            ctx.strokeStyle = '#000b';
            ctx.lineWidth = 3;
            ctx.stroke();
            ctx.strokeStyle = '#fff';
            ctx.lineWidth = 1;
            ctx.setLineDash([4, 3]);
            ctx.stroke();
            ctx.setLineDash([]);
            ctx.fillStyle = '#111';
            ctx.beginPath();
            ctx.arc(x, y, 4, 0, Math.PI * 2);
            if (x !== ex || y !== ey) ctx.rect(ex - 3, ey - 3, 6, 6);
            ctx.fill();
            ctx.stroke();
            ctx.restore();
        }
    }
}
