import { commitPaint, paintCell, previewPaintedCells } from './paint';
import { Tool, ToolContext } from './Tool';
import { Point, Cell, Color } from '../types';
import { parseCellKey } from '../utils/cellKeys';
import { ensureToolCapacity } from '../canvas/ensureCapacity';
import { createGradient } from './gradient';

export class FillTool implements Tool {
    private anchor: Point | null = null;
    private currentTarget: Point | null = null;
    private fillCells: Set<string> = new Set();
    /** True when the gradient gesture already pushed undo for growth. */
    private gradientGrew = false;

    private usesOverlay(ctx: ToolContext): boolean {
        // Both colors belong to the base tile. An overlay only has a foreground.
        return !!ctx.appState.drawOverlay && ctx.appState.fillMode !== 'both';
    }

    private isEmptyCell(cell: Cell, overlayMode: boolean | undefined): boolean {
        if (overlayMode) return !cell.overlay;
        const hasChar = cell.char && cell.char.trim() !== '';
        // Only the transparent marker counts as "no background": an opaque
        // black bg is ink (matches GradientTool/CanvasState.setCell).
        const hasBg = cell.bg[0] !== -1;
        return !hasChar && !hasBg;
    }

    private floodFill(ctx: ToolContext, start: Point): Set<string> {
        const layer = ctx.state.getActiveLayer();
        const overlayMode = this.usesOverlay(ctx);
        // Flood stays inside the violet server-grid rect, not the full
        // viewport: with default full-canvas bounds this matches the old
        // behavior exactly. The seed is expanded into the rect first (see
        // onMouseDown), so clicking outside the line grows the grid.
        const b = ctx.state.serverBounds;
        const minX = b.col;
        const minY = b.row;
        const maxX = b.col + b.w;
        const maxY = b.row + b.h;
        const visited = new Set<string>();
        const queue: Point[] = [start];
        let qIdx = 0;
        let reachedBorder = false;

        while (qIdx < queue.length) {
            const p = queue[qIdx++]!;
            const k = `${p.x},${p.y}`;

            if (visited.has(k)) continue;
            if (p.x < minX || p.x >= maxX || p.y < minY || p.y >= maxY) {
                reachedBorder = true;
                continue;
            }

            const cell = layer.cells[p.y][p.x];
            if (!this.isEmptyCell(cell, overlayMode)) continue;

            visited.add(k);

            queue.push({ x: p.x - 1, y: p.y });
            queue.push({ x: p.x + 1, y: p.y });
            queue.push({ x: p.x, y: p.y - 1 });
            queue.push({ x: p.x, y: p.y + 1 });
        }

        if (reachedBorder) {
            return this.getOutsideEmptyCells(ctx);
        }

        return visited;
    }

    private getOutsideEmptyCells(ctx: ToolContext): Set<string> {
        const layer = ctx.state.getActiveLayer();
        const overlayMode = this.usesOverlay(ctx);
        const b = ctx.state.serverBounds;
        const minX = b.col;
        const minY = b.row;
        const maxX = b.col + b.w;
        const maxY = b.row + b.h;
        const outside = new Set<string>();
        const visited = new Set<string>();
        const queue: Point[] = [];
        let qIdx = 0;

        for (let x = minX; x < maxX; x++) {
            queue.push({ x, y: minY });
            queue.push({ x, y: maxY - 1 });
        }
        for (let y = minY + 1; y < maxY - 1; y++) {
            queue.push({ x: minX, y });
            queue.push({ x: maxX - 1, y });
        }

        while (qIdx < queue.length) {
            const p = queue[qIdx++]!;
            const k = `${p.x},${p.y}`;

            if (visited.has(k)) continue;
            if (p.x < minX || p.x >= maxX || p.y < minY || p.y >= maxY) continue;

            visited.add(k);

            const cell = layer.cells[p.y][p.x];
            if (!this.isEmptyCell(cell, overlayMode)) continue;

            outside.add(k);

            queue.push({ x: p.x - 1, y: p.y });
            queue.push({ x: p.x + 1, y: p.y });
            queue.push({ x: p.x, y: p.y - 1 });
            queue.push({ x: p.x, y: p.y + 1 });
        }

        return outside;
    }

