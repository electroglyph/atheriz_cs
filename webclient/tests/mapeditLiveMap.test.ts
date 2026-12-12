// @ts-nocheck
// Live-map simulation: a dense 18-room map at negative coords (mirroring
// a real InitialSetup-style map, not a 2-room toy) driven through session
// scripts the way a user drives the editor — whole-map shifts, saves,
// undo-during-flight, queued-then-denied batches. Catches wire shapes
// that only emerge with history, not with single drags.
import { describe, expect, it, vi } from 'vitest';
import { WebSocketLike } from '../src/webclient/connection';
import { CanvasState } from '../src/state/CanvasState';
import { loadMapPayload, MapEditSession, MapEditPayload } from '../src/mapedit';

class FakeSocket implements WebSocketLike {
    readyState = 0;
    onopen: ((event: Event) => void) | null = null;
    onclose: ((event: CloseEvent) => void) | null = null;
    onerror: ((event: Event) => void) | null = null;
    onmessage: ((event: MessageEvent) => void) | null = null;
    sent: string[] = [];
    send(data: string): void { this.sent.push(data); }
    close(): void {}
    open(): void { this.readyState = 1; this.onopen?.(new Event('open')); }
}

function makeHolder() {
    let socket!: FakeSocket;
    return {
        get socket() { return socket; },
        createSocket: () => { socket = new FakeSocket(); return socket; },
    };
}

function ack(socket: FakeSocket, seq: number, key: string): void {
    socket.onmessage?.(new MessageEvent('message', { data: `["map_ack",[${seq},"${key}"],{}]` }));
}

function feed(socket: FakeSocket, wire: string): void {
    socket.onmessage?.(new MessageEvent('message', { data: wire }));
}

/** 18 rooms at x -2..3, y -10..-8 through the real load path. */
function makeLiveMap(): { canvas: CanvasState; origin: ReturnType<typeof loadMapPayload> } {
    const canvas = new CanvasState(4, 4, false);
    const grid: [number, number, string][] = [];
    const rooms: { x: number; y: number; desc: string; exits: never[] }[] = [];
    for (let x = -2; x <= 3; x++) {
        for (let y = -10; y <= -8; y++) {
            grid.push([x, y, 'R']);
            rooms.push({ x, y, desc: `R${x},${y}`, exits: [] });
        }
    }
    const payload: MapEditPayload = { area: 'limbo', z: 4, grid, rooms };
    const origin = loadMapPayload(canvas, payload);
    return { canvas, origin };
}

function shiftAll(origin: { rooms: { x: number; y: number }[] }, dx: number, dy: number) {
    return origin.rooms.map((r) => ({ fromX: r.x, fromY: r.y, toX: r.x + dx, toY: r.y + dy }));
}

