import { paintCell } from './paint';
import { Tool, ToolContext } from './Tool';
import { Point, Cell } from '../types';
import { getLinePoints } from '../utils/geometry';
import { cellEquals } from '../utils/colors';
import { ensureToolCapacity } from '../canvas/ensureCapacity';

export class BrushTool implements Tool {
    private paintedCells: Set<string> = new Set();
    private undoPushed = false;
    
    private getPreviewCell(ctx: ToolContext): Cell {
        return {
            char: ctx.appState.selectedChar,
            fg: ctx.appState.fgColor,
            bg: ctx.appState.bgColor
        };
    }

    onMouseDown(ctx: ToolContext, cell: Point): void {
        this.paintedCells.clear();
        this.undoPushed = false;

        // Grow the viewport past the violet line instead of clipping;
        // only 2048-capped points are still dropped. Paint in the
        // post-growth frame: left/top inserts shift every stored coord.
        const cap = ensureToolCapacity(ctx, [{ col: cell.x, row: cell.y }]);
        if (cap.pushed) this.undoPushed = true;
        const at = { x: cell.x + cap.shift.col, y: cell.y + cap.shift.row };
        if (cap.dropped.has(`${at.x},${at.y}`)) {
            this.paintedCells.add(`${at.x},${at.y}`);
            return;
        }

        const cellData = paintCell(ctx, at.x, at.y, this.getPreviewCell(ctx));
        const current = ctx.state.getCell(at.x, at.y);
        if (!current || !cellEquals(current, cellData)) {
            if (!this.undoPushed) {
                ctx.undoStack.push(ctx.state);
                this.undoPushed = true;
            }
            ctx.state.setCell(at.x, at.y, cellData);
        }
        this.paintedCells.add(`${at.x},${at.y}`);
    }

    onDrag(ctx: ToolContext, from: Point, to: Point): void {
        const points = getLinePoints(from, to);
        const ink = this.getPreviewCell(ctx);
        const updates: {col: number, row: number, cell: Cell}[] = [];

        // Grow once for the whole stroke so the line stays continuous, then
        // paint in the post-growth frame (see onMouseDown).
        const fresh = points.filter(p => !this.paintedCells.has(`${p.x},${p.y}`));
        const cap = ensureToolCapacity(ctx, fresh.map(p => ({ col: p.x, row: p.y })), {
            undoRecorded: this.undoPushed,
        });
        if (cap.pushed) this.undoPushed = true;

        // Previous keys refer to the old canvas. Equality checks skip repainted cells.
        if (cap.shift.col || cap.shift.row) this.paintedCells.clear();
        for (const p of points) {
            const sx = p.x + cap.shift.col;
            const sy = p.y + cap.shift.row;
            const key = `${sx},${sy}`;
            if (this.paintedCells.has(key)) continue;
            this.paintedCells.add(key);

            // Drop only 2048-capped points instead of clipping at the edge.
            if (cap.dropped.has(key)) continue;

            const cellData = paintCell(ctx, sx, sy, ink);
            const current = ctx.state.getCell(sx, sy);
            if (!current || !cellEquals(current, cellData)) {
                updates.push({ col: sx, row: sy, cell: cellData });
            }
        }
        
        if (updates.length > 0) {
            if (!this.undoPushed) {
                ctx.undoStack.push(ctx.state);
                this.undoPushed = true;
            }
            ctx.state.applyBatch(updates);
        }
    }

    onMouseUp(_ctx: ToolContext, _cell: Point): void {
        this.paintedCells.clear();
    }

    onHover(ctx: ToolContext, cell: Point): void {
        const { x: col, y: row } = cell;
        const ink = paintCell(ctx, col, row, this.getPreviewCell(ctx));
        const composite = ctx.state.getCompositeCell(col, row, ink, true);
        ctx.renderer.setPreview([{ col, row, cell: composite ?? ink, brushCursor: true }]);
    }

    onMouseLeave(ctx: ToolContext): void {
        ctx.renderer.clearPreview();
    }
}
