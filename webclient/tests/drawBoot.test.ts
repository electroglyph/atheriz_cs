// @vitest-environment jsdom
// Boot harness: runs the real initApp() in jsdom with a stubbed layout
// and 2D context, proving the boot wiring unit tests cannot see — the
// view grows to cover the viewport and the loaded grid is scrolled into
// view instead of opening on empty margin.
import { describe, it, expect, vi, beforeEach } from 'vitest';
import { version } from '../package.json';
import editorHtml from '../index.html?raw';

const MAIN_IDS = [
    'ansi-upload',
    'btn-create-rooms',
    'btn-delete-rooms',
    'btn-edit-legend',
    'btn-preview',
    'btn-room-toggle',
    'room-color-swatch',
    'btn-room-color',
    'btn-load-image',
    'btn-load-ansi',
    'btn-save-server',
    'btn-color-adjust',
    'btn-zoom-in',
    'btn-zoom-out',
    'char-palette',
    'fg-picker-container',
    'bg-picker-container',
    'gradient-picker-container',
    'layer-manager-container',
    'map-connection-status',
    'room-editor-container',
    'sidebar',
    'sidebar-resizer',
    'right-sidebar',
    'right-sidebar-resizer',
];

const EXTRA_IDS = [
    'btn-export', 'btn-import-cancel', 'btn-import-confirm', 'btn-new',
    'btn-new-cancel', 'btn-new-confirm', 'btn-redo', 'btn-text-cancel',
    'btn-text-confirm', 'btn-undo', 'chafa-options-container',
    'char-scan-status', 'color-adjust-all-layers', 'color-adjust-brightness',
    'color-adjust-brightness-val', 'color-adjust-cancel', 'color-adjust-contrast',
    'color-adjust-contrast-val', 'color-adjust-hue', 'color-adjust-hue-val',
    'color-adjust-modal', 'color-adjust-ok', 'color-adjust-saturation',
    'color-adjust-saturation-val', 'color-picker-modal', 'cp-b', 'cp-cancel',
    'cp-g', 'cp-hex', 'cp-hue-bar', 'cp-ok', 'cp-preview', 'cp-r', 'cp-sv-field',
    'eyedropper-target-select', 'fill-mode-select', 'font-select', 'gfp-cancel',
    'gfp-list', 'gfp-ok', 'gfp-search', 'gfp-sentinel', 'gfp-tabs',
    'google-font-picker-modal', 'gradient-target-select', 'image-import-modal',
    'image-upload', 'import-error', 'import-height', 'import-width',
    'legend-add-btn', 'legend-cancel-btn', 'legend-editor-list',
    'legend-editor-modal', 'legend-save-btn', 'line-diagonal-checkbox',
    'line-mode-select', 'new-canvas-modal', 'new-height', 'new-width',
    'oval-mode-select', 'preview-window', 'rect-mode-select', 'rotate-mode-select',
    'select-mode-select', 'text-chafa-options-container', 'text-tool-align',
    'text-tool-font', 'text-tool-google-fonts-btn', 'text-tool-height-chars',
    'text-tool-input', 'text-tool-modal', 'text-tool-preview',
    'text-tool-stretch', 'text-tool-stretch-val', 'text-tool-style',
    'text-tool-width-chars', 'tool-brush', 'tool-erase', 'tool-eyedropper',
    'tool-fill', 'tool-gradient', 'tool-line', 'tool-move', 'tool-oval',
    'tool-rect', 'tool-rotate', 'tool-select', 'tool-text', 'tool-type',
    'type-style-select', 'type-tool-cancel', 'type-tool-input',
    'type-tool-modal', 'type-tool-ok', 'char-map-modal',
    'char-map-scroll-container', 'char-map-inner', 'char-map-selection',
    'btn-char-cancel', 'btn-char-confirm', 'move-denied-modal',
    'move-denied-modal-message', 'move-denied-modal-ok', 'map-error-modal',
    'map-error-modal-message', 'map-error-modal-ok', 'confirm-modal',
    'confirm-modal-message', 'confirm-modal-ok', 'confirm-modal-cancel',
    'toggle-overlay',
];

function tagFor(id: string): string {
    if (id === 'toggle-overlay') return 'button';
    if (id === 'text-tool-input') return 'textarea';
    if (id === 'text-tool-preview') return 'canvas';
    if (id.includes('upload')) return 'input';
    if (id === 'gfp-search' || id === 'cp-hex' || id === 'type-tool-input') return 'input';
    if (id === 'line-diagonal-checkbox' || id === 'color-adjust-all-layers') return 'input';
    if (/^(cp-[rgb]|new-(width|height)|import-(width|height)|text-tool-(width|height)-chars|color-adjust-(brightness|contrast|hue|saturation))$/.test(id)) return 'input';
    if (id.endsWith('-select') || id === 'text-tool-font' || id === 'text-tool-style' || id === 'text-tool-align' || id === 'font-select') return 'select';
    if (/^(btn-|.*-(cancel|confirm|ok|save-btn|add-btn))/.test(id) || id === 'gfp-ok') return 'button';
    return 'div';
}

function absorbing2DContext(): unknown {
    return new Proxy(
        {},
        {
            get: (_t, p) => {
                if (p === 'measureText') return () => ({});
                if (p === 'getImageData') return () => ({ data: [] });
                if (p === 'getContextAttributes') return () => ({ alpha: true });
                return () => undefined;
            },
            set: () => true,
        },
    );
}