describe('live map room moves', () => {
    it('seeds 18 rooms at negative coords with unknown origin', () => {
        const { canvas, origin } = makeLiveMap();
        expect(origin.rooms.length).toBe(18);
        expect(origin.originX).toBe(-2);
        expect(origin.originY).toBe(-10);
        expect(canvas.width).toBe(12);
        expect(canvas.height).toBe(6);
    });

    it('whole-map shift twice, then save, stays consistent', () => {
        const { canvas, origin } = makeLiveMap();
        const holder = makeHolder();
        const events: string[] = [];
        const session = new MapEditSession('K0', canvas, origin, holder.createSocket);
        session.onEvent((e) => events.push(e.type));
        holder.socket.open();
        ack(holder.socket, 0, 'K1');

        // Drag 1: shift everything by (+1,+1). No pendings: empty context.
        const batch1 = shiftAll(origin, 1, 1);
        session.validateRoomMoves(batch1);
        const sent1 = JSON.parse(holder.socket.sent[1]);
        expect(sent1[1][3]).toEqual([]);
        feed(holder.socket, '["moves_ok",[1,"K2"],{}]');
        feed(holder.socket, '["moves_ok",[1,"K2"],{}]');

        // Drag 2: shift everything again. All hops fold: empty context,
        // sources unfolded to the original coords.
        const moved = { rooms: origin.rooms.map((r) => ({ x: r.x + 1, y: r.y + 1 })) };
        const batch2 = shiftAll(moved, 1, 1);
        session.validateRoomMoves(batch2);
        const sent2 = JSON.parse(holder.socket.sent[2]);
        expect(sent2[1][3]).toEqual([]);
        expect(sent2[1][2].length).toBe(18);
        // Every source is an original coord (unfolded through the pending).
        for (const [fx, fy] of sent2[1][2].map((m: unknown[]) => [m[0], m[1]])) {
            expect(origin.rooms.some((r) => r.x === fx && r.y === fy)).toBe(true);
        }
        feed(holder.socket, '["moves_ok",[2,"K3"],{}]');

        // Save: one folded op per room, original -> final.
        session.saveToServer();
        const saveMsg = JSON.parse(holder.socket.sent[holder.socket.sent.length - 1]);
        const ops = saveMsg[1][2].filter((op: unknown[]) => op[0] === 'room');
        expect(ops.length).toBe(18);
        feed(holder.socket, `["map_ack",[3,"K4"],{}]`);
        expect(events).toContain('saved');
        session.dispose();
    });

    it('observes undo-during-flight and queued-cascade wires', () => {
        const { canvas, origin } = makeLiveMap();
        const holder = makeHolder();
        const events: string[] = [];
        const session = new MapEditSession('K0', canvas, origin, holder.createSocket);
        session.onEvent((e) => events.push(e.type));
        holder.socket.open();
        ack(holder.socket, 0, 'K1');

        // Batch 1: shift all, left in flight (no ack).
        session.validateRoomMoves(shiftAll(origin, 1, 1));
        expect(holder.socket.sent.length).toBe(2);

        // Batch 2 chained while batch 1 is in flight: queued, nothing sent.
        const moved = { rooms: origin.rooms.map((r) => ({ x: r.x + 1, y: r.y + 1 })) };
        const batch2 = shiftAll(moved, 1, 1);
        session.validateRoomMoves(batch2);
        expect(holder.socket.sent.length).toBe(2);

        // Deny batch 1 wholesale: batch 2 (built on its optimistic canvas)
        // is stale and dropped, never sent. No cascade of doomed retries.
        feed(holder.socket, `["moves_denied",[1,"K2",[${Array.from({ length: 18 }, (_, i) => i).join(',')}]],{}]`);
        expect(holder.socket.sent.length).toBe(2);
        expect(events.filter((e) => e === 'moves_dropped').length).toBe(1);
        expect(events.filter((e) => e === 'moves_denied').length).toBe(1);

        // Nothing pending anymore: a save has nothing to send ...
        session.saveToServer();
        expect(events.some((e) => e === 'error')).toBe(true);
        // ... and a fresh re-drag from the restored canvas validates clean.
        session.validateRoomMoves(shiftAll(origin, 5, 5));
        const retry = JSON.parse(holder.socket.sent[holder.socket.sent.length - 1]);
        expect(retry[0]).toBe('map_validate_moves');
        expect(retry[1][2].length).toBe(18);
        expect(retry[1][3]).toEqual([]);
        session.dispose();
    });
});

