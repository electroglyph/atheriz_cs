import { Cell, CellOverlay, Color } from '../types';
import { CanvasState } from '../state/CanvasState';
import { readDocument } from '../export/ansiDocument';
import { Terminal } from '@xterm/headless';
import { COMPOSITE_PLAYBACK_MARKER, LAYER_BOUNDARY_MARKER } from '../export/AnsiExporter';
import { CELL_OVERLAY, columnWidth, parseOverlay } from './cellOverlay';

interface XtermCell {
    // The overlay fork exposes this on buffer cells alongside the base glyph.
    overlay?: { codePoint: number; rgb: number };
    isFgRGB(): boolean;
    isBgRGB(): boolean;
    getFgColor(): number;
    getBgColor(): number;
    isFgPalette(): boolean;
    isBgPalette(): boolean;
    isInverse(): number;
    isBold(): number;
    isItalic(): number;
    isUnderline(): number;
    isBgDefault(): boolean;
    getChars(): string;
}

function colorFromXterm(cell: XtermCell, isFg: boolean): Color {
    if (isFg ? cell.isFgRGB() : cell.isBgRGB()) {
        const raw = isFg ? cell.getFgColor() : cell.getBgColor();
        return [(raw >> 16) & 0xff, (raw >> 8) & 0xff, raw & 0xff];
    }
    if (isFg ? cell.isFgPalette() : cell.isBgPalette()) {
        const idx = isFg ? cell.getFgColor() : cell.getBgColor();
        return ansi256ToRgb(idx);
    }
    return isFg ? [204, 204, 204] : [0, 0, 0];
}

function extractCellColors(c: XtermCell): { fg: Color; bg: Color } {
    let fg = colorFromXterm(c, true);
    let bg = colorFromXterm(c, false);
    if (c.isInverse()) {
        [fg, bg] = [bg, fg];
    }
    return { fg, bg };
}

function ansi256ToRgb(idx: number): Color {
    if (idx < 16) {
        const table: Color[] = [
            [0, 0, 0], [128, 0, 0], [0, 128, 0], [128, 128, 0],
            [0, 0, 128], [128, 0, 128], [0, 128, 128], [192, 192, 192],
            [128, 128, 128], [255, 0, 0], [0, 255, 0], [255, 255, 0],
            [0, 0, 255], [255, 0, 255], [0, 255, 255], [255, 255, 255],
        ];
        return table[idx] ?? [204, 204, 204];
    }
    if (idx < 232) {
        const i = idx - 16;
        const b = i % 6;
        const g = Math.floor(i / 6) % 6;
        const r = Math.floor(i / 36);
        const c = (v: number) => v === 0 ? 0 : 55 + v * 40;
        return [c(r), c(g), c(b)];
    }
    const v = Math.min(255, 8 + 10 * (idx - 232));
    return [v, v, v];
}

function writeSync(term: Terminal, data: string): Promise<void> {
    return new Promise(resolve => term.write(data, resolve));
}

/**
 * Reads the xterm window-resize escape `\x1b[8;rows;colst` written by AnsiExporter
 * to recover the exact canvas dimensions. Falls back to counting visible rows/cols
 * for ANSI files produced by other tools.
 */
