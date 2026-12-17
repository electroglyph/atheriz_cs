import { Cell, Color, GradientPattern, Point } from '../types';
import { lerpColor, sampleGradient } from '../utils/colors';
import { ToolContext } from './Tool';
import { paintCell } from './paint';

function luminance(c: Color): number {
    return (c[0] * 0.299 + c[1] * 0.587 + c[2] * 0.114) / 255;
}

// The drag defines the coordinate system. Selection only determines which
// cells are sampled, so even disjoint regions share the same origin and scale.
export function gradientPosition(pattern: GradientPattern, start: Point, end: Point) {
    const dx = end.x - start.x;
    const dy = end.y - start.y;
    const lengthSquared = dx * dx + dy * dy;
    if (!lengthSquared) return () => 0;

    return (col: number, row: number): number => {
        const x = col - start.x;
        const y = row - start.y;
        const along = x * dx + y * dy;
        const across = y * dx - x * dy;
        switch (pattern) {
            case 'linear': return Math.max(0, Math.min(1, along / lengthSquared));
            case 'reflected': return Math.min(1, Math.abs(along) / lengthSquared);
            case 'diamond': return Math.min(1, (Math.abs(along) + Math.abs(across)) / lengthSquared);
            case 'conic': {
                if (!x && !y) return 0;
                const turns = Math.atan2(across, along) / (2 * Math.PI);
                return turns < 0 ? turns + 1 : turns;
            }
            case 'radial':
            case 'rings': {
                const radius = Math.sqrt((x * x + y * y) / lengthSquared);
                return pattern === 'rings' ? 1 - Math.abs(radius % 2 - 1) : Math.min(1, radius);
            }
        }
    };
}

export function createGradient(ctx: ToolContext, start: Point, end: Point) {
    const { gradientStops, gradientTarget, drawOverlay, selectedChar } = ctx.appState;
    const stops: Color[] = gradientStops.length ? gradientStops : [[0, 0, 0], [255, 255, 255]];
    const position = gradientPosition(ctx.appState.gradientPattern ?? 'linear', start, end);
    return (col: number, row: number, cell: Cell): Cell => {
        const color = sampleGradient(stops, position(col, row));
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
