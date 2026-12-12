import { WebSocketConnection, WebSocketLike } from './webclient/connection';
import { ConnectionState, WireMessage } from './webclient/types';
import { CanvasState } from './state/CanvasState';
import { Cell, Color, ServerBounds } from './types';
import { overlayEscape } from './utils/cellOverlay';
import { EditorSettings } from './editorSettings';
import { parseAnsiSymbol, stripAnsi, wrapLegendSymbol, DEFAULT_FG, TRANSPARENT } from './utils/ansiParser';

export interface MapEditExit {
    name: string;
    aliases: string[];
    coord: [string, number, number, number];
}

export interface MapRoom {
    x: number;
    y: number;
    /** Custom display name when set, else the coord-derived node name. */
    name?: string;
    desc?: string;
    exits: MapEditExit[];
}

/** One exit in a set-exits save: full replacement entry for a room link. */
export interface MapExitEdit {
    name: string;
    aliases: string[];
    coord: [string, number, number, number];
}

/** Exit-coord textbox format, matching the engine's Coord shape:
 * `(Area,x,y,z)`. Round-trips through parseExitCoord. */
export function formatExitCoord(area: string, x: number, y: number, z: number): string {
    return `(${area},${x},${y},${z})`;
}

/** Parse a `(Area,x,y,z)` coord textbox back, or null when malformed. */
export function parseExitCoord(text: string): { area: string; x: number; y: number; z: number } | null {
    const match = /^\(([^,()]+),(-?\d+),(-?\d+),(-?\d+)\)$/.exec(text.trim());
    if (!match) return null;
    return { area: match[1], x: Number(match[2]), y: Number(match[3]), z: Number(match[4]) };
}

export interface MapLegendEntry {
    symbol: string;
    desc: string | null;
    coord: [number, number] | null;
    show: boolean;
    fg?: Color | null;
    bg?: Color | null;
}

export interface MapEditPayload {
    area: string;
    z: number;
    grid: [number, number, string][];
    rooms?: MapRoom[];
    legend?: MapLegendEntry[];
    playerSymbol?: string;
    /** Saved editor chrome from a previous save; restored on open. */
    editorSettings?: EditorSettings;
}

/** One edited cell sent back to the engine:
 * `[x, y, char, fg, bg, attrs]` with fg/bg as [r,g,b] or [-1,-1,-1] (transparent)
 * and attrs a subset of ["bold", "italic", "underline"]. */
export type MapEditCell = [number, number, string, Color, Color, string[]];

/** One room-move op: `["room", fromX, fromY, toX, toY]`. */
export type MapEditOp = MapEditCell | [string, number, number, number, number];

export interface RoomMove {
    fromX: number;
    fromY: number;
    toX: number;
    toY: number;
}

export interface MapEditOrigin {
    originX: number;
    originY: number;
    roomCells: Set<string>;
    rooms: MapRoom[];
    /** Violet server-grid rect the diff loop sends back to the server. */
    serverBounds?: ServerBounds;
}

export type MapEditEvent =
    | { type: 'synced' }
    | { type: 'reject'; reason: string }
    | { type: 'error'; message: string }
    | { type: 'moves_denied'; moves: RoomMove[] }
    | { type: 'moves_save_denied'; moves: RoomMove[] }
    | { type: 'moves_dropped'; moves: RoomMove[] }
    | { type: 'moves_accepted'; moves: RoomMove[] }
    | { type: 'saved' }
    | { type: 'legend_saved' }
    | { type: 'room_saved' }
    | { type: 'room_denied'; reason: string }
    | { type: 'exits_saved'; x: number; y: number }
    | { type: 'exits_denied'; x: number; y: number; reason: string }
    | { type: 'created'; rooms: { x: number; y: number }[] }
    | { type: 'create_denied'; rooms: { x: number; y: number }[]; reason: string }
    | { type: 'deleted'; rooms: { x: number; y: number }[] }
    | { type: 'delete_denied'; rooms: { x: number; y: number }[]; reason: string };

export type MapEditListener = (event: MapEditEvent) => void;

export type MapEditConnectionStatus = 'connecting' | 'connected' | 'reconnecting' | 'disconnected';

const SYNC_DELAY_MS = 200;

/**
 * Byte budget for one map_edit cells array. The server closes the socket
 * on inbound messages over 64KB (verified: 2.2MB save -> close 1009
 * "Message too large"), and the client then resends the same poison frame
 * on every reconnect until the session dies — so an oversized save is not
 * just dropped, it bricks the editor until reload. 48KB leaves headroom
 * for the key/seq framing. Chunking lives here (not in flush) so every
 * queued edit item is already wire-safe.
 */
export const MAP_EDIT_CHUNK_BUDGET_BYTES = 48_000;
const MAX_EDIT_FRAME_BYTES = 65_536;
const encoder = new TextEncoder();
const jsonBytes = (value: unknown) => encoder.encode(JSON.stringify(value)).length;

/**
 * Pure packer: split edit ops into sequential chunks whose JSON stays
 * within budget. Order is preserved (the queue is FIFO and acks rotate
 * the key in order), and every chunk holds at least one op — a single
 * pathological op can never be split, so it goes out whole.
 */
export function chunkEditOps(ops: MapEditOp[]): MapEditOp[][] {
    const chunks: MapEditOp[][] = [];
    let current: MapEditOp[] = [];
    let currentBytes = 2; // JSON "[]"
    for (const op of ops) {
        const opBytes = jsonBytes(op) + 1; // + comma separator
        if (current.length > 0 && currentBytes + opBytes > MAP_EDIT_CHUNK_BUDGET_BYTES) {
            chunks.push(current);
            current = [];
            currentBytes = 2;
        }
        current.push(op);
        currentBytes += opBytes;
    }
    if (current.length > 0) chunks.push(current);
    return chunks;
}