function installStubs(): void {
    let html = `<div id="canvas-container"><canvas id="main-canvas"></canvas></div>`;
    for (const id of [...MAIN_IDS, ...EXTRA_IDS]) {
        html += `<${tagFor(id)} id="${id}"></${tagFor(id)}>`;
    }
    document.body.innerHTML = html;
    const markup = new DOMParser().parseFromString(editorHtml, 'text/html');
    document.body.append(markup.getElementById('btn-about')!, markup.getElementById('about-editor')!);
    document.getElementById('fill-mode-select')!.replaceWith(markup.getElementById('fill-mode-select')!);
    document.getElementById('map-error-modal')!.classList.add('hidden');
    // ColorAdjustDialog drags its modal by .modal-content > h2.
    const colorModal = document.getElementById('color-adjust-modal');
    if (colorModal) colorModal.innerHTML = '<div class="modal-content"><h2>Color</h2></div>';
    vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue(
        absorbing2DContext() as RenderingContext,
    );
    vi.stubGlobal('Path2D', class { rect() {} });
    vi.stubGlobal('IntersectionObserver', class {
        observe(): void {}
        unobserve(): void {}
        disconnect(): void {}
    });
    (document as unknown as Record<string, unknown>).fonts = {
        ready: Promise.resolve(),
        load: async () => [],
        check: () => true,
    };
    localStorage.clear();
}

async function bootDrawApp(): Promise<void> {
    await import('../src/main');
    // initApp is async behind document.fonts.ready: poll until the boot
    // wiring under test has run (bounded; failure surfaces as timeout).
    await vi.waitFor(() => {
        const scroller = document.getElementById('canvas-container');
        if (!scroller || scroller.scrollLeft === 0) throw new Error('boot scroll pending');
    });
}

function createCanvas() {
    document.getElementById('btn-new')!.click();
    document.querySelector<HTMLInputElement>('#new-width')!.value = '10';
    document.querySelector<HTMLInputElement>('#new-height')!.value = '6';
    document.getElementById('btn-new-confirm')!.click();
}

function drawGesture(tool: string, col: number, row: number, endCol = col, endRow = row) {
    document.getElementById('tool-' + tool)!.click();
    canvasGesture(col, row, endCol, endRow);
}

function canvasGesture(col: number, row: number, endCol: number, endRow: number) {
    const canvas = document.querySelector<HTMLCanvasElement>('#main-canvas')!;
    vi.spyOn(canvas, 'getBoundingClientRect').mockReturnValue({
        x: 0, y: 0, left: 0, top: 0, right: canvas.width, bottom: canvas.height,
        width: canvas.width, height: canvas.height, toJSON: () => ({}),
    });
    const point = (x: number, y: number) => ({
        button: 0, clientX: (128 + x) * 11 + 2, clientY: (128 + y) * 22 + 2,
    });
    canvas.dispatchEvent(new MouseEvent('mousedown', point(col, row)));
    if (endCol !== col || endRow !== row) window.dispatchEvent(new MouseEvent('mousemove', point(endCol, endRow)));
    window.dispatchEvent(new MouseEvent('mouseup', point(endCol, endRow)));
}

interface DrawSocket {
    sent: string[];
    open(): void;
    close(): void;
    receive(data: string): void;
}

async function bootWithRoom(instances: DrawSocket[] = [], rooms = [{ x: 0, y: 0, desc: 'R', exits: [] }]) {
    // Fake draw socket: main constructs the session with `new
    // WebSocket(url)`, so stub the global and drive the wire by hand.
    vi.stubGlobal('WebSocket', class {
        readyState = 0;
        onopen: ((e: Event) => void) | null = null;
        onclose: ((e: CloseEvent) => void) | null = null;
        onerror: ((e: Event) => void) | null = null;
        onmessage: ((e: MessageEvent) => void) | null = null;
        sent: string[] = [];
        constructor() { instances.push(this); }
        send(data: string): void { this.sent.push(data); }
        close(): void {
            this.readyState = 3;
            this.onclose?.(new CloseEvent('close'));
        }
        open(): void { this.readyState = 1; this.onopen?.(new Event('open')); }
        receive(data: string): void {
            this.onmessage?.(new MessageEvent('message', { data }));
        }
    });
    // Seed the launch grant without going through the network.
    localStorage.setItem('atheriz_draw_grant', JSON.stringify({
        key: 'K0',
        payload: {
            area: 'T', z: 0,
            grid: rooms.length > 0 ? [[0, 0, 'A']] : [],
            rooms,
        },
    }));
    localStorage.setItem('atheriz_draw_grant_ts', String(Date.now()));
    await bootDrawApp();
    expect(instances).toHaveLength(1);
    const socket = instances[0];
    socket.open();
    socket.receive('["map_ack",[0,"K1"],{}]');
    return socket;
}