describe('successive room drags', () => {
    function start() {
        const { canvas, origin } = makeLiveMap();
        const holder = makeHolder();
        const session = new MapEditSession('K0', canvas, origin, holder.createSocket);
        const socket = holder.socket;
        socket.open();
        ack(socket, 0, 'K1');
        const drag = (fromX: number, toX: number) => session.validateRoomMoves([
            { fromX, fromY: -10, toX, toY: -10 },
        ]);
        const ops = () => JSON.parse(socket.sent.at(-1)!)[1][2];
        return { session, socket, drag, ops, canvas };
    }

    it.each(['room', 'exits'])('addresses the original room for %s edits before saving a shift', kind => {
        const { session, socket, ops } = start();
        session.validateRoomMoves([2, 3].map(fromX => ({ fromX, fromY: -10, toX: fromX + 1, toY: -10 })));
        feed(socket, '["moves_ok",[1,"K2"],{}]');
        if (kind === 'room') session.saveRoom(3, -10, 'Gate', null);
        else session.setExits(3, -10, []);
        expect(ops()).toMatchObject({ x: 2, y: -10 });
        session.dispose();
    });

    it('deletes the selected shifted room and retains its neighbor', () => {
        const { session, socket, ops } = start();
        session.validateRoomMoves([2, 3].map(fromX => ({ fromX, fromY: -10, toX: fromX + 1, toY: -10 })));
        feed(socket, '["moves_ok",[1,"K2"],{}]');
        session.deleteRooms([{ x: 3, y: -10, fallback: { x: 4, y: -10 } }]);
        const deletion = ops();
        ack(socket, 2, 'K3');
        session.saveToServer();
        expect([deletion.rooms, ops()]).toEqual([
            [{ x: 2, y: -10, fallback: { x: 3, y: -10 } }],
            [['room', 3, -10, 4, -10]],
        ]);
        session.dispose();
    });

    it('leaves later painting out of a save waiting on validation', () => {
        const { session, socket, drag, ops, canvas } = start();
        drag(3, 4);
        session.saveToServer();
        canvas.setCell(0, 5, { char: 'X', fg: [1, 2, 3], bg: [0, 0, 0] });
        feed(socket, '["moves_ok",[1,"K2"],{}]');
        expect(ops()).toEqual([['room', 3, -10, 4, -10]]);
        ack(socket, 2, 'K3');
        session.saveToServer();
        expect(ops()[0].slice(0, 3)).toEqual([-2, -10, 'X']);
        session.dispose();
    });

    it('sends queued room edits to their new server position after save', () => {
        const { session, socket, drag, ops } = start();
        drag(3, 4);
        feed(socket, '["moves_ok",[1,"K2"],{}]');
        session.saveToServer();
        session.saveRoom(4, -10, 'Gate', null);
        ack(socket, 2, 'K3');
        expect(ops()).toMatchObject({ x: 4, y: -10 });
        session.dispose();
    });

    it('keeps a large room shift atomic without overflowing the terrain frame', () => {
        const canvas = new CanvasState(40, 36, false);
        const rooms = Array.from({ length: 1200 }, (_, i) => ({ x: i % 40, y: Math.floor(i / 40), exits: [] }));
        const holder = makeHolder();
        const session = new MapEditSession('K0', canvas, { originX: 0, originY: 0, rooms }, holder.createSocket);
        const socket = holder.socket;
        socket.open();
        ack(socket, 0, 'K1');
        session.validateRoomMoves(shiftAll({ rooms }, 1, 0));
        feed(socket, '["moves_ok",[1,"K2"],{}]');
        for (const { x, y } of rooms) canvas.setCell(x, y, { char: '林', fg: [120, 120, 120], bg: [0, 0, 0] });
        session.saveToServer();
        for (let i = 2; i < socket.sent.length; i++) ack(socket, i, 'K' + (i + 1));
        const frames = socket.sent.slice(2);
        expect(JSON.parse(frames.at(-1)!)[1][2].filter(op => op[0] === 'room')).toHaveLength(rooms.length);
        for (const frame of frames) expect(new TextEncoder().encode(frame).length).toBeLessThanOrEqual(65536);
        session.dispose();
    });

    it.each([3400, 6000])('rejects a shift of %i rooms locally if its atomic request cannot fit', async count => {
        const canvas = new CanvasState(100, 60, false);
        const rooms = Array.from({ length: count }, (_, i) => ({ x: i % 100, y: Math.floor(i / 100), exits: [] }));
        const holder = makeHolder();
        const session = new MapEditSession('K0', canvas, { originX: 0, originY: 0, rooms }, holder.createSocket);
        const socket = holder.socket;
        socket.open();
        ack(socket, 0, 'K1');
        const events: string[] = [];
        session.onEvent(event => events.push(event.type));
        session.validateRoomMoves(shiftAll({ rooms }, 1, 0));
        await Promise.resolve();
        if (socket.sent.length > 1) {
            feed(socket, '["moves_ok",[1,"K2"],{}]');
            session.saveToServer();
        }
        expect(Math.max(...socket.sent.map(frame => new TextEncoder().encode(frame).length))).toBeLessThanOrEqual(65536);
        expect(events).toContain('moves_dropped');
        expect(events).toContain('error');
        session.saveRoom(0, 0, 'Gate', null);
        expect(JSON.parse(socket.sent.at(-1)!)[0]).toBe('map_edit_room');
        session.dispose();
    });

    it('keeps the first drag when a second drag is rejected', () => {
        const { session, socket, drag, ops } = start();
        drag(3, 4);
        feed(socket, '["moves_ok",[1,"K2"],{}]');
        drag(4, 2);
        feed(socket, '["moves_denied",[2,"K3",[0]],{}]');
        session.saveToServer();
        expect(ops()).toEqual([['room', 3, -10, 4, -10]]);
        session.dispose();
    });

    it('validates a fast second drag from the first destination', () => {
        const { session, socket, drag, ops } = start();
        drag(3, 4);
        drag(4, 5);
        feed(socket, '["moves_ok",[1,"K2"],{}]');
        expect(ops()).toEqual([[3, -10, 5, -10]]);
        session.dispose();
    });

    it('keeps both origins when dragging the leading room of a shifted pair', () => {
        const { session, socket, drag, ops } = start();
        session.validateRoomMoves([2, 3].map(fromX => ({ fromX, fromY: -10, toX: fromX + 1, toY: -10 })));
        feed(socket, '["moves_ok",[1,"K2"],{}]');
        drag(4, 5);
        feed(socket, '["moves_ok",[2,"K3"],{}]');
        session.saveToServer();
        expect(ops()).toEqual([['room', 2, -10, 3, -10], ['room', 3, -10, 5, -10]]);
        session.dispose();
    });

    it('omits rejected moves from a save requested during validation', () => {
        const { session, socket, drag } = start();
        drag(3, 2);
        session.saveToServer();
        feed(socket, '["moves_denied",[1,"K2",[0]],{}]');
        expect(socket.sent.map(frame => JSON.parse(frame)[0])).toEqual(['map_edit', 'map_validate_moves']);
        session.dispose();
    });

    it('uses the saved source when dragging during a save', () => {
        const { session, socket, drag, ops } = start();
        drag(3, 4);
        feed(socket, '["moves_ok",[1,"K2"],{}]');
        session.saveToServer();
        drag(4, 5);
        ack(socket, 2, 'K3');
        expect(ops()).toEqual([[4, -10, 5, -10]]);
        session.dispose();
    });
});