export function loadMapPayload(canvas: CanvasState, payload: MapEditPayload): MapEditOrigin {
    if (payload.grid.length === 0 && !payload.rooms?.length) {
        canvas.resize(1, 1);
        const bounds = { col: 0, row: 0, w: 1, h: 1 };
        canvas.setServerBounds(bounds);
        return { originX: 0, originY: 0, roomCells: new Set(), rooms: payload.rooms ?? [], serverBounds: bounds };
    }
    let minX = Infinity;
    let minY = Infinity;
    let maxX = -Infinity;
    let maxY = -Infinity;
    for (const [x, y] of payload.grid) {
        minX = Math.min(minX, x);
        minY = Math.min(minY, y);
        maxX = Math.max(maxX, x);
        maxY = Math.max(maxY, y);
    }
    for (const room of payload.rooms ?? []) {
        minX = Math.min(minX, room.x);
        minY = Math.min(minY, room.y);
        maxX = Math.max(maxX, room.x);
        maxY = Math.max(maxY, room.y);
    }
    const mapWidth = Math.max(1, maxX - minX + 1);
    const mapHeight = Math.max(1, maxY - minY + 1);
    if (Math.max(mapWidth, mapHeight) > CanvasState.MAX_DIMENSION) {
        throw new RangeError(`Map dimensions ${mapWidth} × ${mapHeight} exceed the editor limit of ${CanvasState.MAX_DIMENSION} per side.`);
    }
    canvas.resize(mapWidth * 2, mapHeight * 2);
    const toRow = (y: number) => canvas.height - 1 - (y - minY);
    const batch: { col: number; row: number; cell: Cell }[] = [];
    for (const [x, y, symbol] of payload.grid) {
        if (symbol === '') continue;
        batch.push({ col: x - minX, row: toRow(y), cell: parseAnsiSymbol(symbol) });
    }
    canvas.applyBatch(batch);
    const roomCells = new Set<string>();
    for (const room of payload.rooms ?? []) {
        roomCells.add(`${room.x - minX},${toRow(room.y)}`);
    }
    // Violet server-grid rect: the content bbox in viewport coords
    // (cols 0..mapW-1, rows mapH..2mapH-1).
    const serverBounds = { col: 0, row: canvas.height - mapHeight, w: mapWidth, h: mapHeight };
    canvas.setServerBounds(serverBounds);
    return { originX: minX, originY: minY, roomCells, rooms: payload.rooms ?? [], serverBounds };
}

export function logRoomData(payload: MapEditPayload): void {
    if (!(import.meta as unknown as { env?: { DEV?: boolean } }).env?.DEV) return;
    console.log(`Room data for ${payload.area} (z=${payload.z}):`);
    const rooms = payload.rooms ?? [];
    if (rooms.length === 0) {
        console.log('No rooms found.');
        return;
    }
    for (const room of rooms) {
        const exits = room.exits
            .map((e) => `${e.name} -> ${e.coord[1]},${e.coord[2]} (${e.coord[0]}, z=${e.coord[3]})`)
            .join(', ');
        const label = room.name ? `(${room.x}, ${room.y}) ${room.name}: ${room.desc ?? '(no description)'}` : `(${room.x}, ${room.y}): ${room.desc ?? '(no description)'}`;
        console.log(`${label} | exits: ${exits || 'none'}`);
    }
}

function mapCellSymbol(cell: Cell | null): string {
    if (!cell) return '';
    if (cell.overlay) return overlayEscape(cell.overlay) + (cell.char || ' ');
    if (cell.char) return cell.char;
    return cell.bg.some(channel => channel > 0) || cell.underline ? ' ' : '';
}

function serializeCell(cell: Cell | null): string {
    if (!cell) return '';
    return [
        cell.char,
        cell.fg.join(','),
        cell.bg.join(','),
        cell.bold ?? false,
        cell.italic ?? false,
        cell.underline ?? false,
        cell.overlay ? overlayEscape(cell.overlay) : '',
    ].join('|');
}

function cellAttrs(cell: Cell | null): string[] {
    const attrs: string[] = [];
    if (!cell) return attrs;
    if (cell.bold) attrs.push('bold');
    if (cell.italic) attrs.push('italic');
    if (cell.underline) attrs.push('underline');
    return attrs;
}

type RoomPosition = { x: number; y: number };

type DeferredSave = {
    kind: 'save';
    settings?: EditorSettings;
    cells: Map<string, Cell | null>;
};

type QueueItem =
    | { kind: 'edit'; cells: MapEditOp[]; isSave: boolean; settings?: EditorSettings; roomMoves?: RoomMove[] }
    | { kind: 'validate'; clientMoves: RoomMove[] }
    | { kind: 'legend'; legend: MapLegendEntry[] }
    | { kind: 'room'; source: RoomPosition; x: number; y: number; name: string | null; desc: string | null }
    | { kind: 'exits'; source: RoomPosition; x: number; y: number; exits: MapExitEdit[] }
    | { kind: 'create'; rooms: { x: number; y: number; name: string | null; desc: string | null }[]; exits: { x: number; y: number; exits: MapExitEdit[] }[] }
    | { kind: 'delete'; rooms: { x: number; y: number; source: RoomPosition; fallback: RoomPosition | null }[] };

const coordKey = (x: number, y: number): string => `${x},${y}`;