async function startNewCanvasAfterLoadingRooms() {
    await bootDrawApp();
    const { AnsiExporter } = await import('../src/export/AnsiExporter');
    const { CanvasState } = await import('../src/state/CanvasState');
    const rooms = [{ x: 0, y: 0, name: 'Gatehouse', desc: 'An old gate.',
        exits: [{ name: 'bridge', aliases: [], coord: ['Town', 1, 0, 0] as [string, number, number, number] }] }];
    const file = new File([AnsiExporter.export(new CanvasState(4, 4), {
        map: { area: 'Town', z: 0, grid: [], rooms, legend: [], playerSymbol: 'X' },
        originX: 0, originY: 0, drawOverlay: false, settings: undefined,
    })], 'town.ans');
    const input = document.querySelector<HTMLInputElement>('#ansi-upload')!;
    Object.defineProperty(input, 'files', { value: [file] });
    input.dispatchEvent(new Event('change'));
    const download = vi.spyOn(AnsiExporter, 'download').mockImplementation(() => {});
    const exportRooms = () => {
        document.getElementById('btn-export')!.click();
        return download.mock.lastCall?.[2]?.map?.rooms;
    };
    await vi.waitFor(() => expect(exportRooms()).toEqual(rooms));

    drawGesture('select', 0, 3, 1, 3);
    createCanvas();
    return { rooms, exportRooms, download };
}

