import { MapBackground, MapLegendEntry, MapPayload } from './types';
import { Color } from '../types';
import { CELL_OVERLAY, columnWidth } from '../utils/cellOverlay';
import { parseDescRuns } from '../utils/ansiParser';
import { DEFAULT_TEXT_COLOR, DEFAULT_TEXT_RESET, stripAnsiBroad, stripNonSgrAnsi } from './text';

const ANSI = /\x1b\[[0-?]*[ -/]*[@-~]/g;
const RESET = '\x1b[0m';
export const MAP_CLEAR_SEQUENCE = '\x1b[2J\x1b[3J\x1b[H';
// Background padding past the widest plausible map line is never visible;
// cap it so a corrupt coordinate cannot throw RangeError via String.repeat.
const MAX_BACKGROUND_PAD = 10000;
const LEGEND_FOREGROUND: Color = [190, 190, 190];
const PLAYER_FOREGROUND: Color = [255, 255, 255];

interface MapSymbol {
    glyph: string;
    fg: Color | null;
    bg: Color | null;
}

interface LegendItem extends MapSymbol {
    desc: string;
    coords?: MapLegendEntry['coords'];
}

interface Label {
    sequence: string;
    columns: number;
}

type CompactText = (text: string) => Label | undefined;

interface LegendLine {
    text: string;
    symbols: { column: number; symbol: MapSymbol }[];
}

export function renderMap(payload: MapPayload, columns: number, rows: number, compact?: CompactText): string {
    if (columns <= 0 || rows <= 0) return '';
    const lines = payload.map.split(/\r?\n/);
    const terrainOverlays: { position: [number, number]; symbol: MapSymbol }[] = [];
    for (const [y, line] of lines.entries()) {
        let x = 0;
        let previousEnd = 0;
        lines[y] = line.replace(CELL_OVERLAY, (marker, code, red, green, blue, offset: number) => {
            // An inline marker refers to the next terrain glyph in the row.
            x += logicalLength(line.slice(previousEnd, offset));
            previousEnd = offset + marker.length;
            const point = Number(code);
            const fg: Color = [Number(red), Number(green), Number(blue)];
            if (point > 0x10ffff || fg.some(channel => channel > 255)) return '';
            const glyph = String.fromCodePoint(point);
            if (columnWidth(glyph) === 1 && !/^\p{Surrogate}$/u.test(glyph)) {
                terrainOverlays.push({ position: [x, y], symbol: { glyph, fg, bg: null } });
            }
            return '';
        });
    }
    applyBackground(lines, payload);

    const processedLegend = processLegend(payload.legend ?? []);
    const playerSymbol = payload.symbol ? readSymbol(payload.symbol) : undefined;
    if (playerSymbol) playerSymbol.fg ??= PLAYER_FOREGROUND;

    const legend = payload.show_legend === false || (payload.show_legend as unknown) === 0 || (payload.show_legend as unknown) === '' || (payload.show_legend as unknown) === null || (payload.show_legend as unknown) === '0' || (typeof payload.show_legend === 'string' && (payload.show_legend as string).trim().toLowerCase() === 'false') ? [] : buildLegend(payload, processedLegend, columns, rows, compact);
    const availableRows = Math.max(1, rows - (legend.length > 0 ? legend.length + 1 : 0));
    const mapWidth = Math.max(0, ...lines.map(visibleLength));
    const mapHeight = lines.length;
    const player = payload.pos?.every(Number.isInteger) ? payload.pos : undefined;
    const xStart = player && mapWidth > columns
        ? clamp(visibleLength((lines[player[1]] ?? '').slice(0, visualRawIndex(lines[player[1]] ?? '', player[0], false)))
            - Math.floor(columns / 2), 0, mapWidth - columns)
        : 0;
    const yStart = player && mapHeight > availableRows
        ? clamp(player[1] - Math.floor(availableRows / 2), 0, mapHeight - availableRows)
        : 0;
    const visible = lines.slice(yStart, yStart + availableRows).map((line) => {
        // A crop through a wide glyph skips that glyph. Keep its visible
        // column empty so the remaining terrain and symbols stay aligned.
        const rawStart = displayRawIndex(line, xStart, true);
        const padding = Math.max(0, visibleLength(line.slice(0, rawStart)) - xStart);
        const sliced = ansiSubstring(line, xStart, xStart + columns);
        return ' '.repeat(padding) + sliced;
    });

    const mapStartRow = Math.max(1, Math.floor((rows - visible.length - (legend.length > 0 ? legend.length + 1 : 0)) / 2) + 1);
    const mapStartColumn = Math.max(1, Math.floor((columns - Math.max(0, ...visible.map(visibleLength))) / 2) + 1);
    const output: string[] = [];
    const overlays: string[] = [];
    visible.forEach((line, index) => {
        output.push(`\x1b[${mapStartRow + index};${mapStartColumn}H${line}`);
    });
    if (legend.length > 0) {
        const legendStartRow = Math.min(mapStartRow + visible.length + 1, Math.max(1, rows - legend.length + 1));
        // The footer spans the full grid width and contains no compact runs.
        const legendColumn = Math.max(1, Math.floor((columns - visibleLength(legend[legend.length - 1].text)) / 2) + 1);
        legend.forEach((line, index) => {
            const row = legendStartRow + index;
            output.push(`\x1b[${row};${legendColumn}H${line.text}`);
            for (const { column, symbol } of line.symbols) {
                overlays.push(overlayCommand(row, legendColumn + column, symbol));
            }
        });
    }

    const place = ([x, y]: [number, number], symbol: MapSymbol): void => {
        if (!Number.isInteger(x) || !Number.isInteger(y) || x < 0 || y < yStart || y >= yStart + visible.length) return;
        const line = lines[y];
        const rawIndex = visualRawIndex(line, x, true);
        if (rawIndex >= line.length || columnWidth(line.slice(rawIndex, nextCharIndex(line, rawIndex))) !== 1) return;
        const column = visibleLength(line.slice(0, rawIndex)) - xStart;
        if (column < 0 || column >= columns) return;
        overlays.push(overlayCommand(mapStartRow + y - yStart, mapStartColumn + column, symbol));
    };
    for (const { position, symbol } of terrainOverlays) place(position, symbol);
    for (const entry of processedLegend) {
        if (entry.coords) place(relativePosition(entry.coords, payload), entry);
    }
    if (player && playerSymbol) place(player, playerSymbol);

    // Terminal writes clear overlays on the cells they touch, so draw all
    // terrain and legend text before placing any overlay.
    return output.join('') + overlays.join('');
}

function applyBackground(lines: string[], payload: MapPayload): void {
    const backgrounds = payload.background
        ? Array.isArray(payload.background) ? payload.background : [payload.background]
        : [];
    for (const background of backgrounds) {
        const [r, g, b] = background.color;
        for (const [worldX, worldY] of background.coords) {
            const [x, y] = relativePosition([worldX, worldY], payload);
            if (y < 0 || y >= lines.length || x < 0) continue;
            const line = lines[y] ?? '';
            const color = `\x1b[48;2;${r};${g};${b}m`;
            const start = visualRawIndex(line, x, true);
            const end = visualRawIndex(line, x + 1, false);
            if (x >= logicalLength(line)) {
                // A far-off-map coordinate would pad a gigabyte string and throw;
                // anything past the render window is invisible anyway.
                if (x - logicalLength(line) > MAX_BACKGROUND_PAD) continue;
                lines[y] = `${line}${' '.repeat(x - logicalLength(line))}${color} ${RESET}`;
            } else {
                lines[y] = `${line.slice(0, start)}${color}${line.slice(start, end)}${RESET}${ansiStateAt(line, start)}${line.slice(end)}`;
            }
        }
    }
}

function fitLabel(text: string, limit: number, compact?: CompactText): Label {
    if (limit <= 0) return { sequence: '', columns: 0 };
    const measured = compact?.(text);
    if (measured && measured.columns <= limit) return measured;
    const width = visibleLength(text);
    if (width <= limit) return { sequence: text, columns: width };

    // Truncate the source text, never an encoded terminal sequence.
    if (compact && measured) {
        let low = 0;
        let high = text.length;
        let best: Label | undefined;
        while (low < high) {
            const middle = Math.floor((low + high) / 2);
            const candidate = compact(text.slice(0, middle) + '...');
            if (candidate && candidate.columns <= limit) {
                best = candidate;
                low = middle + 1;
            } else {
                high = middle;
            }
        }
        if (best) return best;
    }
    const suffix = limit > 3 ? '...' : '…';
    const prefix = ansiSubstring(text, 0, limit - suffix.length).replaceAll(RESET, '');
    const short = prefix + suffix;
    return compact?.(short) ?? { sequence: short, columns: visibleLength(short) };
}

function buildLegend(payload: MapPayload, entries: LegendItem[], columns: number, rows: number, compact?: CompactText): LegendLine[] {
    if (entries.length === 0) return [];
    if (rows < 5 || columns < 7) return [];
    const availableHeight = Math.min(rows - 2, Math.max(5, Math.floor(rows / 3)));
    const maxRows = Math.max(1, availableHeight - 2);
    const maxWidth = columns - 4;
    let legendValues = entries.map(item => ({ ...item, label: fitLabel(item.desc, maxWidth - 4, compact) }));
    const minColumns = Math.ceil(legendValues.length / maxRows);
    let chosenColumns = 1;
    let columnWidths = calculateLegendWidths(legendValues, 1, maxWidth);
    for (let candidate = minColumns; candidate >= 1; candidate -= 1) {
        const widths = calculateLegendWidths(legendValues, candidate, maxWidth);
        if (legendWidth(widths, candidate) <= columns) {
            chosenColumns = candidate;
            columnWidths = widths;
            break;
        }
    }

    let rowCount = Math.ceil(legendValues.length / chosenColumns);
    if (rowCount > maxRows) {
        legendValues = legendValues.slice(0, maxRows * chosenColumns);
        rowCount = Math.ceil(legendValues.length / chosenColumns);
        columnWidths = calculateLegendWidths(legendValues, chosenColumns, maxWidth);
    }
    const title = fitLabel(stripAnsiBroad(payload.area ?? 'Legend'), columns - 6, compact);
    const minHeaderWidth = title.columns + 6;
    let totalWidth = legendWidth(columnWidths, chosenColumns);
    if (totalWidth < minHeaderWidth) {
        columnWidths[chosenColumns - 1] += minHeaderWidth - totalWidth;
        totalWidth = minHeaderWidth;
    }

    const header = `╭─ ${title.sequence} ${'─'.repeat(totalWidth - title.columns - 5)}╮`;
    const result: LegendLine[] = [{ text: colorizeLegendLine(header), symbols: [] }];
    for (let row = 0; row < rowCount; row += 1) {
        let line = '│';
        let offset = 1;
        const symbols: LegendLine['symbols'] = [];
        for (let column = 0; column < chosenColumns; column += 1) {
            const item = legendValues[column * rowCount + row];
            const width = columnWidths[column];
            if (item) symbols.push({ column: offset + 1, symbol: item });
            const swatch = item?.bg ? `\x1b[48;2;${item.bg.join(';')}m ${RESET}` : ' ';
            const text = !item ? '' : maxWidth < 5 ? `${swatch} …` : `${swatch} = ${item.label.sequence}`;
            const used = !item ? 0 : maxWidth < 5 ? 3 : 4 + item.label.columns;
            line += ` ${text}${' '.repeat(width - used)} │`;
            offset += width + 3;
        }
        result.push({ text: colorizeLegendLine(line), symbols });
    }
    let footer = '╰';
    for (let column = 0; column < chosenColumns; column += 1) {
        footer += `${'─'.repeat(columnWidths[column] + 2)}${column === chosenColumns - 1 ? '╯' : '┴'}`;
    }
    result.push({ text: colorizeLegendLine(footer), symbols: [] });
    return result;
}

function colorizeLegendLine(line: string): string {
    return `${DEFAULT_TEXT_COLOR}${line.replaceAll(RESET, DEFAULT_TEXT_RESET)}${RESET}`;
}

function processLegend(entries: MapLegendEntry[]): LegendItem[] {
    const seen = new Map<string, number>();
    const colorized = entries.flatMap((entry) => {
        const symbol = readSymbol(entry.symbol);
        if (!symbol) return [];
        const item: LegendItem = { ...symbol, desc: stripAnsiBroad(entry.desc), coords: entry.coords };
        const key = `${item.glyph}|${item.fg?.join(',') ?? 'none'}`;
        const hue = seen.get(key);
        if (hue === undefined) {
            seen.set(key, 131);
            return [item];
        }
        seen.set(key, (hue + 137) % 360);
        return [{ ...item, fg: hslToRgb(hue / 360, 1, 0.5), bg: null }];
    });

    const groups = new Map<string, LegendItem[]>();
    const noCoord: LegendItem[] = [];
    for (const entry of colorized) {
        if (!entry.coords) {
            noCoord.push(entry);
        } else {
            const key = `${entry.coords[0]},${entry.coords[1]}`;
            const group = groups.get(key);
            if (group) group.push(entry);
            else groups.set(key, [entry]);
        }
    }

    const result: LegendItem[] = [];
    for (const group of groups.values()) {
        if (group.length === 1) {
            result.push(group[0]);
            continue;
        }
        const entryCounts = new Map<string, number>();
        for (const entry of group) {
            entryCounts.set(entry.desc, (entryCounts.get(entry.desc) ?? 0) + 1);
        }
        const combinedDesc = [...entryCounts.entries()]
            .map(([desc, count]) => (count > 1 ? `${desc} (${count})` : desc))
            .join(', ');
        const [bg, fg] = group.flatMap((entry) => entry.fg ? [entry.fg] : []);
        result.push({ ...group[0], desc: combinedDesc, fg: fg ?? null, bg: bg ?? [30, 60, 120] });
    }
    for (const entry of noCoord) result.push(entry);
    return result;
}

function calculateLegendWidths(entries: { label: Label }[], columnCount: number, maxWidth: number): number[] {
    const rows = Math.ceil(entries.length / columnCount);
    return Array.from({ length: columnCount }, (_, column) => {
        let width = 0;
        for (let row = 0; row < rows; row += 1) {
            const item = entries[column * rows + row];
            if (item) width = Math.max(width, Math.min(maxWidth, 4 + item.label.columns));
        }
        return width;
    });
}

function legendWidth(widths: number[], columns: number): number {
    return widths.reduce((total, width) => total + width, 0) + columns * 3 + 1;
}

function readSymbol(value: string): MapSymbol | undefined {
    const runs = parseDescRuns(stripNonSgrAnsi(value));
    if (runs.length === 0) return undefined;
    const { fg, bg } = runs[0];
    const chars = runs.flatMap((run) => [...run.text]);
    const [char] = chars;
    // The overlay protocol accepts a single width-one Unicode scalar.
    const glyph = chars.length === 1 && columnWidth(char) === 1 && !/^\p{Surrogate}$/u.test(char) ? char : '?';
    return { glyph, fg, bg };
}

function overlayCommand(row: number, column: number, symbol: MapSymbol): string {
    const rgb = symbol.fg ?? LEGEND_FOREGROUND;
    return `\x1b[${row};${column}H\x1b[>${symbol.glyph.codePointAt(0)};${rgb.join(';')}+z`;
}

function hslToRgb(h: number, s: number, l: number): [number, number, number] {
    if (s === 0) return [l, l, l].map((value) => Math.round(value * 255)) as [number, number, number];
    const q = l < 0.5 ? l * (1 + s) : l + s - l * s;
    const p = 2 * l - q;
    const channel = (part: number) => {
        if (part < 0) part += 1;
        if (part > 1) part -= 1;
        if (part < 1 / 6) return p + (q - p) * 6 * part;
        if (part < 1 / 2) return q;
        if (part < 2 / 3) return p + (q - p) * (2 / 3 - part) * 6;
        return p;
    };
    return [channel(h + 1 / 3), channel(h), channel(h - 1 / 3)].map((value) => Math.round(value * 255)) as [number, number, number];
}

export function mergeBackgrounds(
    current: MapPayload['background'],
    next: Exclude<MapPayload['background'], undefined>,
): MapPayload['background'] {
    const entries = new Map<string, { color: [number, number, number]; coord: [number, number] }>();
    const existing = current ? Array.isArray(current) ? current : [current] : [];
    for (const item of existing) {
        for (const coord of item.coords) entries.set(`${coord[0]},${coord[1]}`, { color: item.color, coord });
    }
    const incoming = Array.isArray(next) ? next : [next];
    for (const item of incoming) {
        for (const coord of item.coords) entries.set(`${coord[0]},${coord[1]}`, { color: item.color, coord });
    }
    const groupMap = new Map<string, MapBackground>();
    for (const { color, coord } of entries.values()) {
        const key = `${color[0]},${color[1]},${color[2]}`;
        const group = groupMap.get(key);
        if (group) group.coords.push(coord);
        else groupMap.set(key, { color, coords: [coord] });
    }
    const groups = [...groupMap.values()];
    return groups.length === 1 ? groups[0] : groups;
}

export function parseBackground(value: unknown): MapPayload['background'] | undefined {
    const values = Array.isArray(value) ? value : [value];
    const backgrounds: MapBackground[] = [];
    for (const entry of values) {
        if (typeof entry !== 'object' || entry === null || Array.isArray(entry)) continue;
        const data = entry as { color?: unknown; coords?: unknown };
        if (!Array.isArray(data.color) || data.color.length !== 3 || !data.color.every((part) => typeof part === 'number' && Number.isInteger(part) && part >= 0 && part <= 255)) continue;
        if (!Array.isArray(data.coords)) continue;
        const coords = data.coords.filter((coord): coord is [number, number] => {
            return Array.isArray(coord) && coord.length === 2 && typeof coord[0] === 'number' && typeof coord[1] === 'number' && Number.isInteger(coord[0]) && Number.isInteger(coord[1]);
        });
        if (coords.length === 0) continue;
        backgrounds.push({ color: [data.color[0], data.color[1], data.color[2]], coords });
    }
    return backgrounds.length === 1 ? backgrounds[0] : backgrounds.length > 1 ? backgrounds : undefined;
}

function relativePosition(position: [number, number], payload: MapPayload): [number, number] {
    return [position[0] - (payload.min_x ?? 0), (payload.max_y ?? 0) - position[1]];
}

function ansiSubstring(value: string, start: number, end: number): string {
    const rawStart = displayRawIndex(value, start, true);
    const rawEnd = displayRawIndex(value, end, false);
    return rawStart < rawEnd ? `${ansiStateAt(value, rawStart)}${value.slice(rawStart, rawEnd)}${RESET}` : '';
}

function ansiStateAt(value: string, rawEnd: number): string {
    let state = '';
    for (const match of value.matchAll(ANSI)) {
        if ((match.index ?? 0) >= rawEnd) break;
        const code = match[0];
        state = code === RESET ? '' : `${state}${code}`;
    }
    return state;
}

function visualRawIndex(value: string, target: number, skipLeadingCodes: boolean): number {
    let visible = 0;
    let index = 0;
    while (index < value.length && visible < target) {
        if (value[index] === '\x1b') {
            index = ansiEnd(value, index);
        } else {
            visible += 1;
            index = nextCharIndex(value, index);
        }
    }
    if (skipLeadingCodes) {
        while (index < value.length && value[index] === '\x1b') index = ansiEnd(value, index);
    }
    return index;
}

function nextCharIndex(value: string, index: number): number {
    const code = value.charCodeAt(index);
    if (code >= 0xd800 && code <= 0xdbff) {
        const next = value.charCodeAt(index + 1);
        if (next >= 0xdc00 && next <= 0xdfff) return index + 2;
    }
    return index + 1;
}

function ansiEnd(value: string, start: number): number {
    const match = value.slice(start).match(/^\x1b\[[0-?]*[ -/]*[@-~]/);
    return match ? start + match[0].length : value.length;
}

function logicalLength(value: string): number {
    return [...value.replace(ANSI, '')].length;
}


function displayRawIndex(value: string, target: number, roundUp: boolean): number {
    let column = 0;
    let index = 0;
    while (index < value.length) {
        if (value[index] === '\x1b') {
            if (!roundUp && column === target) break;
            index = ansiEnd(value, index);
            continue;
        }
        const next = nextCharIndex(value, index);
        const width = columnWidth(value.slice(index, next));
        if (width > 0 && (column >= target || (!roundUp && column + width > target))) break;
        column += width;
        index = next;
    }
    return index;
}

function visibleLength(value: string): number {
    let width = 0;
    for (const glyph of value.replace(ANSI, '')) width += columnWidth(glyph);
    return width;
}

function clamp(value: number, min: number, max: number): number {
    return Math.max(min, Math.min(value, max));
}
