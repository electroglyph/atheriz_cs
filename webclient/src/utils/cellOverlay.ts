import { CellOverlay, Color } from '../types';
import { isValidColor } from './colors';

export const CELL_OVERLAY = /\x1b\[>(\d+);(\d+);(\d+);(\d+)\+z/g;

export function makeOverlay(char: string, fg: Color): CellOverlay | undefined {
    if (!/^[^\p{Mark}\p{Control}\p{Format}\p{Surrogate}\s]$/u.test(char) || columnWidth(char) !== 1 || !isValidColor(fg)) return;
    return { char, fg };
}

export function parseOverlay(codePoint: number, fg: Color): CellOverlay | undefined {
    if (!Number.isInteger(codePoint) || codePoint < 0 || codePoint > 0x10ffff) return;
    return makeOverlay(String.fromCodePoint(codePoint), fg);
}

export function overlayEscape(overlay: CellOverlay): string {
    return '\x1b[>' + overlay.char.codePointAt(0) + ';' + overlay.fg.join(';') + '+z';
}

export function positionedOverlay(col: number, row: number, overlay: CellOverlay): string {
    return '\x1b[' + (row + 1) + ';' + (col + 1) + 'H' + overlayEscape(overlay);
}

export function columnWidth(glyph: string): number {
    if (/^[\p{Mark}\p{Control}\p{Format}]$/u.test(glyph)) return 0;
    const code = glyph.codePointAt(0)!;
    // East Asian wide and fullwidth characters occupy two terminal cells.
    if (code >= 0x1100 && (code <= 0x115f || code === 0x2329 || code === 0x232a
        || (code >= 0x2e80 && code <= 0xa4cf && code !== 0x303f)
        || (code >= 0xac00 && code <= 0xd7a3) || (code >= 0xf900 && code <= 0xfaff)
        || (code >= 0xfe10 && code <= 0xfe19) || (code >= 0xfe30 && code <= 0xfe6f)
        || (code >= 0xff00 && code <= 0xff60) || (code >= 0xffe0 && code <= 0xffe6)
        || (code >= 0x20000 && code <= 0x3fffd))) return 2;
    return 1;
}
