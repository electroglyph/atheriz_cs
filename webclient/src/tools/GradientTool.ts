import { commitPaint, previewPaintedCells } from './paint';
import { Tool, ToolContext } from './Tool';
import { Point, Cell } from '../types';
import { createGradient } from './gradient';

export class GradientTool implements Tool {
    private anchor: Point | null = null;
    private currentTarget: Point | null = null;

    private strokeSelection?: ReadonlySet<string>;

    onMouseDown(ctx: ToolContext, cell: Point): void {
        this.strokeSelection = ctx.renderer.getSelectedCells();
        this.anchor = cell;
        this.currentTarget = cell;
        this.renderPreview(ctx);
    }

    onDrag(ctx: ToolContext, _from: Point, to: Point): void {
        if (!this.anchor) return;
        this.currentTarget = to;
        this.renderPreview(ctx);
    }

    onMouseUp(ctx: ToolContext, cell: Point): void {
        if (!this.anchor) return;
        this.currentTarget = cell;
        
        ctx.renderer.clearPreview();
        
        const updates = this.getGradientUpdates(ctx, this.anchor, this.currentTarget);
        commitPaint(ctx, updates, false);

        this.strokeSelection = undefined;
        this.anchor = null;
        this.currentTarget = null;
    }

    onHover(_ctx: ToolContext, _cell: Point): void {
        // We don't render a hover symbol for the gradient tool unless dragging
    }

    onMouseLeave(ctx: ToolContext): void {
        if (!this.anchor) {
            ctx.renderer.clearPreview();
        }
    }

    private renderPreview(ctx: ToolContext) {
        if (!this.anchor || !this.currentTarget) return;
        const updates = this.getGradientUpdates(ctx, this.anchor, this.currentTarget);
        previewPaintedCells(ctx, updates, { start: this.anchor, end: this.currentTarget });
    }

    private getGradientUpdates(ctx: ToolContext, start: Point, end: Point): {col: number, row: number, cell: Cell}[] {
        const updates: {col: number, row: number, cell: Cell}[] = [];
        
        const gradient = createGradient(ctx, start, end);
        const activeLayer = ctx.state.getActiveLayer();
        // Recolor the violet server-grid rect, not the full viewport.
        const bounds = ctx.state.serverBounds;
        const minC = bounds.col;
        const minR = bounds.row;
        const maxC = bounds.col + bounds.w;
        const maxR = bounds.row + bounds.h;
        const selected = this.strokeSelection ?? ctx.renderer.getSelectedCells();
        const hasSelection = selected.size > 0;

        for (let r = minR; r < maxR; r++) {
            for (let c = minC; c < maxC; c++) {
                const existingCell = activeLayer.cells[r][c];
                
                const hasChar = existingCell.char && existingCell.char.trim() !== '';
                const hasBg = existingCell.bg && existingCell.bg[0] !== -1;
                
                if (!hasChar && !hasBg && !existingCell.overlay) continue;
                if (hasSelection && !selected.has(`${c},${r}`)) continue;
                
                updates.push({ col: c, row: r, cell: gradient(c, r, existingCell) });
            }
        }
        return updates;
    }
}
