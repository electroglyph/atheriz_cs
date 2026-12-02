import { CanvasState } from '../state/CanvasState';
import { Color } from '../types';
import { positionedOverlay } from '../utils/cellOverlay';

// This sequence is used as a layer boundary marker in .ans files.
// Save-cursor x3 + Restore-cursor x3 is a no-op in any standard terminal,
// but is distinctive enough for our parser to detect.
export const LAYER_BOUNDARY_MARKER = '\x1b[s\x1b[u\x1b[s\x1b[u\x1b[s\x1b[u';

// The terminal plays the correction pass. The editor imports the layers above it.
export const COMPOSITE_PLAYBACK_MARKER = '\x1b[s\x1b[s\x1b[u\x1b[u\x1b[s\x1b[u';

export class AnsiExporter {
    public static export(state: CanvasState): string {
        const { layers } = state;
        // Export the server grid (violet rect), not the whole viewport:
        // margin cells outside the bounds are editor-only working space.
        // Cursor addresses are 1-based within the cropped output.
        const b = state.serverBounds ?? { col: 0, row: 0, w: state.width, h: state.height };
        const width = b.w;
        const height = b.h;

        // Empty guard: a canvas with no layers (e.g. all layers deleted)
        // exports a bare reset instead of throwing on layers[0].
        // Note: only the violet server grid is exported. Viewport margin
        // cells and overflowCells (out-of-bounds writes) are intentionally
        // dropped, not serialized.
        if (!layers || layers.length === 0) {
            return '\x1b[0m';
        }

        let out = `\x1b[8;${height};${width}t\x1b[2J\x1b[H`;

        const emitStyle = (cell: { bold?: boolean; italic?: boolean; underline?: boolean }, current: { bold: boolean; italic: boolean; underline: boolean }): { bold: boolean; italic: boolean; underline: boolean } => {
            const bold = !!cell.bold;
            const italic = !!cell.italic;
            const underline = !!cell.underline;
            if (bold !== current.bold || italic !== current.italic || underline !== current.underline) {
                const codes: number[] = [];
                if (bold !== current.bold) codes.push(bold ? 1 : 22);
                if (italic !== current.italic) codes.push(italic ? 3 : 23);
                if (underline !== current.underline) codes.push(underline ? 4 : 24);
                out += `\x1b[${codes.join(';')}m`;
            }
            return { bold, italic, underline };
        };

        // Background Layer: Exported as a full raster sequence. 
        // We emit every cell to guarantee a solid base, avoiding transparent holes during rendering.
        // A hidden background layer matches the preview (which composites visible
        // layers over black), so emit a plain black raster as the base instead.
        const bgLayer = layers[0];
        const bgHidden = !bgLayer.visible;
        let currentFg: Color | null = null;
        let currentBg: Color | null = null;
        let currentStyle = { bold: false, italic: false, underline: false };
        const backgroundOverlays: string[] = [];
        const overlayPositions = new Set<number>();

        for (let r = 0; r < height; r++) {
            out += `\x1b[${r + 1};1H`;
            for (let c = 0; c < width; c++) {
                const cell = bgLayer.cells[r + b.row][c + b.col];
                const char = bgHidden ? ' ' : (cell.char || ' ');

                // A layer promoted to index 0 (after the original bg was deleted) may still
                // carry transparent bg sentinel values [-1,-1,-1]. Resolve to black here so
                // we never emit invalid negative color components into the escape sequence.
                const bg: Color = (bgHidden || cell.bg[0] === -1) ? [0, 0, 0] : cell.bg;

                const bgChanged = !currentBg || currentBg[0] !== bg[0] || currentBg[1] !== bg[1] || currentBg[2] !== bg[2];
                const fgChanged = !currentFg || currentFg[0] !== cell.fg[0] || currentFg[1] !== cell.fg[1] || currentFg[2] !== cell.fg[2];

                if (bgChanged) {
                    out += `\x1b[48;2;${bg[0]};${bg[1]};${bg[2]}m`;
                    currentBg = bg;
                }
                if (char !== ' ' && fgChanged) {
                    out += `\x1b[38;2;${cell.fg[0]};${cell.fg[1]};${cell.fg[2]}m`;
                    currentFg = cell.fg;
                }
                currentStyle = emitStyle(bgHidden ? {} : cell, currentStyle);

                out += char;
                if (!bgHidden && cell.overlay) {
                    backgroundOverlays.push(positionedOverlay(c, r, cell.overlay));
                    overlayPositions.add(r * width + c);
                }
            }
        }
        out += backgroundOverlays.join('');

        // Overlay Layers: Exported sparsely.
        // To minimize file size and avoid overwriting lower layers unnecessarily,
        // we only emit cursor jumps and ANSI sequences for non-transparent cells.
        // Layers with no visible content emit no boundary marker at all, so an
        // empty overlay round-trips to zero bytes instead of a stray marker.
        const corrections = new Set<number>();
        for (let li = 1; li < layers.length; li++) {
            const layer = layers[li];
            if (!layer.visible) continue;
            let hasContent = false;
            for (let r = 0; r < height && !hasContent; r++) {
                for (let c = 0; c < width; c++) {
                    const cell = layer.cells[r + b.row][c + b.col];
                    if (cell.overlay || (cell.char && cell.char.trim() !== '') || cell.bg[0] !== -1) {
                        hasContent = true;
                        break;
                    }
                }
            }
            if (!hasContent) continue;
            out += LAYER_BOUNDARY_MARKER + '\x1b[0m';

            currentStyle = { bold: false, italic: false, underline: false };
            const layerOverlays: string[] = [];

            for (let r = 0; r < height; r++) {
                for (let c = 0; c < width; c++) {
                    const cell = layer.cells[r + b.row][c + b.col];
                    if (cell.overlay) {
                        layerOverlays.push(positionedOverlay(c, r, cell.overlay));
                        overlayPositions.add(r * width + c);
                    }

                    const hasChar = cell.char && cell.char.trim() !== '';
                    const hasBg = cell.bg[0] !== -1;
                    if (!hasChar && !hasBg) continue;

                    out += `\x1b[${r + 1};${c + 1}H`;

                    if (hasBg) {
                        out += `\x1b[48;2;${cell.bg.join(';')}m`;
                    } else {
                        out += '\x1b[49m';
                    }
                    if (!hasChar || !hasBg) corrections.add(r * width + c);

                    const char = cell.char || ' ';
                    if (char !== ' ') {
                        out += `\x1b[38;2;${cell.fg[0]};${cell.fg[1]};${cell.fg[2]}m`;
                    }
                    currentStyle = emitStyle(cell, currentStyle);

                    out += char;
                }
            }
            out += layerOverlays.join('');
        }

        // Trailing-newline convention (pinned): the export ends with a bare
        // reset and NO trailing newline, matching buildCompositeAnsiPreview.
        // detectAnsiDimensions already ignores trailing blank lines, so files
        // saved either way still measure identically.
        if (corrections.size > 0 || overlayPositions.size > 0) {
            out += COMPOSITE_PLAYBACK_MARKER;
            for (const index of corrections) {
                const r = Math.floor(index / width);
                const c = index % width;
                const cell = state.getCompositeCell(c + b.col, r + b.row);
                if (!cell) continue;
                out += `\x1b[${r + 1};${c + 1}H\x1b[0;38;2;${cell.fg.join(';')};48;2;${cell.bg.join(';')}m`;
                emitStyle(cell, { bold: false, italic: false, underline: false });
                out += cell.char || ' ';
            }
            // Normal terminal writes clear overlays, so replay the visible overlays last.
            for (const index of overlayPositions) {
                const r = Math.floor(index / width), c = index % width;
                const overlay = state.getCompositeCell(c + b.col, r + b.row)?.overlay;
                if (overlay) out += positionedOverlay(c, r, overlay);
            }
        }
        out += `\x1b[0m`;
        return out;
    }

    public static download(state: CanvasState, filename: string = 'drawing.ans') {
        const data = this.export(state);
        const blob = new Blob([data], { type: 'text/plain' });
        const url = URL.createObjectURL(blob);

        const a = document.createElement('a');
        a.href = url;
        a.download = filename;
        document.body.appendChild(a);
        a.click();

        setTimeout(() => {
            document.body.removeChild(a);
            URL.revokeObjectURL(url);
        }, 100);
    }
}