export function detectAnsiDimensions(ansiString: string): { width: number; height: number } {
    // Our exporter always starts with \x1b[8;<rows>;<cols>t
    const sizeMatch = ansiString.match(/^\x1b\[8;(\d+);(\d+)t/);
    if (sizeMatch) {
        // The header is untrusted input: clamp it so a corrupt or hostile
        // size cannot make us construct a giant xterm Terminal (OOM).
        return { width: clampAnsiDim(parseInt(sizeMatch[2], 10)), height: clampAnsiDim(parseInt(sizeMatch[1], 10)) };
    }

    // Fallback: strip ANSI escapes and measure the plain-text content
    const stripped = stripAnsi(ansiString);
    const rawLines = stripped.split(/\r?\n/);
    while (rawLines.length > 1 && rawLines[rawLines.length - 1] === '') rawLines.pop();
    let width = 1;
    for (const line of rawLines) {
        let columns = 0;
        for (const glyph of line) columns += columnWidth(glyph);
        width = Math.max(width, columns);
    }
    return { width: clampAnsiDim(width), height: clampAnsiDim(rawLines.length) };
}

export const DEFAULT_FG: Color = [204, 204, 204];
export const TRANSPARENT: Color = [-1, -1, -1];

// Broadcast cap for canvas dimensions parsed from untrusted ANSI input.
const MAX_ANSI_DIM = 500;

function clampAnsiDim(value: number): number {
    if (!Number.isFinite(value)) return 1;
    return Math.min(MAX_ANSI_DIM, Math.max(1, Math.floor(value)));
}

function clampByte(value: number): number {
    if (!Number.isFinite(value)) return 0;
    return Math.min(255, Math.max(0, Math.floor(value)));
}

const ANSI_CSI_BROAD = /\x1b\[[0-?]*[ -/]*[@-~]/g;
const ANSI_OSC = /\x1b\][^\x07]*(?:\x07|\x1b\\)/g;

export function stripAnsi(s: string): string {
    return s.replace(ANSI_OSC, '').replace(ANSI_CSI_BROAD, '').replace(/\x1b/g, '');
}

export function wrapLegendSymbol(char: string, fg: Color, bg: Color): string {
    if (!char) return char;
    const isDefaultFg = fg[0] === 204 && fg[1] === 204 && fg[2] === 204;
    const isDefaultBg = bg[0] === -1 && bg[1] === -1 && bg[2] === -1;
    if (isDefaultFg && isDefaultBg) return char;
    let out = '';
    if (!isDefaultBg) out += `\x1b[48;2;${bg[0]};${bg[1]};${bg[2]}m`;
    if (!isDefaultFg) out += `\x1b[38;2;${fg[0]};${fg[1]};${fg[2]}m`;
    return out + char + '\x1b[0m';
}

/** One colored run of room-description text: null fg/bg means the
 * terminal default (no SGR emitted on encode). */
export interface DescRun {
    text: string;
    fg: Color | null;
    bg: Color | null;
    bold?: boolean;
    italic?: boolean;
    underline?: boolean;
}

/** Basic/bright SGR colors (30-37/90-97 fg, 40-47/100-107 bg). Stored
 * descs may carry these from older builders; decode maps them to RGB
 * and encode always emits 24-bit, so saving normalizes them. */
const BASIC_SGR_COLORS: Color[] = [
    [0, 0, 0], [128, 0, 0], [0, 128, 0], [128, 128, 0],
    [0, 0, 128], [128, 0, 128], [0, 128, 128], [192, 192, 192],
    [128, 128, 128], [255, 0, 0], [0, 255, 0], [255, 255, 0],
    [0, 0, 255], [255, 0, 255], [0, 255, 255], [255, 255, 255],
];

/**
 * Decodes a room description's inline SGR colors into runs, like the
 * legend editor decodes a symbol's wrapping escapes into fg/bg state.
 * Handles 24-bit (`38;2`/`48;2`), 256-color (`38;5`/`48;5`), and basic
 * SGR colors plus bold/italic/underline; a reset (`0`, `39`, `49`,
 * `22`, `23`, `24`) returns to the default. Inverse/strikethrough are
 * dropped, matching parseAnsiSymbol — the run model has no fields for
 * them. Unlike map cells, an explicit black background stays a real
 * black (descs have no engine "unset means black" convention).
 */
export function parseDescRuns(text: string): DescRun[] {
    const runs: DescRun[] = [];
    let fg: Color | null = null;
    let bg: Color | null = null;
    let bold: boolean | undefined;
    let italic: boolean | undefined;
    let underline: boolean | undefined;
    let pending = '';
    const flush = (): void => {
        if (!pending) return;
        const last = runs[runs.length - 1];
        if (last && colorsEqual(last.fg, fg) && colorsEqual(last.bg, bg)
            && (last.bold ?? false) === (bold ?? false)
            && (last.italic ?? false) === (italic ?? false)
            && (last.underline ?? false) === (underline ?? false)) {
            last.text += pending;
        } else {
            runs.push({ text: pending, fg, bg, bold, italic, underline });
        }
        pending = '';
    };
    const tokenRe = /\x1b\[[0-9;]*m|[^\x1b]+|\x1b/g;
    let m: RegExpExecArray | null;
    while ((m = tokenRe.exec(text)) !== null) {
        const token = m[0];
        if (!token.startsWith('\x1b[')) {
            // A lone ESC carries no SGR and never renders: drop it the
            // same way stripAnsi does instead of leaking it into a run.
            if (token !== '\x1b') pending += token;
            continue;
        }
        const raw = token.slice(2, -1);
        const parts = raw ? raw.split(';') : ['0'];
        // Flush first: the pending text belongs to the pre-sequence
        // state. flush() coalesces adjacent same-state runs, so no-op
        // sequences (a reset after plain text, a repeated color) never
        // split anything visibly.
        flush();
        let i = 0;
        while (i < parts.length) {
            const code = Number(parts[i]);
            if (code === 0) {
                fg = null; bg = null;
                bold = undefined; italic = undefined; underline = undefined;
                i += 1;
            } else if (code === 1) { bold = true; i += 1; }
            else if (code === 22) { bold = false; i += 1; }
            else if (code === 3) { italic = true; i += 1; }
            else if (code === 23) { italic = false; i += 1; }
            else if (code === 4) { underline = true; i += 1; }
            else if (code === 24) { underline = false; i += 1; }
            else if (code === 39) { fg = null; i += 1; }
            else if (code === 49) { bg = null; i += 1; }
            else if (code === 38 || code === 48) {
                const isFg = code === 38;
                const mode = Number(parts[i + 1]);
                if (mode === 2 && i + 4 < parts.length) {
                    const rgb: Color = [clampByte(Number(parts[i + 2])), clampByte(Number(parts[i + 3])), clampByte(Number(parts[i + 4]))];
                    if (isFg) fg = rgb; else bg = rgb;
                    i += 5;
                } else if (mode === 5 && i + 2 < parts.length) {
                    const idx = Number(parts[i + 2]);
                    const rgb = ansi256ToRgb(Number.isFinite(idx) ? Math.floor(idx) : 0);
                    if (isFg) fg = rgb; else bg = rgb;
                    i += 3;
                } else {
                    i += 2;
                }
            } else if ((code >= 30 && code <= 37) || (code >= 90 && code <= 97)) {
                fg = [...(BASIC_SGR_COLORS[code >= 90 ? code - 90 + 8 : code - 30] ?? DEFAULT_FG)] as Color;
                i += 1;
            } else if ((code >= 40 && code <= 47) || (code >= 100 && code <= 107)) {
                bg = [...(BASIC_SGR_COLORS[code >= 100 ? code - 100 + 8 : code - 40] ?? [0, 0, 0])] as Color;
                i += 1;
            } else {
                // 7 (inverse) and 9 (strikethrough): no run fields, dropped.
                i += 1;
            }
        }
    }
    flush();
    return runs;
}

function colorsEqual(a: Color | null, b: Color | null): boolean {
    if (a === null || b === null) return a === b;
    return a[0] === b[0] && a[1] === b[1] && a[2] === b[2];
}

/**
 * Encodes description runs back to a stored string, emitting 24-bit
 * (`38;2`/`48;2`) control codes for every color — the save-time twin
 * of the legend editor's wrapLegendSymbol. Default runs stay plain
 * text; anything decodable (256-color, basic SGR) comes back as
 * truecolor, so saving normalizes legacy codes.
 */
export function encodeDescRuns(runs: DescRun[]): string {
    let out = '';
    for (const run of runs) {
        if (!run.text) continue;
        const params: string[] = [];
        if (run.bg) params.push(`48;2;${run.bg[0]};${run.bg[1]};${run.bg[2]}`);
        if (run.fg) params.push(`38;2;${run.fg[0]};${run.fg[1]};${run.fg[2]}`);
        if (run.bold) params.push('1');
        if (run.italic) params.push('3');
        if (run.underline) params.push('4');
        if (params.length === 0) {
            out += run.text;
        } else {
            out += `\x1b[${params.join(';')}m${run.text}\x1b[0m`;
        }
    }
    return out;
}

/**
 * Parses a single ANSI-wrapped symbol (one map-editor cell) into a Cell.
 * Handles the engine's wrap_truecolor() output: always a background
 * (`48;2;r;g;b`, black `0;0;0` when unset), always a truecolor foreground,
 * optional style SGRs, and a final reset. Inverse (`7`) and strikethrough
 * (`9`) are parsed and dropped — the editor Cell model has no fields for
 * them, so those attributes cannot round-trip.
 */
export function parseAnsiSymbol(symbol: string): Cell {
    let overlay: CellOverlay | undefined;
    symbol = symbol.replace(CELL_OVERLAY, (_, code: string, red: string, green: string, blue: string) => {
        overlay = parseOverlay(Number(code), [Number(red), Number(green), Number(blue)]) ?? overlay;
        return '';
    });
    let fg: Color = [...DEFAULT_FG];
    let bg: Color = [...TRANSPARENT];
    let bold: boolean | undefined;
    let italic: boolean | undefined;
    let underline: boolean | undefined;
    let char = '';
    let cellFg: Color = [...DEFAULT_FG];
    let cellBg: Color = [...TRANSPARENT];
    let cellBold: boolean | undefined;
    let cellItalic: boolean | undefined;
    let cellUnderline: boolean | undefined;

    // Walk the string in order: SGR sequences update the running state; the
    // first visible character snapshots it. The engine's wrap_* output places
    // the reset AFTER the glyph, so a naive last-wins scan would wipe the
    // cell's colors; capturing at the char avoids that.
    const re = /\x1b\[[0-9;]*m|[^\x1b]/g;
    let m: RegExpExecArray | null;
    while ((m = re.exec(symbol)) !== null) {
        const token = m[0];
        if (token.startsWith('\x1b')) {
            const raw = token.slice(2, -1);
            const parts = raw ? raw.split(';') : ['0'];
            let i = 0;
            while (i < parts.length) {
                const code = Number(parts[i]);
                if (code === 0) {
                    fg = [...DEFAULT_FG];
                    bg = [...TRANSPARENT];
                    bold = undefined;
                    italic = undefined;
                    underline = undefined;
                    i += 1;
                } else if (code === 1) {
                    bold = true;
                    i += 1;
                } else if (code === 22) {
                    bold = false;
                    i += 1;
                } else if (code === 3) {
                    italic = true;
                    i += 1;
                } else if (code === 23) {
                    italic = false;
                    i += 1;
                } else if (code === 4) {
                    underline = true;
                    i += 1;
                } else if (code === 24) {
                    underline = false;
                    i += 1;
                } else if (code === 38 || code === 48) {
                    const isFg = code === 38;
                    const mode = Number(parts[i + 1]);
                    if (mode === 2 && i + 4 < parts.length) {
                        const rgb: Color = [clampByte(Number(parts[i + 2])), clampByte(Number(parts[i + 3])), clampByte(Number(parts[i + 4]))];
                        if (isFg) {
                            fg = rgb;
                        } else {
                            // Engine convention: black background == unset/transparent.
                            bg = rgb[0] === 0 && rgb[1] === 0 && rgb[2] === 0 ? [...TRANSPARENT] : rgb;
                        }
                        i += 5;
                    } else if (mode === 5 && i + 2 < parts.length) {
                        const paletteIndex = Number(parts[i + 2]);
                        const rgb = ansi256ToRgb(Number.isFinite(paletteIndex) ? Math.floor(paletteIndex) : 0);
                        if (isFg) {
                            fg = rgb;
                        } else {
                            bg = rgb[0] === 0 && rgb[1] === 0 && rgb[2] === 0 ? [...TRANSPARENT] : rgb;
                        }
                        i += 3;
                    } else {
                        i += 2;
                    }
                } else {
                    // 7 (inverse) and 9 (strikethrough) deliberately ignored.
                    i += 1;
                }
            }
        } else if (!char) {
            char = token;
            cellFg = [...fg];
            cellBg = [...bg];
            cellBold = bold;
            cellItalic = italic;
            cellUnderline = underline;
        } else {
            char += token;
        }
    }

    return { char, fg: cellFg, bg: cellBg, bold: cellBold, italic: cellItalic, underline: cellUnderline, ...(overlay && { overlay }) };
}

function readTerminalOverlay(cell: XtermCell): CellOverlay | undefined {
    if (!cell.overlay) return;
    const { codePoint, rgb } = cell.overlay;
    return { char: String.fromCodePoint(codePoint), fg: [(rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255] };
}

export async function parseAnsiToCells(ansiString: string, canvasWidth: number, canvasHeight?: number): Promise<Cell[]> {
    // A zero/negative/NaN width would divide by zero below (Infinity rows) and
    // hand xterm a degenerate terminal; clamp to the same bounded range as
    // detectAnsiDimensions.
    const safeWidth = clampAnsiDim(canvasWidth);
    const rows = canvasHeight === undefined
        ? clampAnsiDim(Math.ceil(ansiString.length / safeWidth))
        : clampAnsiDim(canvasHeight);
    const term = new Terminal({ cols: safeWidth, rows, scrollback: 0, allowProposedApi: true });
    try {
        const normalized = ansiString.replace(/(?<!\r)\n/g, '\r\n');
        await writeSync(term, normalized);

        const buf = term.buffer.active;
        const cells: Cell[] = [];
        const nullCell = buf.getNullCell();

        for (let y = 0; y < rows; y++) {
            const line = buf.getLine(y);
            for (let x = 0; x < safeWidth; x++) {
                const c = line?.getCell(x, nullCell);
                if (!c) {
                    cells.push({ char: '', fg: [204, 204, 204], bg: [0, 0, 0] });
                    continue;
                }
                const ch = c.getChars();
                const overlay = readTerminalOverlay(c);
                const { fg, bg } = extractCellColors(c);
                cells.push({
                    char: ch === ' ' ? '' : ch,
                    fg,
                    bg,
                    bold: !!c.isBold() || undefined,
                    italic: !!c.isItalic() || undefined,
                    underline: !!c.isUnderline() || undefined,
                    ...(overlay && { overlay }),
                });
            }
        }

        return cells;
    } finally {
        term.dispose();
    }
}

export async function parseAnsiToState(ansiString: string, width: number, height: number): Promise<CanvasState> {
    const document = readDocument(ansiString);
    if (document) return document.state;
    const safeWidth = clampAnsiDim(width);
    const safeHeight = clampAnsiDim(height);
    const state = new CanvasState(safeWidth, safeHeight, false);
    state.layers = [];
    state.layerIdCounter = 0;
    state.addLayer('Background', true);
    state.activeLayerIndex = 0;

    const [layerData] = ansiString.split(COMPOSITE_PLAYBACK_MARKER, 1);
    const layerChunks = layerData.split(LAYER_BOUNDARY_MARKER);

    for (let li = 0; li < layerChunks.length; li++) {
        if (li > 0) {
            state.addLayer(`Layer ${li + 1}`, false);
            state.activeLayerIndex = state.layers.length - 1;
        }

        const chunk = layerChunks[li];
        const normalizedChunk = chunk.replace(/(?<!\r)\n/g, '\r\n');
        // NB: the terminal and the loops must use the clamped dims, not the
        // raw header values — otherwise a hostile size writes out of bounds
        // of the (clamped) layer grid and leaks an oversized terminal.
        const term = new Terminal({ cols: safeWidth, rows: safeHeight, scrollback: 0, allowProposedApi: true });
        try {
            await writeSync(term, normalizedChunk);

            const buf = term.buffer.active;
            const layer = state.layers[li];
            const nullCell = buf.getNullCell();
            const defaultBg: Color = li === 0 ? [0, 0, 0] : [-1, -1, -1];

            for (let y = 0; y < safeHeight; y++) {
                const line = buf.getLine(y);
                for (let x = 0; x < safeWidth; x++) {
                    const c = line?.getCell(x, nullCell);
                    if (!c) continue;
                    const ch = c.getChars();
                    const overlay = readTerminalOverlay(c);
                    const { fg, bg: rawBg } = extractCellColors(c);
                    const bg = c.isBgDefault() ? [...defaultBg] as Color : rawBg;
                    layer.cells[y][x] = {
                        char: ch === ' ' ? '' : ch,
                        fg,
                        bg,
                        bold: !!c.isBold() || undefined,
                        italic: !!c.isItalic() || undefined,
                        underline: !!c.isUnderline() || undefined,
                        ...(overlay && { overlay }),
                    };
                }
            }
        } finally {
            term.dispose();
        }
    }

    state.activeLayerIndex = 0;
    return state;
}
