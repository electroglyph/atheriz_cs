import { Tool, ToolContext } from './Tool';
import { Point, Cell, ServerBounds } from '../types';
import { cellEquals, cellHasContent } from '../utils/colors';
import { parseCellKey } from '../utils/cellKeys';
import { ensureToolCapacity, planCapacityFor } from '../canvas/ensureCapacity';
import { cloneCell } from '../state/CanvasState';

interface CellUpdate {
    col: number;
    row: number;
    cell: Cell;
}

const clearedCell: Cell = { char: '', fg: [204, 204, 204], bg: [-1, -1, -1] };

export class MoveTool implements Tool {
    private anchor: Point | null = null;
    private movingCells: CellUpdate[] = [];
    private hasSelection = false;
    private copying = false;

    onMouseDown(ctx: ToolContext, cell: Point): void {
        this.anchor = cell;
        this.movingCells = [];
        const selected = ctx.renderer.getSelectedCells();
        this.hasSelection = selected.size > 0;
        const layer = ctx.state.getActiveLayer();

        const copy = this.hasSelection ? ctx.selectionSync?.copyForMove?.(ctx) : undefined;
        this.copying = !!copy;
        if (copy) {
            this.movingCells = [...copy];
        } else if (this.hasSelection) {
            // Keep blank cells inside the selection so rooms and intentionally
            // selected blank areas move along with the artwork.
            for (const key of selected) {
                const point = parseCellKey(key);
                if (!point) continue;
                this.movingCells.push({ ...point, cell: cloneCell(ctx.state.getCell(point.col, point.row) ?? clearedCell) });
            }
        } else {
            for (let row = 0; row < ctx.state.height; row++) {
                for (let col = 0; col < ctx.state.width; col++) {
                    const cell = layer.cells[row][col];
                    if (cellHasContent(cell, ctx.state.activeLayerIndex === 0)) {
                        this.movingCells.push({ col, row, cell: cloneCell(cell) });
                    }
                }
            }
            for (const [key, cell] of layer.overflowCells ?? []) {
                const point = parseCellKey(key);
                if (point) this.movingCells.push({ ...point, cell: cloneCell(cell) });
            }
        }
    }

    private planMove(ctx: ToolContext, dx: number, dy: number) {
        const dest = this.movingCells.map(({ col, row, cell }) => ({ col: col + dx, row: row + dy, cell }));
        const { growth, dropped } = planCapacityFor(ctx.state.width, ctx.state.height, dest);
        const droppedKeys = new Set(dropped.map(({ col, row }) => `${col},${row}`));
        const minCol = -growth.addedLeft;
        const minRow = -growth.addedTop;
        const endCol = ctx.state.width + growth.addedRight;
        const endRow = ctx.state.height + growth.addedBottom;
        const updates = new Map<string, CellUpdate>();
        if (!this.copying) {
            for (const { col, row } of this.movingCells) {
                if (col >= minCol && col < endCol && row >= minRow && row < endRow) {
                    updates.set(`${col},${row}`, { col, row, cell: clearedCell });
                }
            }
        }

        const selection = new Set<string>();
        const moveRooms = !this.copying && !ctx.state.getActiveLayer().artworkOnly;
        const moves = [];
        const bounds = ctx.state.serverBounds;
        let left = bounds.col, top = bounds.row, right = left + bounds.w, bottom = top + bounds.h;
        for (const update of dest) {
            const { col, row } = update;
            const key = `${col},${row}`;
            if (droppedKeys.has(key)) continue;
            updates.set(key, update);
            if (this.hasSelection) selection.add(key);
            if (moveRooms) moves.push({ fromCol: col - dx, fromRow: row - dy, toCol: col, toRow: row });
            left = Math.min(left, col);
            top = Math.min(top, row);
            right = Math.max(right, col + 1);
            bottom = Math.max(bottom, row + 1);
        }

        const expandedBounds: ServerBounds | undefined =
            left === bounds.col && top === bounds.row && right === bounds.col + bounds.w && bottom === bounds.row + bounds.h
                ? undefined
                : { col: left, row: top, w: right - left, h: bottom - top };

        const rooms = moveRooms && ctx.onCellsMoved ? ctx.renderer.getRoomCells() : undefined;
        const roomMoves = rooms ? moves.filter(({ fromCol, fromRow }) => rooms.has(`${fromCol},${fromRow}`)) : [];
        const batch = [...updates.values()].filter(({ col, row, cell }) => {
            if (this.copying) return true;
            const current = ctx.state.getCell(col, row);
            return !current || !cellEquals(current, cell);
        });
        return { dest, batch, selection, moves, moveRooms, roomMoves, rooms, expandedBounds };
    }

    onDrag(ctx: ToolContext, _from: Point, to: Point): void {
        if (!this.anchor) return;
        const dx = to.x - this.anchor.x;
        const dy = to.y - this.anchor.y;
        if (dx === 0 && dy === 0) {
            ctx.renderer.clearPreview();
            return;
        }

        const plan = this.planMove(ctx, dx, dy);
        if (!plan.batch.length && !plan.roomMoves.length) {
            ctx.renderer.clearPreview();
            return;
        }
        const cells = plan.batch.map(({ col, row, cell }) => ({
            col, row, cell: ctx.state.getCompositeCell(col, row, cell, true, this.copying ? 'top' : 'active') ?? cell,
        }));
        let rooms: Set<string> | undefined;
        if (plan.roomMoves.length) {
            rooms = new Set(plan.rooms);
            for (const move of plan.roomMoves) rooms.delete(`${move.fromCol},${move.fromRow}`);
            for (const move of plan.roomMoves) rooms.add(`${move.toCol},${move.toRow}`);
        }
        ctx.renderer.setPreview(cells, { selection: plan.selection, bounds: plan.expandedBounds, rooms });
    }

    onMouseUp(ctx: ToolContext, cell: Point): void {
        if (!this.anchor) return;
        const dx = cell.x - this.anchor.x;
        const dy = cell.y - this.anchor.y;
        ctx.renderer.clearPreview();
        const plan = dx || dy ? this.planMove(ctx, dx, dy) : undefined;
        this.anchor = null;
        this.movingCells = [];
        if (!plan || (!plan.batch.length && !plan.roomMoves.length)) return;

        const cap = ensureToolCapacity(ctx, plan.dest, { keepViewPosition: true });
        const { col: shiftCol, row: shiftRow } = cap.shift;
        if (!cap.pushed) ctx.undoStack.push(ctx.state);

        if (this.copying) {
            ctx.state.addPasteLayer();
        } else if (plan.moveRooms) {
            // Report before painting so the host can snapshot the pre-move tiles.
            ctx.onCellsMoved?.(plan.moves.map(({ fromCol, fromRow, toCol, toRow }) => ({
                fromCol: fromCol + shiftCol, fromRow: fromRow + shiftRow,
                toCol: toCol + shiftCol, toRow: toRow + shiftRow,
            })));
        }
        ctx.state.applyBatch(plan.batch.map(({ col, row, cell }) => ({ col: col + shiftCol, row: row + shiftRow, cell })));

        if (this.hasSelection) {
            const selection = new Set<string>();
            for (const key of plan.selection) {
                const { col, row } = parseCellKey(key)!;
                selection.add(`${col + shiftCol},${row + shiftRow}`);
            }
            ctx.renderer.setSelection(selection);
            ctx.selectionSync?.setSelection(selection);
        }
    }

    onHover(_ctx: ToolContext, _cell: Point): void {}
    onMouseLeave(_ctx: ToolContext): void {}
}