    onMouseDown(ctx: ToolContext, cell: Point): void {
        this.gradientGrew = false;

        // A seed outside the violet line grows the grid to include it
        // first, then the flood runs inside the (possibly expanded) rect.
        // A selected region outside the line grows it the same way.
        const selected = ctx.renderer.getSelectedCells();
        const wanted = selected.size ? [] : [{ col: cell.x, row: cell.y }];
        for (const k of selected) {
            const parsed = parseCellKey(k);
            if (parsed) wanted.push({ col: parsed.col, row: parsed.row });
        }
        const cap = ensureToolCapacity(ctx, wanted);
        if (!cap.points.length) return;
        // Flood in the post-growth frame (see BrushTool.onMouseDown).
        const seed = { x: cell.x + cap.shift.col, y: cell.y + cap.shift.row };

        const targets = selected.size
            ? new Set(cap.points.map(({ col, row }) => `${col},${row}`))
            : this.floodFill(ctx, seed);
        if (ctx.appState.fillMode === 'gradient') {
            this.anchor = seed;
            this.currentTarget = seed;
            this.fillCells = targets;
            this.gradientGrew = cap.pushed;
            this.renderPreview(ctx);
        } else {
            const updates = this.applyFill(ctx, targets);
            commitPaint(ctx, updates, cap.pushed);
            this.anchor = null;
            this.fillCells = new Set();
        }
    }

    onDrag(ctx: ToolContext, _from: Point, to: Point): void {
        if (ctx.appState.fillMode !== 'gradient' || !this.anchor) return;
        this.currentTarget = to;
        this.renderPreview(ctx);
    }

    onMouseUp(ctx: ToolContext, cell: Point): void {
        if (ctx.appState.fillMode !== 'gradient' || !this.anchor) return;
        this.currentTarget = cell;

        ctx.renderer.clearPreview();

        const updates = this.applyGradientFill(ctx, this.anchor, this.currentTarget);
        commitPaint(ctx, updates, this.gradientGrew);

        this.anchor = null;
        this.currentTarget = null;
        this.fillCells = new Set();
    }

    onHover(_ctx: ToolContext, _cell: Point): void {}

    onMouseLeave(ctx: ToolContext): void {
        if (!this.anchor) {
            ctx.renderer.clearPreview();
        }
    }

    private renderPreview(ctx: ToolContext) {
        if (!this.anchor || !this.currentTarget || this.fillCells.size === 0) return;
        const updates = this.applyGradientFill(ctx, this.anchor, this.currentTarget);
        previewPaintedCells(ctx, updates, { start: this.anchor, end: this.currentTarget });
    }

    private applyFill(ctx: ToolContext, targets: Set<string>): { col: number, row: number, cell: Cell }[] {
        const mode = ctx.appState.fillMode;
        const layer = ctx.state.getActiveLayer();
        const overlayMode = this.usesOverlay(ctx);
        const updates: { col: number, row: number, cell: Cell }[] = [];

        for (const k of targets) {
            const parsed = parseCellKey(k);
            if (!parsed) continue;
            const col = parsed.col;
            const row = parsed.row;
            if (col < 0 || col >= ctx.state.width || row < 0 || row >= ctx.state.height) continue;

            const existing = layer.cells[row][col];
            if (overlayMode) {
                const char = mode === 'brush' ? ctx.appState.selectedChar : existing.overlay?.char ?? ctx.appState.selectedChar;
                const fg = mode === 'background' ? ctx.appState.bgColor : ctx.appState.fgColor;
                updates.push({ col, row, cell: paintCell(ctx, col, row, { ...existing, char, fg }) });
                continue;
            }
            const newCell: Cell = { ...existing };

            if (mode === 'brush') {
                newCell.char = ctx.appState.selectedChar;
            }
            if (mode === 'brush' || mode === 'foreground' || mode === 'both') {
                newCell.fg = [...ctx.appState.fgColor] as Color;
            }
            if (mode === 'brush' || mode === 'background' || mode === 'both') {
                newCell.bg = [...ctx.appState.bgColor] as Color;
            }

            updates.push({ col, row, cell: newCell });
        }

        return updates;
    }

    private applyGradientFill(ctx: ToolContext, start: Point, end: Point): { col: number, row: number, cell: Cell }[] {
        const layer = ctx.state.getActiveLayer();
        const updates: { col: number, row: number, cell: Cell }[] = [];

        const gradient = createGradient(ctx, start, end);
        for (const k of this.fillCells) {
            const parsed = parseCellKey(k);
            if (!parsed) continue;
            const col = parsed.col;
            const row = parsed.row;
            if (col < 0 || col >= ctx.state.width || row < 0 || row >= ctx.state.height) continue;

            const existing = layer.cells[row][col];

            updates.push({ col, row, cell: gradient(col, row, existing) });
        }
        return updates;
    }
}