export class MapEditSession {
    private conn: WebSocketConnection;
    private key: string;
    private seq = 1;
    private canvas: CanvasState;
    private originX: number;
    private originY: number;
    /** Violet server-grid rect, in viewport coords; the diff loop only
     * sends this rect. Kept in step with the canvas by setServerBounds
     * and rebaseOrigin (world-keyed baseline needs no shift). */
    private serverBounds: ServerBounds;
    private baseline = new Map<string, string>();
    /** World keys whose baselined value holds a glyph. The outside-rect
     * sweep consults this (not string parsing) so empties never emit
     * and a '|' glyph still counts as content. */
    private nonEmptyBaseline = new Set<string>();
    private queue: (QueueItem | DeferredSave)[] = [];
    private inFlight: { seq: number; item: QueueItem } | null = null;
    private handshakeSent = false;
    private handshakeAccepted = false;
    private connectionStatus: MapEditConnectionStatus = 'connecting';
    private connectionListener: ((status: MapEditConnectionStatus) => void) | null = null;
    private syncTimer: ReturnType<typeof setTimeout> | null = null;
    private stopped = false;
    private listener: MapEditListener | null = null;
    /** original world coord -> current world coord for every known room */
    private roomPositions = new Map<string, string>();

    constructor(key: string, canvas: CanvasState, origin: MapEditOrigin, createSocket?: (url: string) => WebSocketLike) {
        this.key = key;
        this.canvas = canvas;
        this.originX = origin.originX;
        this.originY = origin.originY;
        this.serverBounds = origin.serverBounds
            ? { ...origin.serverBounds }
            : { col: 0, row: 0, w: canvas.width, h: canvas.height };
        for (const room of origin.rooms ?? []) {
            this.roomPositions.set(coordKey(room.x, room.y), coordKey(room.x, room.y));
        }
        this.snapshotBaseline();
        this.conn = new WebSocketConnection({
            createSocket,
            onMessage: (message) => this.handleMessage(message),
            onStateChange: (state) => this.handleStateChange(state),
        });
        this.conn.connect();
    }

    public onEvent(listener: MapEditListener): void {
        this.listener = listener;
    }

    public onConnectionStatus(listener: (status: MapEditConnectionStatus) => void): void {
        this.connectionListener = listener;
        listener(this.connectionStatus);
    }

    /** Rebind the session to the live canvas after a host-side swap
     * (TextTool/undo/redo/New/import/ANSI load/color-adjust). Cheap and
     * idempotent: swaps the reference and reconciles the baseline so
     * computeDiff/saveToServer read the live object, never a discarded
     * one. Plain swaps re-baseline; pass `{ keepBaseline: true }` for a
     * deliberate clear (New) so the next diff expresses the wipe as
     * deletions against the old baseline — otherwise the cleared map
     * would never reach the server. Either way the diff rect follows the
     * new canvas: every swap adopts its server bounds, so an import at a
     * different size cannot diff against a stale rect. */
    public rebindCanvas(canvas: CanvasState, opts?: { keepBaseline?: boolean }): void {
        this.canvas = canvas;
        this.serverBounds = { ...canvas.serverBounds };
        if (opts?.keepBaseline) return;
        this.baseline.clear();
        this.snapshotBaseline();
    }

    /** Update the world origin (rare; room tracking is untouched). */
    public setOrigin(origin: MapEditOrigin): void {
        this.originX = origin.originX;
        this.originY = origin.originY;
    }

    /** Keep the diff rect in step with the canvas grid size. */
    public setServerBounds(rect: ServerBounds): void {
        this.serverBounds = { ...rect };
    }

    /** Shift the world origin after a left/bottom viewport insert, so
     * world coords stay stable. The world-keyed baseline needs no shift. */
    public rebaseOrigin(dx: number, dy: number): void {
        this.originX += dx;
        this.originY += dy;
    }

    public scheduleSync(): void {
        if (this.stopped || this.syncTimer !== null) return;
        this.syncTimer = setTimeout(() => {
            this.syncTimer = null;
            const cells = this.computeDiff();
            if (cells.length > 0) {
                for (const chunk of chunkEditOps(cells)) {
                    this.queue.push({ kind: 'edit', cells: chunk, isSave: false });
                }
                this.flush();
            }
        }, SYNC_DELAY_MS);
    }

    public validateRoomMoves(moves: RoomMove[]): void {
        if (this.stopped || !moves.length) return;
        const known = new Set(this.roomPositions.values());
        // The canvas already shows the destinations of unanswered drags.
        for (const item of [this.inFlight?.item, ...this.queue]) {
            if (item?.kind !== 'validate') continue;
            for (const m of item.clientMoves) known.add(coordKey(m.toX, m.toY));
        }
        const clientMoves = moves.filter(m => {
            if (!known.has(coordKey(m.fromX, m.fromY))) return false;
            known.add(coordKey(m.toX, m.toY));
            return true;
        });
        if (!clientMoves.length) return;
        this.queue.push({ kind: 'validate', clientMoves });
        this.flush();
    }

    // Each key identifies one room at the last save. Adjacent rooms can
    // occupy each other's old squares, so never walk a chain of coordinates.
    private serverPosition(x: number, y: number): RoomPosition {
        // Follow one room back through each unanswered drag, newest first.
        for (const item of [this.inFlight?.item, ...this.queue].reverse()) {
            if (item?.kind !== 'validate') continue;
            const move = item.clientMoves.find(m => m.toX === x && m.toY === y);
            if (move) ({ fromX: x, fromY: y } = move);
        }
        const current = coordKey(x, y);
        for (const [original, position] of this.roomPositions) {
            if (position !== current) continue;
            const [serverX, serverY] = original.split(',').map(Number);
            return { x: serverX, y: serverY };
        }
        return { x, y };
    }

    private commitPositions(): void {
        // Queued edits retain their panel coordinates for notifications,
        // but their wire addresses follow the rooms through this save.
        const update = (source: RoomPosition) => {
            const position = this.roomPositions.get(coordKey(source.x, source.y));
            if (position) [source.x, source.y] = position.split(',').map(Number);
        };
        for (const item of this.queue) {
            if (item.kind === 'room' || item.kind === 'exits') update(item.source);
            if (item.kind === 'delete') {
                for (const room of item.rooms) {
                    update(room.source);
                    if (room.fallback) update(room.fallback);
                }
            }
        }
        this.roomPositions = new Map([...this.roomPositions.values()].map(position => [position, position]));
    }

