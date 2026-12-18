import { getSextantBits } from './transformMappings';

// Each pair of bits describes the left and right halves of one row.
// Unicode puts octants already encoded as blocks outside the octant range.
const octants = new Map<number, number>([
    [0x1cea8, 1], [0x1ceab, 2], [0x1fb82, 3], [0x1fbe6, 20], [0x1fbe7, 40],
    [0x1fb85, 63], [0x1cea3, 64], [0x1cea0, 128], [0x2582, 192], [0x2586, 252],
]);
const quadrants = ' ▘▝▀▖▌▞▛▗▚▐▜▄▙▟█';
for (let i = 0; i < quadrants.length; i++) {
    const pair = (i & 3) | ((i & 12) << 2);
    octants.set(quadrants.charCodeAt(i), pair | (pair << 2));
}
const existing = new Set(octants.values());
for (let mask = 0, code = 0x1cd00; mask < 256; mask++) {
    if (!existing.has(mask)) octants.set(code++, mask);
}

// Fractional blocks use eighths of the cell on each axis.
type Block = [left: number, top: number, right: number, bottom: number];
const blocks = new Map<number, Block[]>();
for (let i = 1; i <= 8; i++) {
    blocks.set(0x2580 + i, [[0, 8 - i, 8, 8]]);
    blocks.set(0x2590 - i, [[0, 0, i, 8]]);
}
for (const [index, size] of [2, 3, 5, 6, 7].entries()) {
    blocks.set(0x1fb82 + index, [[0, 0, 8, size]]);
    blocks.set(0x1fb87 + index, [[8 - size, 0, 8, 8]]);
}
blocks.set(0x2594, [[0, 0, 8, 1]]);
blocks.set(0x2595, [[7, 0, 8, 8]]);
for (let i = 1; i <= 6; i++) {
    blocks.set(0x1fb70 + i - 1, [[i, 0, i + 1, 8]]);
    blocks.set(0x1fb76 + i - 1, [[0, i, 8, i + 1]]);
}
for (let i = 0; i < 4; i++) {
    const x = i >= 2 ? 7 : 0;
    const y = i === 0 || i === 3 ? 7 : 0;
    blocks.set(0x1fb7c + i, [[x, 0, x + 1, 8], [1 - x / 7, y, 8 - x / 7, y + 1]]);
}
blocks.set(0x1fb80, [[0, 0, 8, 1], [0, 7, 8, 8]]);
blocks.set(0x1fb81, [[0, 0, 8, 1], [0, 2, 8, 3], [0, 4, 8, 5], [0, 7, 8, 8]]);
for (let i = 0; i < 16; i++) {
    const x = (i % 4) * 2;
    const y = Math.floor(i / 4) * 2;
    blocks.set(0x1ce90 + i, [[x, y, x + 2, y + 2]]);
}

blocks.set(0x1fbce, [[0, 0, 16 / 3, 8]]);
blocks.set(0x1fbcf, [[0, 0, 8 / 3, 8]]);
for (const [i, size] of [4, 6, 6, 4].entries()) {
    const left = i < 2 ? 8 - size : 0;
    const top = left;
    blocks.set(0x1cea0 + i, [[left, 6, left + size, 8]]);
    blocks.set(0x1cea4 + i, [[0, top, 2, top + size]]);
    blocks.set(0x1cea8 + i, [[8 - left - size, 0, 8 - left, 2]]);
    blocks.set(0x1ceac + i, [[6, 8 - top - size, 8, 8 - top]]);
}

// Endpoints on a 2×3 grid. The next eleven diagonals mirror these
// horizontally, and the upper blocks fill the opposite side of each line.
const diagonals = [
    [0, 2, 1, 3], [0, 2, 2, 3], [0, 1, 1, 3], [0, 1, 2, 3], [0, 0, 1, 3],
    [0, 1, 1, 0], [0, 1, 2, 0], [0, 2, 1, 0], [0, 2, 2, 0], [0, 3, 1, 0], [0, 2, 2, 1],
];

export function isMosaic(text: string): boolean {
    const code = text.codePointAt(0);
    return code !== undefined && code >= 0x2580 && text.length === (code > 0xffff ? 2 : 1)
        && ((code >= 0x1fb00 && code <= 0x1fb67) || octants.has(code) || blocks.has(code));
}

/** Round shared edges once in device pixels, including at fractional zoom. */
export function drawMosaic(ctx: CanvasRenderingContext2D, text: string, x: number, y: number,
    width: number, height: number, scale = 1): void {
    const code = text.codePointAt(0)!;
    const snap = (value: number) => Math.round(value * scale) / scale;
    const parts = blocks.get(code);
    if (parts) {
        for (const [l, t, r, b] of parts) {
            const left = snap(x + width * l / 8);
            const top = snap(y + height * t / 8);
            ctx.fillRect(left, top, snap(x + width * r / 8) - left, snap(y + height * b / 8) - top);
        }
        return;
    }
    if (code >= 0x1fb3c && code <= 0x1fb67) {
        const index = code - 0x1fb3c;
        const [x1, y1, x2, y2] = diagonals[index % 11];
        const mirror = index % 22 >= 11;
        const px = (n: number) => snap(x + width * (mirror ? 2 - n : n) / 2);
        const py = (n: number) => snap(y + height * n / 3);
        const edge = index < 22 ? 3 : 0;
        ctx.beginPath();
        ctx.moveTo(px(x1), py(y1));
        ctx.lineTo(px(x2), py(y2));
        if (x2 < 2 && y2 !== edge) ctx.lineTo(px(2), py(y2));
        if (x2 === 2 || y2 !== edge) ctx.lineTo(px(2), py(edge));
        ctx.lineTo(px(0), py(edge));
        ctx.fill();
        return;
    }
    const mask = octants.get(code);
    const bits = mask ?? getSextantBits(text);
    const rows = mask === undefined ? 3 : 4;
    const left = snap(x);
    const middle = snap(x + width / 2);
    const right = snap(x + width);
    let top = snap(y);
    for (let row = 0; row < rows; row++) {
        const pair = (bits >> (row * 2)) & 3;
        const bottom = snap(y + height * (row + 1) / rows);
        if (pair) {
            const start = pair === 2 ? middle : left;
            ctx.fillRect(start, top, (pair === 1 ? middle : right) - start, bottom - top);
        }
        top = bottom;
    }
}
