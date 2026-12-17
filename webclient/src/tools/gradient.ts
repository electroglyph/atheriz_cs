import { Cell, Color, Point } from '../types';
import { lerpColor, sampleGradient } from '../utils/colors';
import { ToolContext } from './Tool';
import { paintCell } from './paint';

function luminance(c: Color): number {
    return (c[0] * 0.299 + c[1] * 0.587 + c[2] * 0.114) / 255;
}

export function createGradient(ctx: ToolContext, start: Point, end: Point) {
    const { gradientStops, gradientTarget, drawOverlay, selectedChar } = ctx.appState;
    const stops: Color[] = gradientStops.length ? gradientStops : [[0, 0, 0], [255, 255, 255]];
    const dx = end.x - start.x;
    const dy = end.y - start.y;
    const lengthSquared = dx * dx + dy * dy;

    return (col: number, row: number, cell: Cell): Cell => {
        const projection = (col - start.x) * dx + (row - start.y) * dy;
        const t = lengthSquared ? Math.max(0, Math.min(1, projection / lengthSquared)) : 0;
        const color = sampleGradient(stops, t);
        if (drawOverlay) {
            const char = cell.overlay?.char ?? selectedChar;
            return paintCell(ctx, col, row, { ...cell, char, fg: color });
        }
        switch (gradientTarget) {
            case 'foreground': return { ...cell, fg: color };
            case 'background': return { ...cell, bg: color };
            case 'both': return { ...cell, fg: color, bg: color };
            case 'luminance':
            case 'inverse-luminance': {
                const fg = luminance(cell.fg);
                const bg = cell.bg[0] === -1 ? -1 : luminance(cell.bg);
                const useBackground = bg >= 0 && (!cell.char.trim() || bg > fg);
                const brightness = useBackground ? bg : fg;
                const weight = gradientTarget === 'luminance' ? brightness : 1 - brightness;
                const channel = useBackground ? 'bg' : 'fg';
                return { ...cell, [channel]: lerpColor(cell[channel], color, weight * weight) };
            }
        }
    };
}
