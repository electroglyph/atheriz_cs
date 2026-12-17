import { cellEquals } from '../utils/colors';
import { Cell, Point } from '../types';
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

export function previewPaintedCells(ctx: ToolContext, updates: PaintUpdate[], guide?: { start: Point; end: Point }): void {
    const previews = updates.map(({ col, row, cell }) => {
        const composite = ctx.appState.drawOverlay ? ctx.state.getCompositeCell(col, row, cell) : null;
        return { col, row, cell: composite ?? cell, ...(composite && { overlayOnly: true }) };
    });
    if (guide) ctx.renderer.setPreview(previews, undefined, guide);
    else ctx.renderer.setPreview(previews);
}

export function previewPaint(ctx: ToolContext, updates: PaintUpdate[]): void {
    previewPaintedCells(ctx, paintUpdates(ctx, updates));
}

export function commitPaint(ctx: ToolContext, updates: PaintUpdate[], undoRecorded: boolean): boolean {
    if (!updates.some(({ col, row, cell }) => {
        const current = ctx.state.getCell(col, row);
        return !current || !cellEquals(current, cell);
    })) return false;
    if (!undoRecorded) ctx.undoStack.push(ctx.state);
    ctx.state.applyBatch(updates);
    return true;
}

export function shapeCorners(ctx: ToolContext, from: Point, to: Point): [Point, Point] {
    let dx = to.x - from.x;
    let dy = to.y - from.y;
    if (ctx.modifiers.shiftKey) {
        const size = Math.max(Math.abs(dx), Math.abs(dy));
        dx = dx < 0 ? -size : size;
        dy = dy < 0 ? -size : size;
    }
    const start = ctx.modifiers.altKey ? { x: from.x - dx, y: from.y - dy } : from;
    return [start, { x: from.x + dx, y: from.y + dy }];
}