    private pendingMoves(): RoomMove[] {
        const moves: RoomMove[] = [];
        for (const [original, current] of this.roomPositions) {
            if (original === current) continue;
            const [fromX, fromY] = original.split(',').map(Number);
            const [toX, toY] = current.split(',').map(Number);
            moves.push({ fromX, fromY, toX, toY });
        }
        return moves;
    }

    private acceptMoves(moves: RoomMove[]): void {
        const destinations = new Map(moves.map(m => [coordKey(m.fromX, m.fromY), coordKey(m.toX, m.toY)]));
        const occupied = new Set(destinations.values());
        for (const [original, current] of this.roomPositions) {
            const dest = destinations.get(current);
            if (dest !== undefined) this.roomPositions.set(original, dest);
            else if (occupied.has(current)) this.roomPositions.delete(original);
        }
    }

    private rollback(type: 'moves_denied' | 'moves_dropped', moves: RoomMove[]): void {
        this.listener?.({ type, moves });
        // The host just restored these squares. Update only those cells in
        // queued snapshots, retaining unrelated artwork as of each click.
        for (const item of this.queue) {
            if (item.kind !== 'save') continue;
            const restore = (x: number, y: number) => {
                const key = coordKey(x, y);
                if (item.cells.has(key)) item.cells.set(key, this.canvas.getCompositeCell(
                    x - this.originX, this.canvas.height - 1 - (y - this.originY)));
            };
            for (const m of moves) {
                restore(m.fromX, m.fromY);
                restore(m.toX, m.toY);
            }
        }
    }

    private dropDependentMoves(denied: RoomMove[]): void {
        const squares = new Set<string>();
        const mark = (moves: RoomMove[]) => {
            for (const m of moves) {
                squares.add(coordKey(m.fromX, m.fromY));
                squares.add(coordKey(m.toX, m.toY));
            }
        };
        mark(denied);
        const dropped: RoomMove[][] = [];
        this.queue = this.queue.filter(item => {
            if (item.kind !== 'validate' || !item.clientMoves.some(m =>
                squares.has(coordKey(m.fromX, m.fromY)) || squares.has(coordKey(m.toX, m.toY)))) return true;
            mark(item.clientMoves);
            dropped.push(item.clientMoves);
            return false;
        });
        // Undo dependent drags newest first, then restore the denied drag.
        for (const moves of dropped.reverse()) this.rollback('moves_dropped', moves);
    }

    /** Send all unsnapshotted glyph changes plus every validated room move
     * to the server. Large op lists go out as sequential byte-budgeted
     * chunks (see chunkEditOps): one oversized frame gets the socket
     * closed, so a big save must never be a single message. Room moves
     * and settings ride the last chunk with isSave, preserving the old
     * single-batch order (cells, then moves) and firing 'saved' once
     * everything landed. Editor settings ride along as a fourth map_edit
     * arg when provided, even when the map itself is unchanged
     * (settings-only save). The server is only updated here. */
    public saveToServer(settings?: EditorSettings): void {
        if (this.stopped) return;
        if ([this.inFlight?.item, ...this.queue].some(item =>
            item?.kind === 'validate' || item?.kind === 'delete' || item?.kind === 'save' || (item?.kind === 'edit' && item.isSave))) {
            // Capture what was visible at the click. Keep the save in FIFO
            // order so subsequent drags belong to the next save.
            const cells = new Map<string, Cell | null>();
            const b = this.serverBounds;
            for (let row = b.row; row < b.row + b.h; row++) {
                for (let col = b.col; col < b.col + b.w; col++) {
                    const { x, y } = this.toWorld(col, row);
                    cells.set(coordKey(x, y), this.canvas.getCompositeCell(col, row));
                }
            }
            this.queue.push({ kind: 'save', settings, cells });
        } else {
            this.queue.push(...this.saveItems(settings));
        }
        this.flush();
    }

    private saveItems(settings?: EditorSettings, snapshot?: DeferredSave['cells']): QueueItem[] {
        const roomMoves = this.pendingMoves();
        const moves = roomMoves.map((m) => ['room', m.fromX, m.fromY, m.toX, m.toY] as MapEditOp);
        const overhead = jsonBytes(['map_edit', [this.key, this.seq, [], settings], {}]);
        const budget = Math.min(MAP_EDIT_CHUNK_BUDGET_BYTES, MAX_EDIT_FRAME_BYTES - overhead);
        const moveBytes = jsonBytes(moves);
        if (moveBytes > MAX_EDIT_FRAME_BYTES - overhead) {
            this.listener?.({ type: 'error', message: 'Room moves and settings are too large to save together. Move fewer rooms at a time.' });
            return [];
        }
        const cells = this.computeDiff(snapshot);
        if (cells.length === 0 && moves.length === 0 && settings === undefined) {
            this.listener?.({ type: 'error', message: 'Nothing to save.' });
            return [];
        }
        const chunks = chunkEditOps(cells);
        // Room moves must remain atomic for swaps and overlapping shifts.
        // Give them a separate final frame if the last tile chunk is full.
        if (!chunks.length || jsonBytes(chunks[chunks.length - 1]) + moveBytes > budget) {
            chunks.push([]);
        }
        chunks[chunks.length - 1].push(...moves);
        return chunks.map((chunk, i) => i === chunks.length - 1
            ? { kind: 'edit', cells: chunk, isSave: true, settings, roomMoves }
            : { kind: 'edit', cells: chunk, isSave: false });
    }

