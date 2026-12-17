import { CanvasState, cloneCell } from '../state/CanvasState';
import type { MapEditPayload } from '../mapedit';
import type { Cell, Layer } from '../types';
import { isValidColor } from '../utils/colors';

export interface DocumentContext {
    map: MapEditPayload | null;
    originX: number;
    originY: number;
    settings: MapEditPayload['editorSettings'];
    drawOverlay: boolean;
}

// A private DCS, with each UTF-8 chunk encoded independently so text inside a
// room or glyph can never terminate the control string.
const prefix = '\x1bP>0zAtheriZ;';
const end = '\x1b\\';
const chunkSize = 768;

export function encodeDocument(state: CanvasState, context?: DocumentContext): string {
    const { width, height, serverBounds, activeLayerIndex, layerIdCounter } = state;
    const palette: Cell[] = [];
    const indices = new Map<string, number>();
    function cellIndex(cell: Cell): number {
        const key = JSON.stringify(cell);
        const index = indices.get(key);
        if (index !== undefined) return index;
        indices.set(key, palette.length);
        return palette.push(cell) - 1;
    }
    const layers = state.layers.map(layer => ({
        ...layer, cells: layer.cells.map(line => line.map(cellIndex)), overflowCells: Array.from(layer.overflowCells ?? []),
    }));
    const bytes = new TextEncoder().encode(JSON.stringify({
        width, height, serverBounds, activeLayerIndex, layerIdCounter, layers, palette, context,
    }));
    const frames = [];
    for (let i = 0; i < bytes.length; i += chunkSize) {
        const data = btoa(String.fromCharCode(...bytes.subarray(i, i + chunkSize)));
        frames.push(prefix + `1;${i};${bytes.length};${data}` + end);
    }
    return frames.join('');
}

function check(value: unknown): asserts value {
    if (!value) throw new Error('Invalid or incomplete AtheriZ ANSI document.');
}

function validateCell(cell: Cell): void {
    check(cell && typeof cell.char === 'string');
    const transparent = Array.isArray(cell.bg) && cell.bg.length === 3 && cell.bg.every(n => n === -1);
    check(isValidColor(cell.fg) && (transparent || isValidColor(cell.bg)));
    check([cell.bold, cell.italic, cell.underline].every(v => v === undefined || typeof v === 'boolean'));
    if (cell.overlay) check(typeof cell.overlay.char === 'string' && cell.overlay.char.length && isValidColor(cell.overlay.fg));
}

export function documentPicture(text: string): string {
    const index = text.indexOf(prefix);
    return index < 0 ? text : text.slice(0, index);
}

export function readDocument(text: string): { state: CanvasState; context?: DocumentContext } | null {
    let pos = text.indexOf(prefix);
    if (pos < 0) return null;
    let used = 0;
    let bytes: Uint8Array | undefined;
    while (text.startsWith(prefix, pos)) {
        pos += prefix.length;
        const stop = text.indexOf(end, pos);
        check(stop >= pos && stop - pos <= 1100);
        const [version, offset, total, data, extra] = text.slice(pos, stop).split(';');
        if (version !== '1') throw new Error('Unsupported AtheriZ ANSI document version.');
        const size = Number(total);
        check(extra === undefined && Number(offset) === used && Number.isSafeInteger(size) && size > 0 && size <= text.length);
        bytes ??= new Uint8Array(size);
        const chunk = atob(data);
        check(bytes.length === size && chunk.length === Math.min(chunkSize, size - used) && chunk.length > 0);
        for (let i = 0; i < chunk.length; i++) bytes[used++] = chunk.charCodeAt(i);
        pos = stop + end.length;
    }
    check(bytes && used === bytes.length);
    const doc = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(bytes));
    const { width, height, layers, activeLayerIndex, layerIdCounter, serverBounds, context } = doc;
    check([width, height].every(n => Number.isInteger(n) && n > 0 && n <= CanvasState.MAX_DIMENSION));
    check(Array.isArray(layers) && Number.isInteger(activeLayerIndex) && activeLayerIndex >= 0 &&
        activeLayerIndex < Math.max(1, layers.length) && Number.isSafeInteger(layerIdCounter));
    const { col, row, w, h } = serverBounds;
    check([col, row, w, h].every(Number.isInteger) && col >= 0 && row >= 0 && w > 0 && h > 0 && col + w <= width && row + h <= height);
    check(Array.isArray(doc.palette));
    doc.palette.forEach(validateCell);
    const palette: Cell[] = doc.palette;
    const restored = layers.map((layer: Omit<Layer, 'cells' | 'overflowCells'> & { cells: number[][]; overflowCells: [string, Cell][] }) => {
        check(typeof layer.id === 'string' && typeof layer.name === 'string' && typeof layer.visible === 'boolean');
        check(layer.artworkOnly === undefined || typeof layer.artworkOnly === 'boolean');
        check(Array.isArray(layer.cells) && layer.cells.length === height);
        for (const line of layer.cells) {
            check(Array.isArray(line) && line.length === width);
            check(line.every(i => Number.isInteger(i) && i >= 0 && i < palette.length));
        }
        check(Array.isArray(layer.overflowCells));
        for (const [key, cell] of layer.overflowCells) {
            check(typeof key === 'string' && /^-?\d+,-?\d+$/.test(key));
            validateCell(cell);
        }
        return { ...layer, cells: layer.cells.map(line => line.map(i => cloneCell(palette[i]))), overflowCells: new Map<string, Cell>(layer.overflowCells) };
    });
    if (context) validateContext(context);
    const state = new CanvasState(1, 1);
    Object.assign(state, { width, height, layers: restored, activeLayerIndex, layerIdCounter, serverBounds });
    return { state, context };
}

function validateContext(context: DocumentContext): void {
    check(Number.isSafeInteger(context.originX) && Number.isSafeInteger(context.originY));
    const map = context.map;
    if (map === null) return;
    check(typeof map.area === 'string' && Number.isSafeInteger(map.z) && Array.isArray(map.grid));
    check(Array.isArray(map.rooms) && Array.isArray(map.legend) && typeof map.playerSymbol === 'string');
    for (const room of map.rooms) {
        check(Number.isSafeInteger(room.x) && Number.isSafeInteger(room.y) && Array.isArray(room.exits));
        check([room.name, room.desc].every(v => v == null || typeof v === 'string'));
        for (const exit of room.exits) {
            check(typeof exit.name === 'string' && Array.isArray(exit.aliases) && exit.aliases.every(v => typeof v === 'string'));
            check(Array.isArray(exit.coord) && exit.coord.length === 4 && typeof exit.coord[0] === 'string' && exit.coord.slice(1).every(Number.isSafeInteger));
        }
    }
    for (const tile of map.grid) check(Array.isArray(tile) && tile.length === 3 &&
        Number.isSafeInteger(tile[0]) && Number.isSafeInteger(tile[1]) && typeof tile[2] === 'string');
    for (const entry of map.legend) check(typeof entry.symbol === 'string' && (entry.desc == null || typeof entry.desc === 'string'));
}