describe('draw boot wiring', () => {
    beforeEach(() => {
        vi.restoreAllMocks();
        vi.resetModules();
        installStubs();
    });

    it('opens About with the installed webclient version and project links', async () => {
        await bootDrawApp();
        const dialog = document.querySelector<HTMLDialogElement>('#about-editor')!;
        // jsdom lacks the native modal API.
        dialog.showModal = () => { dialog.open = true; };
        document.getElementById('btn-about')!.click();
        expect(dialog.open).toBe(true);
        expect(dialog.textContent).toContain(version);
        const [project, notes] = Array.from(dialog.querySelectorAll('a'));
        expect(new URL(project.href).hostname).toBe('github.com');
        expect(notes.href.startsWith(project.href + '/')).toBe(true);
        expect(notes.pathname).toMatch(/CHANGELOG\.md$/);
    });

    it('keeps undo shortcuts inside the About dialog away from the canvas', async () => {
        await bootDrawApp();
        const shortcut = vi.fn();
        window.addEventListener('keydown', shortcut);
        try {
            document.querySelector('#about-editor button')!.dispatchEvent(
                new KeyboardEvent('keydown', { key: 'z', ctrlKey: true, bubbles: true }));
            expect(shortcut).not.toHaveBeenCalled();
        } finally {
            window.removeEventListener('keydown', shortcut);
        }
    });

    it('keeps the connection warning visible while reconnecting and clears it after the socket opens', async () => {
        const sockets: DrawSocket[] = [];
        const socket = await bootWithRoom(sockets);
        const status = document.getElementById('map-connection-status')!;
        expect(status.textContent).toBe('');

        vi.useFakeTimers();
        try {
            socket.close();
            expect(status.textContent).toMatch(/connection lost.*reconnecting/i);

            await vi.advanceTimersByTimeAsync(650);
            expect(status.textContent).toMatch(/reconnecting/i);
            sockets[1].open();
            expect(status.textContent).toBe('');
        } finally {
            vi.useRealTimers();
        }
    });

    it('reports exhausted retries in the status bar without opening a dialog', async () => {
        const sockets: DrawSocket[] = [];
        await bootWithRoom(sockets);

        vi.useFakeTimers();
        const random = vi.spyOn(Math, 'random').mockReturnValue(0);
        try {
            for (const [index, delay] of [500, 1000, 2000].entries()) {
                sockets[index].close();
                await vi.advanceTimersByTimeAsync(delay);
            }
            sockets[3].close();
            await vi.advanceTimersByTimeAsync(30_000);
            expect(sockets).toHaveLength(4);
            expect(document.getElementById('map-connection-status')!.textContent).toMatch(/disconnected.*export ansi/i);
            expect(document.getElementById('map-error-modal')!.classList.contains('hidden')).toBe(true);
        } finally {
            vi.useRealTimers();
            random.mockRestore();
        }
    });

    it('shows the server rejection reason in the status bar without opening a dialog', async () => {
        const socket = await bootWithRoom();
        socket.receive('["map_edit_reject",["expired"],{}]');

        expect(document.getElementById('map-connection-status')!.textContent).toContain('expired');
        expect(document.getElementById('map-error-modal')!.classList.contains('hidden')).toBe(true);
    });

    it('allows creating rooms in a connected map with no existing rooms', async () => {
        const socket = await bootWithRoom([], []);
        expect(document.getElementById('map-connection-status')!.textContent).toBe('');
        drawGesture('select', 0, 0, 1, 0);
        const createButton = document.getElementById('btn-create-rooms')!;
        expect(createButton.style.display).not.toBe('none');
        createButton.click();
        expect(socket.sent.map(message => JSON.parse(message)[0])).toContain('map_create_rooms');
    });

    it('leaves the connection status empty for a local drawing', async () => {
        await bootDrawApp();
        expect(document.getElementById('map-connection-status')!.textContent).toBe('');
    });

    it('reports a missing session in the status bar when saving a local drawing to the server', async () => {
        await bootDrawApp();
        document.getElementById('btn-save-server')!.click();
        expect(document.getElementById('map-connection-status')!.textContent).toMatch(/no server session/i);
        expect(document.getElementById('map-error-modal')!.classList.contains('hidden')).toBe(true);
    });

    it('undoes and redoes Escape once per deselection, including with another tool active', async () => {
        await bootWithRoom();
        const button = (id: string) => document.getElementById(id) as HTMLButtonElement;
        const roomSelected = () => button('btn-delete-rooms').style.display !== 'none';
        drawGesture('select', 0, 1, 1, 1);
        button('tool-move').click();
        expect(roomSelected()).toBe(true);
        const escape = () => window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
        escape();
        escape();
        expect(roomSelected()).toBe(false);
        button('btn-undo').click();
        expect(roomSelected()).toBe(true);
        button('btn-undo').click();
        expect(roomSelected()).toBe(false);
        expect(button('btn-undo').disabled).toBe(true);
        button('btn-redo').click();
        expect(roomSelected()).toBe(true);
        button('btn-redo').click();
        expect(roomSelected()).toBe(false);
    });

    it('activates Move after pasting and accepts a drag without another toolbar click', async () => {
        await bootDrawApp();
        const { AnsiExporter } = await import('../src/export/AnsiExporter');
        const download = vi.spyOn(AnsiExporter, 'download').mockImplementation(() => {});
        drawGesture('brush', 2, 2, 3, 2);
        drawGesture('select', 2, 2, 3, 2);
        const shortcut = (key: string) => window.dispatchEvent(new KeyboardEvent('keydown', { key, ctrlKey: true }));
        shortcut('v');
        expect(document.body.classList.contains('tool-move-active')).toBe(false);
        shortcut('c');
        document.getElementById('tool-brush')!.click();
        shortcut('v');
        expect(document.body.classList.contains('tool-move-active')).toBe(true);
        expect(document.body.classList.contains('tool-brush-active')).toBe(false);
        canvasGesture(2, 2, 6, 2);
        document.getElementById('btn-export')!.click();
        const state = download.mock.lastCall![0];
        expect(state.getCell(6, 2)).toEqual(state.layers[0].cells[2][2]);
        expect(state.getCell(2, 2)?.char).toBe('');
    });

    it('copies the original visible tiles again after moving a paste off them', async () => {
        await bootDrawApp();
        const { AnsiExporter } = await import('../src/export/AnsiExporter');
        const download = vi.spyOn(AnsiExporter, 'download').mockImplementation(() => {});
        drawGesture('brush', 2, 2, 3, 2);
        for (const col of [6, 10, 14]) {
            drawGesture('select', 2, 2, 3, 2);
            for (const key of ['c', 'v']) window.dispatchEvent(new KeyboardEvent('keydown', { key, ctrlKey: true }));
            drawGesture('move', 2, 2, col, 2);
            document.getElementById('btn-export')!.click();
            const state = download.mock.lastCall![0];
            expect(state.getCell(col, 2)).toEqual(state.layers[0].cells[2][2]);
            expect(state.getCell(col + 1, 2)).toEqual(state.layers[0].cells[2][3]);
        }
    });

    it('adds a new active layer for each keyboard paste after switching to Move', async () => {
        await bootDrawApp();
        drawGesture('brush', 0, 0);
        drawGesture('select', 0, 0, 1, 0);
        document.getElementById('tool-move')!.click();
        const shortcut = (key: string) => window.dispatchEvent(new KeyboardEvent('keydown', { key, ctrlKey: true }));
        const layers = () => document.querySelectorAll('.layer-item');
        const originalCount = layers().length;
        shortcut('c');
        shortcut('v');
        shortcut('v');
        expect(layers()).toHaveLength(originalCount + 2);
        expect(layers()[0].classList.contains('active')).toBe(true);
        document.getElementById('btn-undo')!.click();
        expect(layers()).toHaveLength(originalCount + 1);
    });

    it.each([false, true])('drags copied tiles without relocating their original room (paste first: %s)', async pasteFirst => {
        const socket = await bootWithRoom();
        const { AnsiExporter } = await import('../src/export/AnsiExporter');
        const download = vi.spyOn(AnsiExporter, 'download').mockImplementation(() => {});
        const snapshot = () => {
            document.getElementById('btn-export')!.click();
            return download.mock.lastCall![0];
        };
        drawGesture('select', 0, 1, 1, 1);
        const original = snapshot().getCell(0, 1);
        expect(original?.char).toBe('A');
        const shortcut = (key: string) => window.dispatchEvent(new KeyboardEvent('keydown', { key, ctrlKey: true }));
        shortcut('c');
        if (pasteFirst) shortcut('v');
        drawGesture('move', 0, 1, 2, 1);
        const moved = snapshot();
        expect(moved.layers).toHaveLength(2);
        expect(moved.layers[0].cells[1][0]).toEqual(original);
        expect(moved.getCell(2, 1)).toEqual(original);
        expect(moved.getCell(0, 1)?.char).toBe('');
        drawGesture('move', 2, 1, 3, 1);
        expect(snapshot().layers).toHaveLength(2);
        expect(snapshot().getCell(2, 1)?.char).toBe('');
        expect(snapshot().getCell(3, 1)).toEqual(original);
        expect(socket.sent.map(frame => JSON.parse(frame)[0])).not.toContain('map_validate_moves');
    });

    it.each(['switch', 'delete'])('moves an earlier paste after positioning six copies and a layer %s', async action => {
        await bootWithRoom();
        const { AnsiExporter } = await import('../src/export/AnsiExporter');
        const download = vi.spyOn(AnsiExporter, 'download').mockImplementation(() => {});
        const snapshot = () => {
            document.getElementById('btn-export')!.click();
            return download.mock.lastCall![0];
        };
        const shortcut = (key: string) => window.dispatchEvent(new KeyboardEvent('keydown', { key, ctrlKey: true }));
        drawGesture('select', 0, 1, 0, 2);
        shortcut('c');
        for (let col = 1; col <= 6; col++) {
            shortcut('v');
            drawGesture('move', 0, 1, col, 1);
            expect(snapshot().getCell(col, 1)?.char).toBe('A');
        }
        const source = action === 'switch' ? 1 : 5;
        if (action === 'switch') {
            document.querySelectorAll<HTMLElement>('.layer-item')[5].click();
        } else {
            vi.spyOn(window, 'confirm').mockReturnValueOnce(true);
            document.querySelector<HTMLButtonElement>('.layer-item.active .delete-btn')!.click();
        }
        drawGesture('move', source, 1, 8, 1);
        const moved = snapshot();
        expect(moved.getCell(8, 1)?.char).toBe('A');
        expect(moved.getCell(source, 1)?.char).toBe('');
        expect(moved.getCompositeCell(3, 1)?.char).toBe('A');
        document.getElementById('btn-undo')!.click();
        expect(snapshot().getCell(source, 1)?.char).toBe('A');
        document.getElementById('btn-undo')!.click();
        expect(snapshot().getCell(6, 1)?.char).toBe('A');
    });

    it('flattens the full stack from the layer panel and restores it with one undo', async () => {
        await bootDrawApp();
        const flatten = () => document.querySelector<HTMLButtonElement>('.flatten-layers-btn')!;
        const layers = () => document.querySelectorAll('.layer-item');
        expect(flatten().disabled).toBe(true);
        for (let i = 0; i < 2; i++) document.querySelector<HTMLElement>('.add-layer-btn')!.click();
        expect(flatten().disabled).toBe(false);
        flatten().click();
        expect(layers()).toHaveLength(1);
        expect(flatten().disabled).toBe(true);
        document.getElementById('btn-undo')!.click();
        expect(layers()).toHaveLength(3);
        expect(layers()[0].classList.contains('active')).toBe(true);
        document.getElementById('btn-redo')!.click();
        expect(layers()).toHaveLength(1);
    });

    it('undoes layer activation and visibility independently', async () => {
        await bootDrawApp();
        const layers = () => document.querySelectorAll<HTMLElement>('.layer-item');
        const undo = () => document.getElementById('btn-undo')!.click();
        const redo = () => document.getElementById('btn-redo')!.click();
        document.querySelector<HTMLElement>('.add-layer-btn')!.click();
        layers()[1].click();
        layers()[0].querySelector<SVGElement>('button[title="Toggle Visibility"] svg')!
            .dispatchEvent(new MouseEvent('click', { bubbles: true }));
        const opacity = () => layers()[0].querySelector<HTMLButtonElement>('button')!.style.opacity;
        expect(layers()[1].classList.contains('active')).toBe(true);
        expect(opacity()).toBe('0.4');
        undo();
        expect(opacity()).toBe('1');
        undo();
        expect(layers()[0].classList.contains('active')).toBe(true);
        redo();
        redo();
        expect(layers()[1].classList.contains('active')).toBe(true);
        expect(opacity()).toBe('0.4');
    });

    it('exports no room definitions after creating a new canvas', async () => {
        const { exportRooms } = await startNewCanvasAfterLoadingRooms();
        expect(exportRooms()).toEqual([]);
    });

    it('restores and clears room definitions with undo and redo of New Canvas', async () => {
        const { rooms, exportRooms } = await startNewCanvasAfterLoadingRooms();
        document.getElementById('btn-undo')!.click();
        expect(exportRooms()).toEqual(rooms);
        document.getElementById('btn-redo')!.click();
        expect(exportRooms()).toEqual([]);
    });

    it('preserves room edits made between undo and redo of New Canvas', async () => {
        const { exportRooms } = await startNewCanvasAfterLoadingRooms();
        document.getElementById('btn-undo')!.click();
        const name = document.querySelector<HTMLInputElement>('.room-editor-name')!;
        name.value = 'North gate';
        name.dispatchEvent(new Event('input'));
        document.querySelector<HTMLButtonElement>('.room-editor-save')!.click();
        document.getElementById('btn-redo')!.click();
        expect(exportRooms()).toEqual([]);
        document.getElementById('btn-undo')!.click();
        expect(exportRooms()?.[0].name).toContain('North gate');
    });

    it('restores the previous map origin after growing and undoing a new canvas', async () => {
        const { exportRooms, download } = await startNewCanvasAfterLoadingRooms();
        drawGesture('brush', -1, 0);
        exportRooms();
        expect(download.mock.lastCall?.[2]?.originX).toBeLessThan(0);
        document.getElementById('btn-undo')!.click();
        document.getElementById('btn-undo')!.click();
        exportRooms();
        expect(download.mock.lastCall?.[2]?.originX).toBe(0);
    });

    it('moves artwork on a former room tile without sending a room move after New', async () => {
        const socket = await bootWithRoom();
        const { AnsiExporter } = await import('../src/export/AnsiExporter');
        const download = vi.spyOn(AnsiExporter, 'download').mockImplementation(() => {});
        createCanvas();
        document.getElementById('btn-export')!.click();
        const row = download.mock.lastCall![0].height - 1;
        drawGesture('brush', 0, row);
        drawGesture('move', 0, row, 1, row);
        document.getElementById('btn-export')!.click();
        expect(download.mock.lastCall![0].getCell(1, row)?.char).toBe('█');
        expect(socket.sent.map(frame => JSON.parse(frame)[0])).not.toContain('map_validate_moves');
    });

    it.each(['same map', 'other map', 'artwork'])('saves imported ANSI from %s through the open map session', async (source) => {
        const socket = await bootWithRoom();
        const { AnsiExporter } = await import('../src/export/AnsiExporter');
        const { CanvasState } = await import('../src/state/CanvasState');
        const state = new CanvasState(2, 2);
        state.setCell(0, 1, { char: 'Q', fg: [1, 2, 3], bg: [-1, -1, -1] });
        const context = source === 'artwork' ? undefined : {
            originX: 4, originY: 2, drawOverlay: false, settings: undefined,
            map: { area: source === 'same map' ? 'T' : 'Imported', z: 0, grid: [], rooms: [], legend: [], playerSymbol: 'X' },
        };
        const file = new File([AnsiExporter.export(state, context)], 'drawing.ans');
        const input = document.querySelector<HTMLInputElement>('#ansi-upload')!;
        Object.defineProperty(input, 'files', { value: [file] });
        input.dispatchEvent(new Event('change'));
        const download = vi.spyOn(AnsiExporter, 'download').mockImplementation(() => {});
        await vi.waitFor(() => {
            document.getElementById('btn-export')!.click();
            expect(download.mock.lastCall?.[0].getCell(0, 1)?.char).toBe('Q');
        });
        expect(download.mock.lastCall?.[2]?.map).toMatchObject({ area: 'T', rooms: [{ desc: 'R' }] });
        const beforeSave = socket.sent.length;
        document.getElementById('btn-save-server')!.click();
        const save = socket.sent.slice(beforeSave).map(frame => JSON.parse(frame)).find(frame => frame[0] === 'map_edit');
        const world = source === 'same map' ? [4, 2] : [0, 0];
        expect(save?.[1][0]).toBe('K1');
        expect(save?.[1][2]).toContainEqual([...world, 'Q', [1, 2, 3], [0, 0, 0], []]);
    });

    it('loads a map file locally and exports the restored document through the toolbar', async () => {
        await bootDrawApp();
        const { AnsiExporter } = await import('../src/export/AnsiExporter');
        const { CanvasState } = await import('../src/state/CanvasState');
        const state = new CanvasState(6, 4);
        state.setServerBounds({ col: 1, row: 1, w: 3, h: 2 });
        state.addLayer();
        state.setCell(-2, 5, { char: '雪', fg: [1, 2, 3], bg: [-1, -1, -1] });
        state.layers[1].visible = false;
        state.addLayer();
        state.activeLayerIndex = 1;
        const context = {
            map: { area: 'Forest', z: -1, grid: [], playerSymbol: '@',
                rooms: [{ x: -2, y: 8, name: '泉', desc: 'long description '.repeat(200),
                    exits: [{ name: 'stairs', aliases: ['up'], coord: ['Tower', 4, 5, 2] as [string, number, number, number] }] }],
                legend: [{ symbol: '~', desc: 'water', coord: null, show: true }] },
            originX: -3, originY: 6, drawOverlay: true, settings: undefined,
        };
        const file = new File([AnsiExporter.export(state, context)], 'forest.ans');
        const input = document.querySelector<HTMLInputElement>('#ansi-upload')!;
        Object.defineProperty(input, 'files', { value: [file] });
        input.dispatchEvent(new Event('change'));
        await vi.waitFor(() => expect(document.querySelector('#toggle-overlay')?.getAttribute('aria-pressed')).toBe('true'));
        const download = vi.spyOn(AnsiExporter, 'download').mockImplementation(() => {});
        document.getElementById('btn-export')!.click();
        const [restored, , saved] = download.mock.calls[0];
        expect(saved).toMatchObject({ ...context, settings: expect.any(Object) });
        expect(restored.layers).toEqual(state.layers);
        expect(restored.activeLayerIndex).toBe(1);
        expect(restored.serverBounds).toEqual(state.serverBounds);
    });

    it('keeps the visible grid coordinates when zoom changes cell dimensions', async () => {
        await bootDrawApp();
        const scroller = document.getElementById('canvas-container')!;
        const x = scroller.scrollLeft / parseFloat(scroller.style.getPropertyValue('--cell-w'));
        const y = scroller.scrollTop / parseFloat(scroller.style.getPropertyValue('--cell-h'));
        const before = scroller.scrollLeft;
        document.getElementById('btn-zoom-in')!.click();
        await vi.waitFor(() => expect(scroller.scrollLeft).not.toBe(before));
        expect(scroller.scrollLeft / parseFloat(scroller.style.getPropertyValue('--cell-w'))).toBeCloseTo(x);
        expect(scroller.scrollTop / parseFloat(scroller.style.getPropertyValue('--cell-h'))).toBeCloseTo(y);
    });

    it('grows the view past storage and scrolls the grid into view', async () => {
        await bootDrawApp();
        const canvas = document.getElementById('main-canvas') as HTMLCanvasElement;
        const scroller = document.getElementById('canvas-container') as HTMLElement;
        // No grant: 24x24 boot state, fallback 11x22 metrics, 128 inset.
        // View covers inset + storage + margin.
        expect(canvas.width).toBe((128 + 24 + 32) * 11);
        expect(canvas.height).toBe((128 + 24 + 32) * 22);
        // Scrolled so the state origin shows with a 3-cell margin.
        expect(scroller.scrollLeft).toBe(128 * 11 - 3 * 11);
        expect(scroller.scrollTop).toBe(128 * 22 - 3 * 22);
    });

    it('wires Toggle Overlay to actual brush strokes on the canvas', async () => {
        await bootDrawApp();
        const { BrushTool } = await import('../src/tools/BrushTool');
        const brushDown = vi.spyOn(BrushTool.prototype, 'onMouseDown');
        const canvas = document.getElementById('main-canvas') as HTMLCanvasElement;
        vi.spyOn(canvas, 'getBoundingClientRect').mockReturnValue({
            left: 0, top: 0, right: canvas.width, bottom: canvas.height,
            width: canvas.width, height: canvas.height, x: 0, y: 0, toJSON: () => ({}),
        } as DOMRect);
        const toggle = document.getElementById('toggle-overlay') as HTMLButtonElement;
        const clickTile = (col: number) => {
            const coords = { button: 0, clientX: (128 + col) * 11 + 2, clientY: 128 * 22 + 2 };
            canvas.dispatchEvent(new MouseEvent('mousedown', coords));
            window.dispatchEvent(new MouseEvent('mouseup', coords));
        };

        toggle.click();
        expect(toggle.getAttribute('aria-pressed')).toBe('true');
        clickTile(1);
        const [context, point] = brushDown.mock.calls[0];
        expect(context.state.getCell(point.x, point.y)).toMatchObject({ char: '', overlay: { char: '█' } });

        toggle.click();
        expect(toggle.getAttribute('aria-pressed')).toBe('false');
        clickTile(2);
        const [, normalPoint] = brushDown.mock.calls[1];
        expect(context.state.getCell(normalPoint.x, normalPoint.y)).toMatchObject({ char: '█' });
        expect(context.state.getCell(normalPoint.x, normalPoint.y)?.overlay).toBeUndefined();
    });

    it('fills both colors of selected tiles in one click and preserves their glyphs', async () => {
        await bootDrawApp();
        const { AnsiExporter } = await import('../src/export/AnsiExporter');
        const download = vi.spyOn(AnsiExporter, 'download').mockImplementation(() => {});
        drawGesture('brush', 1, 1, 3, 1);
        const otherGlyph = Array.from(document.querySelectorAll<HTMLElement>('.char-cell'))
            .find(cell => cell.textContent === '▓')!;
        otherGlyph.click();
        document.getElementById('toggle-overlay')!.click();
        drawGesture('brush', 2, 1);
        drawGesture('select', 1, 1, 2, 1);

        for (const [channel, color] of [['fg', '#123456'], ['bg', '#654321']]) {
            const input = document.querySelector<HTMLInputElement>(`#${channel}-picker-container .ci-hex`)!;
            input.value = color;
            input.dispatchEvent(new Event('change'));
        }
        document.getElementById('tool-fill')!.click();
        const mode = document.querySelector<HTMLSelectElement>('#fill-mode-select')!;
        const modes = Array.from(mode.options, option => option.text);
        expect(modes.slice(modes.indexOf('Foreground'), modes.indexOf('Foreground') + 3))
            .toEqual(['Foreground', 'Background', 'Both']);
        mode.value = 'both';
        mode.dispatchEvent(new Event('change'));
        drawGesture('fill', 1, 1);

        document.getElementById('btn-export')!.click();
        const edited = download.mock.lastCall![0];
        const recolored = { char: '█', fg: [18, 52, 86], bg: [101, 67, 33] };
        expect(edited.getCell(1, 1)).toEqual(recolored);
        expect(edited.getCell(2, 1)).toEqual({ ...recolored, overlay: { char: '▓', fg: [204, 204, 204] } });
        expect(edited.getCell(3, 1)).toMatchObject({ char: '█', fg: [204, 204, 204], bg: [0, 0, 0] });
    });

    it('a rect dragged past storage grows it and mirrors the expanded grid', async () => {        await bootDrawApp();
        // Live module copies (post-resetModules): spies must target these,
        // not the statically-imported ones.
        const { GridRenderer } = await import('../src/canvas/GridRenderer');
        const { RectangleTool } = await import('../src/tools/RectangleTool');
        const canvas = document.getElementById('main-canvas') as HTMLCanvasElement;
        // Layout stub: the element the boot sized (184 cells of 11x22).
        vi.spyOn(canvas, 'getBoundingClientRect').mockReturnValue({
            left: 0, top: 0, right: 2024, bottom: 4048, width: 2024, height: 4048,
            x: 0, y: 0, toJSON: () => ({}),
        } as unknown as DOMRect);
        const mirrorSpy = vi.spyOn(GridRenderer.prototype, 'setServerBounds');
        const rectUpSpy = vi.spyOn(RectangleTool.prototype, 'onMouseUp');
        const widthBefore = canvas.width;

        // Switch to the rect tool through the real toolbar button.
        document.getElementById('tool-rect')!.dispatchEvent(
            new MouseEvent('click', { bubbles: true }));

        // Drag from state (5,5) to state (40,40): past the 24x24 storage.
        // Element px = (128 + state) * cell + 2.
        const px = (s: number) => (128 + s) * 11 + 2;
        const py = (s: number) => (128 + s) * 22 + 2;
        canvas.dispatchEvent(new MouseEvent('mousedown', {
            button: 0, clientX: px(5), clientY: py(5),
        }));
        window.dispatchEvent(new MouseEvent('mousemove', {
            clientX: px(40), clientY: py(40),
        }));
        window.dispatchEvent(new MouseEvent('mouseup', {
            button: 0, clientX: px(40), clientY: py(40),
        }));

        // The gesture reached the rect tool (not the default brush).
        expect(rectUpSpy).toHaveBeenCalledTimes(1);
        // Storage grew right/bottom past col/row 40.
        expect(canvas.width).toBeGreaterThan(widthBefore);
        // The expanded violet grid was mirrored into the renderer.
        expect(mirrorSpy).toHaveBeenCalled();
        const lastRect = mirrorSpy.mock.calls[mirrorSpy.mock.calls.length - 1][0] as {
            col: number; row: number; w: number; h: number;
        };
        expect(lastRect.col).toBeLessThanOrEqual(0);
        expect(lastRect.row).toBeLessThanOrEqual(0);
        expect(lastRect.col + lastRect.w).toBeGreaterThan(40);
        expect(lastRect.row + lastRect.h).toBeGreaterThan(40);
    });

    it.each([
        ['moves_ok', [1, 2]],
        ['moves_denied', [2, 1]],
    ] as const)('keeps adjacent room coordinates aligned after %s', async (reply, expected) => {
        const socket = await bootWithRoom([], [0, 1].map(x => ({ x, y: 0, desc: String(x), exits: [] })));
        const { AnsiExporter } = await import('../src/export/AnsiExporter');
        const download = vi.spyOn(AnsiExporter, 'download').mockImplementation(() => {});
        drawGesture('select', 0, 1, 1, 1);
        drawGesture('move', 0, 1, reply === 'moves_ok' ? 1 : 2, 1);
        expect(JSON.parse(socket.sent[1])[1][2]).toHaveLength(2);
        socket.receive(JSON.stringify([reply, [1, 'K2', [1]], {}]));
        document.getElementById('btn-export')!.click();
        expect(download.mock.lastCall?.[2]?.map?.rooms.map(room => room.x)).toEqual(expected);
    });

    it('a denied room move restores its squares and keeps later strokes', async () => {
        const socket = await bootWithRoom();

        const { CanvasState } = await import('../src/state/CanvasState');
        const applySpy = vi.spyOn(CanvasState.prototype, 'applyBatch');
        const setSpy = vi.spyOn(CanvasState.prototype, 'setCell');
        const canvas = document.getElementById('main-canvas') as HTMLCanvasElement;
        // Loaded 2x2 storage at the 128 inset, 11x22 fallback metrics.
        vi.spyOn(canvas, 'getBoundingClientRect').mockReturnValue({
            left: 0, top: 0, right: 1782, bottom: 4048, width: 1782, height: 4048,
            x: 0, y: 0, toJSON: () => ({}),
        } as unknown as DOMRect);
        // Element px for state (col,row): (128+col)*11+2, (128+row)*22+2.
        const px = (c: number) => (128 + c) * 11 + 2;
        const py = (r: number) => (128 + r) * 22 + 2;

        // Drag the room glyph from state (0,1) to (2,1) with the move tool.
        document.getElementById('tool-move')!.dispatchEvent(
            new MouseEvent('click', { bubbles: true }));
        canvas.dispatchEvent(new MouseEvent('mousedown', { button: 0, clientX: px(0), clientY: py(1) }));
        window.dispatchEvent(new MouseEvent('mousemove', { clientX: px(2), clientY: py(1) }));
        window.dispatchEvent(new MouseEvent('mouseup', { button: 0, clientX: px(2), clientY: py(1) }));
        expect(socket.sent.some((s) => s.includes('"map_validate_moves"'))).toBe(true);

        // A later brush stroke elsewhere, before the deny lands.
        document.getElementById('tool-brush')!.dispatchEvent(
            new MouseEvent('click', { bubbles: true }));
        canvas.dispatchEvent(new MouseEvent('mousedown', { button: 0, clientX: px(0), clientY: py(0) }));
        window.dispatchEvent(new MouseEvent('mouseup', { button: 0, clientX: px(0), clientY: py(0) }));

        // Server denies the move.
        socket.receive('["moves_denied",[1,"K2",[0]],{}]');

        // The restore batch ran last: denied squares repainted, the later
        // stroke's square untouched by it.
        const lastBatch = applySpy.mock.calls[applySpy.mock.calls.length - 1][0] as Array<{
            col: number; row: number; cell: { char: string };
        }>;
        const at = (c: number, r: number) =>
            lastBatch.filter((u) => u.col === c && u.row === r).map((u) => u.cell.char);
        expect(at(0, 1)).toEqual(['A']);
        expect(at(2, 1)).toEqual(['']);
        expect(at(0, 0)).toEqual([]);
        // ...while the brush stroke itself was painted beforehand
        // (single clicks go through setCell, not applyBatch).
        expect(setSpy).toHaveBeenCalledWith(0, 0, expect.objectContaining({ char: '█' }));
        // Dialog surfaced without asserting a cause.
        const msg = document.getElementById('move-denied-modal-message')!.textContent ?? '';
        expect(msg).toContain('rejected');
        expect(msg).not.toContain('occupied');
    });
});
