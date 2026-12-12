import fontUrl from '../../fonts/KreativeSquare.ttf?url';

// The tile renderer needs a square W and zero extra letter spacing to join
// edges. Only terrain uses the square ASCII face.
export function mapFontFamily(area?: string): string {
    return area === 'maptext' ? 'KreativeSquare' : 'KreativeSquareGrid, KreativeSquare';
}

export function isKreativeSquare(family: string): boolean {
    return /^(?:KreativeSquare|"KreativeSquare"|'KreativeSquare')(?:\s*,|$)/i.test(family.trim());
}

export async function loadKreativeSquareGlyphs(): Promise<number[]> {
    const response = await fetch(fontUrl);
    if (!response.ok) throw new Error(`Could not fetch Kreative Square (${response.status})`);
    const font = new DataView(await response.arrayBuffer());

    // TrueType table directory. The bundled font's cmap format 12 maps
    // Unicode code points in both the BMP and the supplementary planes.
    const tableCount = font.getUint16(4);
    for (let i = 0; i < tableCount; i++) {
        const record = 12 + i * 16;
        if (font.getUint32(record) !== 0x636d6170) continue; // 'cmap'

        const cmap = font.getUint32(record + 8);
        const subtableCount = font.getUint16(cmap + 2);
        for (let j = 0; j < subtableCount; j++) {
            const offset = cmap + 4 + j * 8;
            const subtable = cmap + font.getUint32(offset + 4);
            if (font.getUint16(subtable) !== 12) continue;

            const glyphs: number[] = [];
            const groupCount = font.getUint32(subtable + 12);
            for (let k = 0; k < groupCount; k++) {
                const group = subtable + 16 + k * 12;
                const first = font.getUint32(group);
                const last = font.getUint32(group + 4);
                const firstGlyph = font.getUint32(group + 8);
                // Glyph index zero is .notdef. Skip controls such as Unicode tags.
                for (let cp = first + Number(firstGlyph === 0); cp <= last; cp++) {
                    if (!/[\p{Cc}\p{Cf}\p{Cs}]/u.test(String.fromCodePoint(cp))) glyphs.push(cp);
                }
            }
            return glyphs;
        }
        break;
    }

    throw new Error('Kreative Square has no full Unicode character map');
}
