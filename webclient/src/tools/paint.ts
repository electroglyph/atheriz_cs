import { Cell } from '../types';
import { makeOverlay } from '../utils/cellOverlay';
import { ToolContext } from './Tool';

interface PaintUpdate {
    col: number;
    row: number;
    cell: Cell;
}

export function paintCell(ctx: ToolContext, col: number, row: number, ink: Cell): Cell {
    const current = ctx.state.getCell(col, row);
    if (!ctx.appState.drawOverlay) return current?.overlay ? { ...ink, overlay: current.overlay } : ink;
    const base: Cell = current ?? { char: '', fg: [204, 204, 204], bg: [-1, -1, -1] };
    const overlay = makeOverlay(ink.char, ink.fg);
    return ink.char.trim() && !overlay ? base : { ...base, overlay };
}

export function paintUpdates(ctx: ToolContext, updates: PaintUpdate[]): PaintUpdate[] {
    return updates.map(({ col, row, cell }) => ({ col, row, cell: paintCell(ctx, col, row, cell) }));
}

export function previewPaintedCells(ctx: ToolContext, updates: PaintUpdate[]): void {
    const previews = updates.map(({ col, row, cell }) => {
        const composite = ctx.appState.drawOverlay ? ctx.state.getCompositeCell(col, row, cell) : null;
        return { col, row, cell: composite ?? cell, ...(composite && { overlayOnly: true }) };
    });
    ctx.renderer.setPreview(previews);
}

export function previewPaint(ctx: ToolContext, updates: PaintUpdate[]): void {
    previewPaintedCells(ctx, paintUpdates(ctx, updates));
}