    public saveLegend(legend: MapLegendEntry[]): void {
        if (this.stopped) return;
        if (legend.length > 200) {
            this.listener?.({ type: 'error', message: 'Too many legend entries (max 200).' });
            return;
        }
        for (const e of legend) {
            const vis = stripAnsi(e.symbol ?? '');
            if (!vis || vis.length === 0 || vis.length > 2) {
                this.listener?.({ type: 'error', message: `Invalid legend symbol: ${e.symbol}` });
                return;
            }
            if (e.desc == null || e.desc.trim().length === 0) {
                this.listener?.({ type: 'error', message: `Legend description required for symbol ${e.symbol}` });
                return;
            }
        }
        this.queue.push({ kind: 'legend', legend });
        this.flush();
    }

    /** Queue one room's name/description for the server. Null name/desc
     * leaves that server property unchanged; the room must already exist. */
    public saveRoom(x: number, y: number, name: string | null, desc: string | null): void {
        if (this.stopped) return;
        if (!Number.isInteger(x) || !Number.isInteger(y)) {
            this.listener?.({ type: 'error', message: 'Invalid room coordinates.' });
            return;
        }
        this.queue.push({ kind: 'room', source: this.serverPosition(x, y), x, y, name, desc });
        this.flush();
    }

    /** Queue a full exit-list replacement for one room. The list is the
     * room's entire link set after the edit (delete/rename/relink all
     * express as a replacement); the room must already exist. */
    public setExits(x: number, y: number, exits: MapExitEdit[]): void {
        if (this.stopped) return;
        if (!Number.isInteger(x) || !Number.isInteger(y) || !Array.isArray(exits)) {
            this.listener?.({ type: 'error', message: 'Invalid exits payload.' });
            return;
        }
        this.queue.push({ kind: 'exits', source: this.serverPosition(x, y), x, y, exits: exits.map((e) => ({ ...e, aliases: [...e.aliases], coord: [...e.coord] as [string, number, number, number] })) });
        this.flush();
    }

    /** Queue a room-creation batch: new rooms plus full exit-list
     * replacements for every room that gains a link (new rooms and
     * affected pre-existing neighbors alike). */
    public createRooms(
        rooms: { x: number; y: number; name: string | null; desc: string | null }[],
        exits: { x: number; y: number; exits: MapExitEdit[] }[],
    ): void {
        if (this.stopped) return;
        const validRooms = Array.isArray(rooms) && rooms.length > 0 && rooms.length <= 256
            && rooms.every((r) => r && Number.isInteger(r.x) && Number.isInteger(r.y));
        const validExits = Array.isArray(exits)
            && exits.every((e) => e && Number.isInteger(e.x) && Number.isInteger(e.y) && Array.isArray(e.exits));
        if (!validRooms || !validExits) {
            this.listener?.({ type: 'error', message: 'Invalid create payload.' });
            return;
        }
        this.queue.push({
            kind: 'create',
            rooms: rooms.map((r) => ({ x: r.x, y: r.y, name: r.name, desc: r.desc })),
            exits: exits.map((e) => ({
                x: e.x,
                y: e.y,
                exits: e.exits.map((x) => ({ ...x, aliases: [...x.aliases], coord: [...x.coord] as [string, number, number, number] })),
            })),
        });
        this.flush();
    }

    /** Queue a room-deletion batch. The server relocates occupants before
     * removing the rooms and skips rooms that are already missing. */
    public deleteRooms(rooms: { x: number; y: number; fallback: { x: number; y: number } | null }[]): void {
        if (this.stopped) return;
        const valid = Array.isArray(rooms) && rooms.length > 0 && rooms.length <= 256
            && rooms.every((r) => r && Number.isInteger(r.x) && Number.isInteger(r.y)
                && (r.fallback == null || (Number.isInteger(r.fallback.x) && Number.isInteger(r.fallback.y))));
        if (!valid) {
            this.listener?.({ type: 'error', message: 'Invalid delete payload.' });
            return;
        }
        this.queue.push({
            kind: 'delete',
            rooms: rooms.map((r) => ({
                x: r.x,
                y: r.y,
                source: this.serverPosition(r.x, r.y),
                fallback: r.fallback ? this.serverPosition(r.fallback.x, r.fallback.y) : null,
            })),
        });
        this.flush();
    }

    private finishDeletion(rooms: (RoomPosition & { source: RoomPosition })[]): RoomPosition[] {
        for (const { source } of rooms) this.roomPositions.delete(coordKey(source.x, source.y));
        return rooms.map(({ x, y }) => ({ x, y }));
    }

    /** Current world coords of all known rooms (after validated moves). */
    public currentRoomCoords(): { x: number; y: number }[] {
        return Array.from(this.roomPositions.values()).map((key) => {
            const [x, y] = key.split(',').map(Number);
            return { x, y };
        });
    }

    /** Drop tracked rooms (create-rooms undo): the server keeps the shells,
     * but the session must mirror the local room list or move validation
     * and coord sync drift out of step with it. Matches original or current
     * coords so a validated move in between does not orphan the entry. */
    public forgetRooms(coords: { x: number; y: number }[]): void {
        const wanted = new Set(coords.map((c) => coordKey(c.x, c.y)));
        for (const [orig, current] of Array.from(this.roomPositions.entries())) {
            if (wanted.has(orig) || wanted.has(current)) this.roomPositions.delete(orig);
        }
    }

    public dispose(): void {
        this.stopped = true;
        if (this.syncTimer !== null) {
            clearTimeout(this.syncTimer);
            this.syncTimer = null;
        }
        this.queue = [];
        this.conn.close();
    }

    /** Viewport (col,row) -> world (x,y) under the current origin. */
    private toWorld(col: number, row: number): { x: number; y: number } {
        return { x: col + this.originX, y: this.canvas.height - 1 - row + this.originY };
    }

    private snapshotBaseline(): void {
        this.nonEmptyBaseline.clear();
        for (let row = 0; row < this.canvas.height; row++) {
            for (let col = 0; col < this.canvas.width; col++) {
                const composite = this.canvas.getCompositeCell(col, row);
                const { x, y } = this.toWorld(col, row);
                const key = `${x},${y}`;
                this.baseline.set(key, serializeCell(composite));
                if (mapCellSymbol(composite)) this.nonEmptyBaseline.add(key);
            }
        }
    }

