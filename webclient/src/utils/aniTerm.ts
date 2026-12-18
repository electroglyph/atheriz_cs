const assets = import.meta.env.BASE_URL + 'assets/aniterm-v32-1/';

export async function renderAniTerm(buffer: ArrayBuffer, cols: number, rows: number, tier: 'full' | 'blocks'): Promise<string> {
    if (cols * rows > 65536) throw new Error('Reduce the output size to 65,536 cells or fewer.');
    const bitmap = await createImageBitmap(new Blob([buffer]));
    const { width, height } = bitmap;
    let pixels: ArrayBuffer;
    try {
        if (width * height > 33554432) throw new Error('The source image exceeds 33,554,432 pixels.');
        const canvas = document.createElement('canvas');
        canvas.width = width;
        canvas.height = height;
        const ctx = canvas.getContext('2d');
        if (!ctx) throw new Error('Could not read image pixels.');
        ctx.drawImage(bitmap, 0, 0);
        pixels = ctx.getImageData(0, 0, width, height).data.buffer;
    } finally {
        bitmap.close();
    }

    const response = await fetch(assets + 'aniterm_v32.bin');
    if (!response.ok) throw new Error(`Could not load AniTerm model (HTTP ${response.status}).`);
    const model = await response.arrayBuffer();
    // Each job owns its worker so overlapping imports cannot mix tiers or replies.
    const worker = new Worker(assets + 'worker.js', { type: 'module' });
    try {
        return await new Promise<string>((resolve, reject) => {
            worker.onerror = event => reject(new Error(event.message || 'Could not start AniTerm.'));
            worker.onmessage = ({ data }) => {
                if (data.ready) {
                    worker.postMessage({ pixels, width, height, cols, rows, format: 'ansi' }, [pixels]);
                } else if (data.error) reject(new Error(data.error));
                else resolve(data.ansi);
            };
            worker.postMessage({ model, tier }, [model]);
        });
    } finally {
        worker.terminate();
    }
}