    private computeDiff(snapshot?: DeferredSave['cells']): MapEditCell[] {
        const cells: MapEditCell[] = [];
        const seen = new Set<string>();
        const visit = (x: number, y: number, composite: Cell | null) => {
            const key = coordKey(x, y);
            seen.add(key);
            const serialized = serializeCell(composite);
            if (this.baseline.get(key) === serialized) return;
            const symbol = mapCellSymbol(composite);
            cells.push([
                x, y, symbol,
                composite ? [...composite.fg] : [204, 204, 204],
                composite ? [...composite.bg] : [0, 0, 0],
                cellAttrs(composite),
            ]);
            this.baseline.set(key, serialized);
            if (symbol) this.nonEmptyBaseline.add(key);
            else this.nonEmptyBaseline.delete(key);
        };
        if (snapshot) {
            for (const [key, cell] of snapshot) {
                const [x, y] = key.split(',').map(Number);
                visit(x, y, cell);
            }
        } else {
            const b = this.serverBounds;
            for (let row = b.row; row < b.row + b.h; row++) {
                for (let col = b.col; col < b.col + b.w; col++) {
                    const { x, y } = this.toWorld(col, row);
                    visit(x, y, this.canvas.getCompositeCell(col, row));
                }
            }
        }
        // Outside-baseline sweep: a shrink of the violet rect orphans
        // keys the rect loop can no longer reach. Keys that held a glyph
        // go out as deletions so the server clears them; keys that were
        // already empty are skipped (the server holds nothing for them,
        // and re-emitting would spam every sync).
        for (const key of Array.from(this.baseline.keys())) {
            if (seen.has(key)) continue;
            if (!this.nonEmptyBaseline.has(key)) continue;
            const [x, y] = key.split(',').map(Number);
            cells.push([x, y, '', [204, 204, 204], [0, 0, 0], []]);
            this.baseline.set(key, '');
            this.nonEmptyBaseline.delete(key);
        }
        return cells;
    }

    private flush(): void {
        if (this.stopped || this.inFlight) return;
        if (this.conn.getState() !== 'open') return;
        let item = this.queue.shift();
        while (item?.kind === 'save') {
            this.queue.unshift(...this.saveItems(item.settings, item.cells));
            item = this.queue.shift();
        }
        if (!item) return;
        this.inFlight = { seq: this.seq, item };
        this.seq += 1;
        if (!this.sendItem(this.inFlight.seq, item)) {
            // The socket dropped between the state check and the send, so
            // the bytes never hit the wire. Requeue at the front and release
            // inFlight so a later flush/reconnect resends it. The consumed
            // seq is kept (never sent, so no ack can collide with it).
            this.queue.unshift(item);
            this.inFlight = null;
            return;
        }
    }

    /** Serialize one queue item onto the wire. Returns conn.send()'s
     * boolean so callers can requeue when the socket is no longer open. */
    private sendItem(seq: number, item: QueueItem): boolean {
        if (item.kind === 'validate') {
            // Resolve only at dispatch: preceding validations and saves
            // determine which coordinates the server currently knows.
            const pending = this.pendingMoves();
            const byDestination = new Map(pending.map(m => [coordKey(m.toX, m.toY), m]));
            const folded = item.clientMoves.map(m => {
                const prior = byDestination.get(coordKey(m.fromX, m.fromY));
                if (!prior) return m;
                byDestination.delete(coordKey(m.fromX, m.fromY));
                return { ...m, fromX: prior.fromX, fromY: prior.fromY };
            });
            const context = [...byDestination.values()];
            // When a neighbor moved onto a folded source, the server must
            // apply the entire previous shift before checking this drag.
            const overlap = folded.some(m => byDestination.has(coordKey(m.fromX, m.fromY)));
            const wire = (m: RoomMove) => [m.fromX, m.fromY, m.toX, m.toY];
            const args = [
                this.key, seq, (overlap ? item.clientMoves : folded).map(wire),
                (overlap ? pending : context).map(wire),
            ];
            // The save adds a room tag per move. A shift can fit the
            // validation frame and still be impossible to commit atomically.
            const operations = [...context, ...folded]
                .filter(m => m.fromX !== m.toX || m.fromY !== m.toY)
                .map(m => ['room', ...wire(m)]);
            if (jsonBytes(['map_validate_moves', args, {}]) > MAX_EDIT_FRAME_BYTES ||
                jsonBytes(['map_edit', [this.key, seq + 1, operations], {}]) > MAX_EDIT_FRAME_BYTES) {
                // MoveTool paints after its callback. Roll back once that
                // paint has finished, before accepting the next interaction.
                queueMicrotask(() => {
                    if (this.stopped || this.inFlight?.item !== item) return;
                    this.inFlight = null;
                    this.dropDependentMoves(item.clientMoves);
                    this.rollback('moves_dropped', item.clientMoves);
                    this.listener?.({ type: 'error', message: 'Too many room moves for one save. Move and save smaller groups.' });
                    this.flush();
                });
                return true;
            }
            return this.conn.send('map_validate_moves', args);
        } else if (item.kind === 'legend') {
            return this.conn.send('map_edit_legend', [this.key, seq, item.legend.map((e) => {
                const fg = (Array.isArray(e.fg) && e.fg.length === 3 ? e.fg as Color : DEFAULT_FG);
                const bg = (Array.isArray(e.bg) && e.bg.length === 3 ? e.bg as Color : TRANSPARENT);
                const vis = stripAnsi(e.symbol ?? '');
                const ch = vis || e.symbol || 'X';
                const wrapped = wrapLegendSymbol(ch, fg, bg);
                return {
                    symbol: wrapped,
                    desc: e.desc,
                    coord: e.coord ? [...e.coord] : null,
                    show: e.show,
                    fg: null,
                    bg: null,
                };
            })]);
        } else if (item.kind === 'room') {
            return this.conn.send('map_edit_room', [
                this.key,
                seq,
                { ...item.source, name: item.name, desc: item.desc },
            ]);
        } else if (item.kind === 'exits') {
            return this.conn.send('map_edit_exits', [
                this.key,
                seq,
                {
                    ...item.source,
                    exits: item.exits.map((e) => ({ name: e.name, aliases: [...e.aliases], coord: [...e.coord] })),
                },
            ]);
        } else if (item.kind === 'create') {
            return this.conn.send('map_create_rooms', [
                this.key,
                seq,
                {
                    rooms: item.rooms.map((r) => ({ x: r.x, y: r.y, name: r.name, desc: r.desc })),
                    exits: item.exits.map((e) => ({
                        x: e.x,
                        y: e.y,
                        exits: e.exits.map((x) => ({ name: x.name, aliases: [...x.aliases], coord: [...x.coord] })),
                    })),
                },
            ]);
        } else if (item.kind === 'delete') {
            return this.conn.send('map_delete_rooms', [
                this.key,
                seq,
                {
                    rooms: item.rooms.map((r) => r.fallback
                        ? { ...r.source, fallback: r.fallback }
                        : r.source),
                },
            ]);
        } else {
            const args: unknown[] = item.kind === 'edit' && item.settings !== undefined
                ? [this.key, seq, item.cells, item.settings]
                : [this.key, seq, item.cells];
            return this.conn.send('map_edit', args);
        }
    }

    private setConnectionStatus(status: MapEditConnectionStatus): void {
        if (status === this.connectionStatus) return;
        this.connectionStatus = status;
        this.connectionListener?.(status);
    }

    private handleStateChange(state: ConnectionState): void {
        if (state === 'open') {
            if (this.handshakeAccepted) this.setConnectionStatus('connected');
            if (!this.handshakeSent) {
                this.handshakeSent = true;
                this.inFlight = { seq: 0, item: { kind: 'edit', cells: [], isSave: false } };
                if (!this.sendItem(0, this.inFlight.item)) {
                    this.queue.unshift(this.inFlight.item);
                    this.inFlight = null;
                }
            } else if (this.inFlight) {
                const { seq, item } = this.inFlight;
                if (!this.sendItem(seq, item)) {
                    // Resend never hit the wire: requeue at the front and
                    // release inFlight so a later open flushes it. Not dropped.
                    this.queue.unshift(item);
                    this.inFlight = null;
                }
            } else {
                this.flush();
            }
        } else if (state === 'closed') {
            this.setConnectionStatus(this.stopped ? 'disconnected' : 'reconnecting');
        } else if (state === 'failed') {
            this.stopped = true;
            this.setConnectionStatus('disconnected');
        }
    }

    private handleMessage(message: WireMessage): void {
        const args: unknown[] = Array.isArray(message.args) ? message.args : [];
        if (message.command === 'map_ack') {
            if (typeof args[0] !== 'number' || typeof args[1] !== 'string') return;
            if (this.inFlight && args[0] === this.inFlight.seq) {
                if (!this.handshakeAccepted) {
                    this.handshakeAccepted = true;
                    this.setConnectionStatus('connected');
                }
                if (this.inFlight.item.kind === 'legend' || this.inFlight.item.kind === 'room' || this.inFlight.item.kind === 'exits') {
                    const kind = this.inFlight.item.kind;
                    const saved = kind === 'legend' ? { type: 'legend_saved' } as const
                        : kind === 'room' ? { type: 'room_saved' } as const
                        : { type: 'exits_saved', x: this.inFlight.item.x, y: this.inFlight.item.y } as const;
                    this.key = args[1];
                    this.inFlight = null;
                    this.listener?.(saved);
                    this.listener?.({ type: 'synced' });
                    this.flush();
                    return;
                }
                if (this.inFlight.item.kind === 'create') {
                    const created = this.inFlight.item.rooms.map((r) => ({ x: r.x, y: r.y }));
                    this.key = args[1];
                    this.inFlight = null;
                    // The rooms are server-side now: track them like loaded
                    // rooms so moves validate and coord sync stays aligned.
                    for (const c of created) this.roomPositions.set(coordKey(c.x, c.y), coordKey(c.x, c.y));
                    this.listener?.({ type: 'created', rooms: created });
                    this.listener?.({ type: 'synced' });
                    this.flush();
                    return;
                }
                if (this.inFlight.item.kind === 'delete') {
                    const deleted = this.finishDeletion(this.inFlight.item.rooms);
                    this.key = args[1];
                    this.inFlight = null;
                    this.listener?.({ type: 'deleted', rooms: deleted });
                    this.listener?.({ type: 'synced' });
                    this.flush();
                    return;
                }
                const item = this.inFlight.item;
                this.key = args[1];
                this.inFlight = null;
                if (item.kind === 'edit' && item.isSave) {
                    this.commitPositions();
                    this.listener?.({ type: 'saved' });
                }
                this.listener?.({ type: 'synced' });
                this.flush();
            }
        } else if (message.command === 'legend_ok') {
            if (typeof args[0] !== 'number' || typeof args[1] !== 'string') return;
            if (this.inFlight && this.inFlight.item.kind === 'legend' && args[0] === this.inFlight.seq) {
                this.key = args[1];
                this.inFlight = null;
                this.listener?.({ type: 'legend_saved' });
                this.listener?.({ type: 'synced' });
                this.flush();
            }
        } else if (message.command === 'room_ok') {
            if (typeof args[0] !== 'number' || typeof args[1] !== 'string') return;
            if (this.inFlight && this.inFlight.item.kind === 'room' && args[0] === this.inFlight.seq) {
                this.key = args[1];
                this.inFlight = null;
                this.listener?.({ type: 'room_saved' });
                this.listener?.({ type: 'synced' });
                this.flush();
            }
        } else if (message.command === 'room_denied') {
            if (typeof args[0] !== 'number' || typeof args[1] !== 'string' || typeof args[2] !== 'string') return;
            if (this.inFlight && this.inFlight.item.kind === 'room' && args[0] === this.inFlight.seq) {
                this.key = args[1];
                const reason = args[2];
                this.inFlight = null;
                this.listener?.({ type: 'room_denied', reason });
                this.flush();
            }
        } else if (message.command === 'exits_ok') {
            if (typeof args[0] !== 'number' || typeof args[1] !== 'string') return;
            if (this.inFlight && this.inFlight.item.kind === 'exits' && args[0] === this.inFlight.seq) {
                const { x, y } = this.inFlight.item;
                this.key = args[1];
                this.inFlight = null;
                this.listener?.({ type: 'exits_saved', x, y });
                this.listener?.({ type: 'synced' });
                this.flush();
            }
        } else if (message.command === 'exits_denied') {
            if (typeof args[0] !== 'number' || typeof args[1] !== 'string' || typeof args[2] !== 'string') return;
            if (this.inFlight && this.inFlight.item.kind === 'exits' && args[0] === this.inFlight.seq) {
                const { x, y } = this.inFlight.item;
                this.key = args[1];
                const reason = args[2];
                this.inFlight = null;
                this.listener?.({ type: 'exits_denied', x, y, reason });
                this.flush();
            }
        } else if (message.command === 'create_ok') {
            if (typeof args[0] !== 'number' || typeof args[1] !== 'string') return;
            if (this.inFlight && this.inFlight.item.kind === 'create' && args[0] === this.inFlight.seq) {
                const created = this.inFlight.item.rooms.map((r) => ({ x: r.x, y: r.y }));
                this.key = args[1];
                this.inFlight = null;
                for (const c of created) this.roomPositions.set(coordKey(c.x, c.y), coordKey(c.x, c.y));
                this.listener?.({ type: 'created', rooms: created });
                this.listener?.({ type: 'synced' });
                this.flush();
            }
        } else if (message.command === 'create_denied') {
            if (typeof args[0] !== 'number' || typeof args[1] !== 'string' || typeof args[2] !== 'string') return;
            if (this.inFlight && this.inFlight.item.kind === 'create' && args[0] === this.inFlight.seq) {
                this.key = args[1];
                const reason = args[2];
                const deniedRooms = this.inFlight.item.rooms.map((r) => ({ x: r.x, y: r.y }));
                this.inFlight = null;
                this.listener?.({ type: 'create_denied', rooms: deniedRooms, reason });
                this.flush();
            }
        } else if (message.command === 'delete_ok') {
            if (typeof args[0] !== 'number' || typeof args[1] !== 'string') return;
            if (this.inFlight && this.inFlight.item.kind === 'delete' && args[0] === this.inFlight.seq) {
                const deleted = this.finishDeletion(this.inFlight.item.rooms);
                this.key = args[1];
                this.inFlight = null;
                this.listener?.({ type: 'deleted', rooms: deleted });
                this.listener?.({ type: 'synced' });
                this.flush();
            }
        } else if (message.command === 'delete_denied') {
            if (typeof args[0] !== 'number' || typeof args[1] !== 'string' || typeof args[2] !== 'string') return;
            if (this.inFlight && this.inFlight.item.kind === 'delete' && args[0] === this.inFlight.seq) {
                this.key = args[1];
                const reason = args[2];
                const deniedRooms = this.inFlight.item.rooms.map((r) => ({ x: r.x, y: r.y }));
                this.inFlight = null;
                this.listener?.({ type: 'delete_denied', rooms: deniedRooms, reason });
                this.flush();
            }
        } else if (message.command === 'moves_ok') {
            if (typeof args[0] !== 'number' || typeof args[1] !== 'string') return;
            if (this.inFlight && this.inFlight.item.kind === 'validate' && args[0] === this.inFlight.seq) {
                const { clientMoves } = this.inFlight.item;
                this.key = args[1];
                this.inFlight = null;
                this.acceptMoves(clientMoves);
                this.listener?.({ type: 'moves_accepted', moves: clientMoves });
                this.flush();
            }
        } else if (message.command === 'moves_denied') {
            if (typeof args[0] !== 'number' || typeof args[1] !== 'string' || !Array.isArray(args[2])) return;
            if (this.inFlight?.seq === args[0] && this.inFlight.item.kind === 'edit') {
                const rejected = new Set(args[2]);
                const denied = (this.inFlight.item.roomMoves ?? []).filter((_, index) => rejected.has(index));
                this.dropDependentMoves(denied);
                for (const move of denied) {
                    const origin = coordKey(move.fromX, move.fromY);
                    this.roomPositions.set(origin, origin);
                }
                if (denied.length > 0) this.listener?.({ type: 'moves_save_denied', moves: denied });
                // The following map_ack still acknowledges the cell and settings changes.
                return;
            }
            if (this.inFlight && this.inFlight.item.kind === 'validate' && args[0] === this.inFlight.seq) {
                const { clientMoves } = this.inFlight.item;
                this.key = args[1];
                this.inFlight = null;
                const rejected = new Set(args[2]);
                const denied = clientMoves.filter((_, i) => rejected.has(i));
                this.acceptMoves(clientMoves.filter((_, i) => !rejected.has(i)));
                this.dropDependentMoves(denied);
                if (denied.length) this.rollback('moves_denied', denied);
                else this.listener?.({ type: 'moves_accepted', moves: clientMoves });
                this.flush();
            }
        } else if (message.command === 'map_edit_reject') {
            this.dispose();
            const reason = typeof args[0] === 'string' ? args[0] : 'unknown';
            this.listener?.({ type: 'reject', reason });
        }
    }
}
