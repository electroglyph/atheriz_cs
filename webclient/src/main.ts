import { measureCellMetrics, CellMetrics } from './utils/fontMetrics';
import { scrollerGridTile } from './utils/scrollerGrid';
import { CanvasState } from './state/CanvasState';
import { UndoStack } from './state/UndoStack';
import { GridRenderer, STATE_ORIGIN_MARGIN, planContentScroll } from './canvas/GridRenderer';
import { beginNewCanvas } from './canvas/newCanvas';
import { CanvasController } from './canvas/CanvasController';
import { ToolManager } from './tools/ToolManager';
import { AppState, Color } from './types';
import { RectangleTool } from './tools/RectangleTool';
import { OvalTool } from './tools/OvalTool';
import { LineTool } from './tools/LineTool';
import { TextTool } from './tools/TextTool';
import { TypeTool } from './tools/TypeTool';
import { ToolContext, Tool } from './tools/Tool';
import { GradientTool } from './tools/GradientTool';
import { FillTool } from './tools/FillTool';
import { SelectionTool } from './tools/SelectionTool';
import { EyedropperTool } from './tools/EyedropperTool';
import { MoveTool } from './tools/MoveTool';
import { MessageDialog } from './ui/MessageDialog';
import { ConfirmDialog } from './ui/ConfirmDialog';
import { RotateTool } from './tools/RotateTool';

import { CharPalette } from './ui/CharPalette';
import { ColorPicker } from './ui/ColorPicker';
import { ColorPickerModal } from './ui/ColorPickerModal';
import { cssColor } from './utils/colors';
import { Toolbar } from './ui/Toolbar';
import { SidebarResizer } from './ui/SidebarResizer';
import { NewCanvasDialog } from './ui/NewCanvasDialog';
import { ImageImportDialog } from './ui/ImageImportDialog';
import { TextToolDialog } from './ui/TextToolDialog';
import { ColorAdjustDialog } from './ui/ColorAdjustDialog';
import { applyColorAdjustments, ColorAdjustOptions } from './utils/colors';
import { convertImageToAnsi } from './utils/imageLoader';
import { parseAnsiToCells, parseAnsiToState, detectAnsiDimensions } from './utils/ansiParser';
import { readDocument, documentPicture } from './export/ansiDocument';
import { AnsiExporter } from './export/AnsiExporter';
import { CharMapDialog } from './ui/CharMapDialog';
import { LayerManager } from './ui/LayerManager';
import { RoomEditor } from './ui/RoomEditor';
import { PreviewWindow } from './ui/PreviewWindow';
import { GradientPicker } from './ui/GradientPicker';
import { readDrawGrant, clearDrawGrant } from './webclient/launch';
import { loadMapPayload, MapEditSession, MapEditConnectionStatus, MapEditPayload, MapEditOrigin, MapLegendEntry, MapRoom, MapExitEdit, RoomMove, logRoomData } from './mapedit';
import { buildEditorSettings } from './editorSettings';
import {
    planCreateRooms,
    shouldShowCreateRooms,
    splitCreateTargets,
    removeRoomsByCoords,
    buildCreateResend,
    buildDeleteEntries,
    computeStrippedSurvivors,
    buildDeleteUndoResend,
    buildRoomCellKeys,
    applyAcceptedMoves,
    revertAcceptedMoves,
    restoreDeniedSquares,
    formatMovesDeniedMessage,
    fillCreatedDefaults,
    findRoomIndex,
    cloneRoom,
    CreateJournalEntry,
    DeleteJournalEntry,
    DeleteRoomEntry,
    CreateRoomsPlan,
} from './createRooms';
import { applyEditorSettings } from './applyEditorSettings';
import { toCssFontFamily } from './utils/cssFont';
import { LegendEditorDialog } from './ui/LegendEditorDialog';
import { originDeltaForGrowth } from './canvas/ensureCapacity';

document.fonts.ready.then(() => {
    void initApp();
});

async function initApp() {
    const canvasEl = document.getElementById('main-canvas') as HTMLCanvasElement;
    if (!canvasEl) throw new Error("Canvas missing");

    const appState: AppState = {
        activeToolId: 'brush',
        rectMode: 'light',
        ovalMode: 'light',
        lineMode: 'light',
        gradientTarget: 'foreground',
        typeStyle: 'regular',
        selectedChar: '█',
        fgColor: [204, 204, 204],
        bgColor: [0, 0, 0],
        fontFamily: 'KreativeSquare',
        gradientStops: [[0, 0, 0] as Color, [255, 255, 255] as Color],
        selectMode: 'rectangle',
        rotateMode: 'cw90',
        fillMode: 'brush',
        lineDiagonal: false,
        eyedropperTarget: 'fg-fg'
    };

    const selectionTool: SelectionTool = new SelectionTool(() => undoStack.pushSelection());
    const undoStack = new UndoStack(selectionTool);

    let canvasState = new CanvasState(24, 24);

    const connectionStatusLine = document.getElementById('map-connection-status');
    function showConnectionStatus(status: MapEditConnectionStatus, message: string): void {
        if (!connectionStatusLine) return;
        connectionStatusLine.dataset.connectionStatus = status;
        connectionStatusLine.textContent = message;
    }

    const grant = readDrawGrant();
    let localMap = false;
    let mapEditSession: MapEditSession | null = null;
    let mapEditOrigin: MapEditOrigin | null = null;
    let mapPayload: MapEditPayload | null = null;
    let roomCellSet: Set<string> | null = null;
    let legendEntries: MapLegendEntry[] = [];
    let playerSymbol: string = 'X';
    if (grant) {
        const payload = grant.payload as MapEditPayload;
        mapPayload = payload;
        try {
            mapEditOrigin = loadMapPayload(canvasState, payload);
        } catch (error) {
            if (!(error instanceof RangeError)) throw error;
            alert(error.message);
            return;
        }
        mapEditSession = new MapEditSession(grant.key, canvasState, mapEditOrigin);
        const messages = {
            connecting: 'Connecting to server…',
            connected: '',
            reconnecting: 'Server connection lost. Reconnecting…',
            disconnected: 'Server disconnected. Export ANSI to keep a local copy.',
        };
        mapEditSession.onConnectionStatus((status) => showConnectionStatus(status, messages[status]));
        roomCellSet = new Set(mapEditOrigin.roomCells);
        legendEntries = (payload.legend ?? []).map((e) => ({ ...e }));
        if (payload.playerSymbol) playerSymbol = payload.playerSymbol;
        clearDrawGrant();
    }

    undoStack.setCurrentState(canvasState);

    let currentFontSize = 18;
    if (document.fonts) {
        const family = toCssFontFamily(appState.fontFamily);
        try { await document.fonts.load(`${currentFontSize}px ${family}`, ''); } catch {}
        try { await document.fonts.load(`${currentFontSize}px ${family}`, 'M'); } catch {}
        try { await document.fonts.ready; } catch {}
    }
    let metrics = measureCellMetrics(appState.fontFamily, currentFontSize);
    const renderer = new GridRenderer(canvasEl, canvasState, metrics);
    const cursorCanvas = document.createElement("canvas");
    cursorCanvas.id = "cursor-canvas";
    cursorCanvas.setAttribute("aria-hidden", "true");
    renderer.setCursorCanvas(cursorCanvas);
    canvasEl.after(cursorCanvas);

    // Keep the scroller's fallback grid aligned with the canvas cells.
    // The tile is hard-edged SVG baked at the live cell size (never a
    // gradient: resampled gradient stops render soft and read lighter
    // than the canvas strokes). See scrollerGridTile.
    const canvasScroller = canvasEl.parentElement;
    const syncScrollerGrid = (m: CellMetrics): void => {
        canvasScroller?.style.setProperty('--cell-w', `${m.width}px`);
        canvasScroller?.style.setProperty('--cell-h', `${m.height}px`);
        canvasScroller?.style.setProperty('background-image', scrollerGridTile(m.width, m.height));
        canvasScroller?.style.setProperty('background-size', `${m.width}px ${m.height}px`);
    };
    syncScrollerGrid(metrics);

    // One drawable surface: the canvas element covers the whole scroller
    // viewport with storage at a fixed inset, so every visible grid
    // square takes paint (margin clicks land outside storage and the
    // tools grow into them). The view only grows — never shrinks — so
    // scroll position is never disturbed.
    renderer.setViewOrigin(STATE_ORIGIN_MARGIN, STATE_ORIGIN_MARGIN);
    const fitCanvasToViewport = (): void => {
        if (!canvasScroller) return;
        renderer.ensureViewForViewport(
            canvasScroller.scrollLeft,
            canvasScroller.scrollTop,
            canvasScroller.clientWidth,
            canvasScroller.clientHeight);
    };
    fitCanvasToViewport();
    canvasScroller?.addEventListener('scroll', fitCanvasToViewport);
    window.addEventListener('resize', fitCanvasToViewport);
    // loadMapPayload sets bounds on the state before the renderer exists:
    // mirror them or the violet outline keeps the stale boot-time copy
    // until the first growth/text/undo refreshes it.
    renderer.setServerBounds(canvasState.serverBounds);
    // The map sits at the view inset, far from the scroller origin: put
    // it on screen or the editor opens on empty margin grid.
    const scrollContentIntoView = (): void => {
        if (!canvasScroller) return;
        const b = canvasState.serverBounds;
        const origin = renderer.getViewOrigin();
        const pos = planContentScroll({
            offsetCol: origin.offsetCol,
            offsetRow: origin.offsetRow,
            rectCol: b.col,
            rectRow: b.row,
            cellW: metrics.width,
            cellH: metrics.height,
        });
        canvasScroller.scrollLeft = pos.scrollLeft;
        canvasScroller.scrollTop = pos.scrollTop;
    };
    scrollContentIntoView();

    if (mapEditOrigin) {
        renderer.setRoomCells(roomCellSet ?? mapEditOrigin.roomCells);
    }
    if (mapPayload) {
        logRoomData(mapPayload);
    }

    const context: ToolContext = {
        state: canvasState,
        undoStack,
        renderer,
        appState,
        modifiers: { shiftKey: false, altKey: false, ctrlKey: false }
    };

    // In-flight move validations (FIFO: the server answers validations in
    // order). Each entry carries the sent client moves plus a pre-move
    // canvas snapshot, so a deny restores just the denied squares instead
    // of reverting the whole canvas and the strokes painted after it.
    const pendingMoveSnapshots: { moved: Map<RoomMove, MapRoom>; snapshot: CanvasState; originX: number; originY: number }[] = [];

    // A canvas move relocates the room itself, so the list entry and the
    // overlay key have to move in this handler, not when the answer comes
    // back. Moving only the overlay left the two on different squares if a
    // validation never landed (denied batch, dropped connection, session
    // reset): the list still named the old square, so a later delete
    // removed the wrong entry and the rebuild painted the highlight back
    // on a square with no room. The deny below walks the list back; the
    // accept is then a no-op.
    context.onCellsMoved = (moves) => {
        if (!mapEditSession || !mapEditOrigin) return;
        const roomCoords = new Set(rooms.map(room => `${room.x},${room.y}`));
        const worldMoves = moves.map(move => {
            const from = canvasToWorld(move.fromCol, move.fromRow);
            const to = canvasToWorld(move.toCol, move.toRow);
            return { fromX: from.x, fromY: from.y, toX: to.x, toY: to.y };
        }).filter(move => roomCoords.has(`${move.fromX},${move.fromY}`));
        if (worldMoves.length === 0) return;
        // The move tool reports before painting, so a denial can restore the source tiles.
        const snapshot = canvasState.clone();
        const bySource = new Map(rooms.map(room => [`${room.x},${room.y}`, room]));
        const moved = new Map(worldMoves.map(m => [m, bySource.get(`${m.fromX},${m.fromY}`)!]));
        pendingMoveSnapshots.push({ moved, snapshot, originX: mapEditOrigin.originX, originY: mapEditOrigin.originY });
        applyAcceptedMoves(rooms, worldMoves);
        syncRoomCells();
        roomEditor.setRooms(rooms);
        refreshRoomPanel();
        mapEditSession.validateRoomMoves(worldMoves);
    };

    // Viewport growth keeps content anchored, so every viewport-frame
    // record has to follow the shift: the world origin moves the opposite
    // way (left/top inserts push content down-right), the diff rect is the
    // grown state's bounds, the room overlay rebuilds against the rebased
    // origin, and the selection outline translates with the content.
    // Previews are dropped — they were computed in the old frame.
    context.onViewportShifted = (growth, keepViewPosition) => {
        const { dx, dy } = originDeltaForGrowth(growth);
        if (mapEditOrigin) {
            mapEditOrigin.originX += dx;
            mapEditOrigin.originY += dy;
            mapEditOrigin.serverBounds = { ...canvasState.serverBounds };
        }
        mapEditSession?.rebaseOrigin(dx, dy);
        mapEditSession?.setServerBounds(canvasState.serverBounds);
        renderer.setServerBounds(canvasState.serverBounds);
        syncRoomCells();
        // Keep a move's dropped cells under the pointer after left/top inserts.
        if (keepViewPosition && canvasScroller && (growth.addedLeft || growth.addedTop)) {
            const left = canvasScroller.scrollLeft + growth.addedLeft * metrics.width;
            const top = canvasScroller.scrollTop + growth.addedTop * metrics.height;
            renderer.ensureViewForViewport(left, top, canvasScroller.clientWidth, canvasScroller.clientHeight);
            canvasScroller.scrollLeft = left;
            canvasScroller.scrollTop = top;
        }
        // Storage grew toward the view edge: re-cover it and the viewport.
        fitCanvasToViewport();
        if (growth.addedLeft !== 0 || growth.addedTop !== 0) {
            const shifted = new Set<string>();
            for (const key of selectionTool.getSelectedCells()) {
                const [c, r] = key.split(',').map(Number);
                if (!Number.isInteger(c) || !Number.isInteger(r)) continue;
                shifted.add(`${c + growth.addedLeft},${r + growth.addedTop}`);
            }
            selectionTool.setSelection(shifted);
        }
        renderer.clearPreview();
        if (growth.capped) {
            // No toast element exists; a sticky error dialog would be
            // disproportionate for a routine cap, so this stays a warning.
            console.warn(
                `Viewport capped at ${CanvasState.MAX_DIMENSION}: cells past the limit were dropped.`);
        }
    };


    // The dialog never holds a canvas reference: it reads the live state
    // through the getter on every open/confirm, so New/undo/load swaps
    // cannot leave it pointing at a discarded map.
    const textToolDialog = new TextToolDialog(appState, () => canvasState, (newState) => {
        canvasState = newState;
        context.state = canvasState;
        undoStack.setCurrentState(canvasState);
        renderer.updateState(canvasState);
        // The dialog swaps in a fresh canvas: keep the mapedit session on
        // the live object or save would diff a discarded one.
        mapEditSession?.rebindCanvas(canvasState, { keepBaseline: true });
        clearRoomEditHistory();
    }, () => metrics, undoStack, (g) => context.onViewportShifted?.(g));

    const toolManager = new ToolManager(context);
    toolManager.addTool('rect', new RectangleTool());
    toolManager.addTool('oval', new OvalTool());
    const lineTool = new LineTool();
    toolManager.addTool('line', lineTool);
    const finishLine = () => lineTool.destroy(context);
    // A new drawing style starts a fresh gesture; earlier segments keep their ink.
    document.getElementById('line-mode-select')?.addEventListener('change', finishLine);
    document.getElementById('line-diagonal-checkbox')?.addEventListener('change', finishLine);
    document.getElementById('drawing-tools')?.addEventListener('click', event => {
        const button = event.target instanceof Element ? event.target.closest('button') : null;
        if (button && button.id !== 'tool-line') finishLine();
    });
    toolManager.addTool('type', new TypeTool());
    toolManager.addTool('text', new TextTool(() => textToolDialog.open()));
    toolManager.addTool('gradient', new GradientTool());
    toolManager.addTool('fill', new FillTool());
    toolManager.addTool('eyedropper', new EyedropperTool());
    toolManager.addTool('select', selectionTool);
    context.selectionSync = selectionTool;
    toolManager.addTool('move', new MoveTool());
    const rotateTool = new RotateTool();
    toolManager.addTool('rotate', rotateTool);
    // Link-target picking for room exits: a click resolves to a room
    // through pickLinkTarget (no-op unless a pick is in progress).
    const linkPickTool: Tool = {
        onMouseDown: (_ctx, cell) => pickLinkTarget(cell),
        onDrag: () => {},
        onMouseUp: () => {},
        onHover: () => {},
        onMouseLeave: () => {},
    };
    toolManager.addTool('linkpick', linkPickTool);

    const controller = new CanvasController(canvasEl, metrics, toolManager);
    controller.setStateOffset(STATE_ORIGIN_MARGIN, STATE_ORIGIN_MARGIN);
    if (document.fonts && !document.fonts.check(`${currentFontSize}px ${toCssFontFamily(appState.fontFamily)}`)) {
        void document.fonts.ready.then(() => {
            resizeFontGrid(appState.fontFamily);
        });
    }

    canvasEl.addEventListener('mousedown', (e) => {
        if (e.button === 2) {
            selectionTool.deselect(context);
            endLinkPick();
        }
    });

    let charMapDialog: CharMapDialog;

    const glyphPreview = document.getElementById('glyph-preview');
    function updatePaintPreview(): void {
        if (!glyphPreview) return;
        glyphPreview.textContent = appState.selectedChar;
        glyphPreview.style.color = cssColor(appState.fgColor);
        glyphPreview.style.backgroundColor = cssColor(appState.bgColor);
    }

    function paintChanged(): void {
        updatePaintPreview();
        if (appState.activeToolId === 'erase') {
            appState.activeToolId = 'brush';
            toolbarInst.refreshToolDisplay();
        }
    }

    const charPalette = new CharPalette('char-palette', appState, paintChanged, () => {
        charMapDialog.open(appState.fontFamily);
    });
    charMapDialog = new CharMapDialog((chars: string[]) => charPalette.addCustomChars(chars));

    const fgPicker = new ColorPicker('fg-picker-container', true, appState, paintChanged);
    const bgPicker = new ColorPicker('bg-picker-container', false, appState, paintChanged);
    const gradientPicker = new GradientPicker('gradient-picker-container', appState);

    const layerManager = new LayerManager('layer-manager-container', canvasState, undoStack, () => selectionTool.clearSelection(context));

    // Authoritative room list for the panel (panel holds its own copy for
    // typing; every committed exit edit adopts into this list first).
    let rooms: MapRoom[] = (mapEditOrigin?.rooms ?? mapPayload?.rooms ?? []).map((r) => ({
        ...r,
        exits: r.exits.map((e) => ({ ...e, aliases: [...e.aliases], coord: [...e.coord] as [string, number, number, number] })),
    }));

    interface ExitJournalEntry {
        undoId: number;
        index: number;
        before: MapExitEdit[];
        after: MapExitEdit[];
    }
    // Ctrl+Z journals for exit edits: each applied op pushes an identical
    // canvas clone as its checkpoint plus an undo entry.
    // The onStateRestore hook below replays the inverse/forward list, so
    // exit edits interleave with paint strokes in one undo history.
    const exitUndo: ExitJournalEntry[] = [];
    const exitRedo: ExitJournalEntry[] = [];
    // Every setExits send waits on an ack/deny matched by room coords.
    const unackedExits: { x: number; y: number; index: number; before: MapExitEdit[] }[] = [];
    // Create-rooms undo rides a parallel journal: the undo stack holds
    // canvas clones only, so each applied plan pushes a room entry plus an
    // unacked-create record that a deny rolls back. Undoing a create sends
    // the rooms back for genuine server-side deletion (tracked below so a
    // deny re-appends the journaled copies).
    const createUndo: CreateJournalEntry[] = [];
    const createRedo: CreateJournalEntry[] = [];
    const unackedCreates: { coords: { x: number; y: number }[]; affected: { x: number; y: number; before: MapExitEdit[] }[] }[] = [];
    const unackedDeletes: { coords: { x: number; y: number }[]; affected: { x: number; y: number; before: MapExitEdit[] }[]; removed: MapRoom[] }[] = [];
    // Direct deletes ride their own journal so Ctrl+Z restores the batch:
    // each entry carries the removed copies plus the stripped survivors'
    // before/after pairs (matched by coords at replay, like creates).
    const deleteUndo: DeleteJournalEntry[] = [];
    const deleteRedo: DeleteJournalEntry[] = [];
    interface NewCanvasRooms {
        undoId: number;
        rooms: MapRoom[];
        panelRooms: MapRoom[];
        originX: number;
        originY: number;
    }
    const newCanvasUndo: NewCanvasRooms[] = [];
    const newCanvasRedo: NewCanvasRooms[] = [];
    undoStack.onPush((evictedId) => {
        exitRedo.length = 0;
        createRedo.length = 0;
        deleteRedo.length = 0;
        newCanvasRedo.length = 0;
        for (const journal of [exitUndo, createUndo, deleteUndo, newCanvasUndo])
            if (journal[0]?.undoId === evictedId) journal.shift();
    });

    const cloneExits = (exits: MapExitEdit[]): MapExitEdit[] =>
        exits.map((e) => ({ ...e, aliases: [...e.aliases], coord: [...e.coord] as [string, number, number, number] }));

    function clearRoomEditHistory(): void {
        exitUndo.length = 0;
        exitRedo.length = 0;
        unackedExits.length = 0;
        createUndo.length = 0;
        createRedo.length = 0;
        unackedCreates.length = 0;
        unackedDeletes.length = 0;
        deleteUndo.length = 0;
        deleteRedo.length = 0;
    }

    function canvasToWorld(col: number, row: number): { x: number; y: number } {
        const originX = mapEditOrigin?.originX ?? 0;
        const originY = mapEditOrigin?.originY ?? 0;
        return { x: col + originX, y: canvasState.height - 1 - row + originY };
    }

    function refreshRoomPanel(): void {
        if (!mapEditOrigin) return;
        const matched: MapRoom[] = [];
        for (const key of selectionTool.getSelectedCells()) {
            const [col, row] = key.split(',').map(Number);
            if (!Number.isInteger(col) || !Number.isInteger(row)) continue;
            const world = canvasToWorld(col, row);
            const room = rooms.find((r) => r.x === world.x && r.y === world.y);
            if (room && !matched.includes(room)) matched.push(room);
        }
        if (matched.length === 1) roomEditor.selectRoom(matched[0].x, matched[0].y);
        else roomEditor.showNotice();
    }

    function adoptExits(index: number, exits: MapExitEdit[]): void {
        const room = rooms[index];
        if (!room) return;
        room.exits = cloneExits(exits);
        roomEditor.setRooms(rooms);
    }

    function sendExits(roomX: number, roomY: number, index: number, before: MapExitEdit[], after: MapExitEdit[]): void {
        if (!mapEditSession) return;
        unackedExits.push({ x: roomX, y: roomY, index, before: cloneExits(before) });
        mapEditSession.setExits(roomX, roomY, cloneExits(after));
    }

    function requireSession(allowLocal = true): boolean {
        if (mapEditSession || (allowLocal && localMap)) return true;
        showConnectionStatus('disconnected', 'No server session is open for this map.');
        return false;
    }

    // Full-list exit save with an undo checkpoint (rename/coord/pick/delete
    // all funnel here; reciprocal deletes call once per room).
    function applyExitsAtIndex(index: number, after: MapExitEdit[]): void {
        const room = rooms[index];
        if (!room || !requireSession()) return;
        const before = cloneExits(room.exits);
        const undoId = undoStack.push(canvasState);
        exitUndo.push({ undoId, index, before, after: cloneExits(after) });
        exitRedo.length = 0;
        adoptExits(index, after);
        sendExits(room.x, room.y, index, before, after);
        roomEditor.setStatus('');
        refreshRoomPanel();
    }

    function dropUnackedExits(x: number, y: number): void {
        const at = unackedExits.findIndex((u) => u.x === x && u.y === y);
        if (at >= 0) unackedExits.splice(at, 1);
    }

    const btnCreateRooms = document.getElementById('btn-create-rooms');
    // The button only makes sense with a live edit session and an
    // all-fresh selection: any selected pre-existing room hides it.
    function updateCreateRoomsButton(): void {
        if (!btnCreateRooms) return;
        const show = shouldShowCreateRooms(
            mapEditSession !== null,
            selectionTool.getSelectedCells().size,
            selectedRoomCoords().length,
        );
        btnCreateRooms.style.display = show ? '' : 'none';
    }

    const btnDeleteRooms = document.getElementById('btn-delete-rooms');
    // Selected cells that are known rooms (world coords resolve into the
    // room list), deduped. Drives both the button visibility and the click.
    function selectedRoomCoords(): { x: number; y: number }[] {
        const found: { x: number; y: number }[] = [];
        if (!mapEditOrigin) return found;
        for (const cellKey of selectionTool.getSelectedCells()) {
            const [col, row] = cellKey.split(',').map(Number);
            if (!Number.isInteger(col) || !Number.isInteger(row)) continue;
            const world = canvasToWorld(col, row);
            if (findRoomIndex(rooms, world.x, world.y) < 0) continue;
            if (found.every((c) => c.x !== world.x || c.y !== world.y)) found.push(world);
        }
        return found;
    }
    // Deleting only makes sense with a live edit session and at least one
    // selected room; empties in the selection are ignored, not deleted.
    function updateDeleteRoomsButton(): void {
        if (!btnDeleteRooms) return;
        btnDeleteRooms.style.display = (mapEditSession && selectedRoomCoords().length > 0) ? '' : 'none';
    }

    // The room overlay is always rebuilt from the live room list:
    // incremental add/delete strands stale keys when the canvas geometry
    // shifts between ops (deleted rooms staying highlighted).
    function syncRoomCells(): void {
        if (roomCellSet && mapEditOrigin) {
            roomCellSet = buildRoomCellKeys(rooms, mapEditOrigin.originX, mapEditOrigin.originY, canvasState.height);
            mapEditOrigin.roomCells = roomCellSet;
            renderer.setRoomCells(roomCellSet);
            // Rooms are server content: keep the violet grid covering them
            // so room glyphs stay inside the diff/export rect (e.g. rooms
            // created from a selection outside the current grid).
            let expanded = false;
            for (const room of rooms) {
                const col = room.x - mapEditOrigin.originX;
                const row = canvasState.height - 1 - (room.y - mapEditOrigin.originY);
                expanded = canvasState.ensureBoundsFor(col, row) || expanded;
            }
            if (expanded) {
                renderer.setServerBounds(canvasState.serverBounds);
                mapEditSession?.setServerBounds(canvasState.serverBounds);
                mapEditOrigin.serverBounds = { ...canvasState.serverBounds };
            }
        }
    }

    function captureRoomDefinitions(undoId: number): NewCanvasRooms {
        return { undoId, rooms: rooms.map(cloneRoom), panelRooms: roomEditor.snapshotRooms(),
            originX: mapEditOrigin?.originX ?? 0, originY: mapEditOrigin?.originY ?? 0 };
    }

    function replaceRoomDefinitions(previous?: NewCanvasRooms): void {
        rooms = previous?.rooms.map(cloneRoom) ?? [];
        if (mapEditOrigin) {
            mapEditOrigin.rooms = rooms;
            mapEditOrigin.serverBounds = { ...canvasState.serverBounds };
            if (previous) {
                mapEditOrigin.originX = previous.originX;
                mapEditOrigin.originY = previous.originY;
                mapEditSession?.setOrigin(mapEditOrigin);
            }
        }
        endLinkPick();
        roomEditor.setStatus('');
        roomEditor.setRooms([]);
        if (previous) roomEditor.setRooms(previous.panelRooms);
        syncRoomCells();
        refreshRoomPanel();
        updateCreateRoomsButton();
        updateDeleteRoomsButton();
    }

    // Optimistic create: append the planned rooms and adopt the planned
    // exit lists locally, then queue the batch. The ack drops the unacked
    // record; a deny rolls the local list back to the journaled befores.
    function applyCreateRooms(plan: CreateRoomsPlan): void {
        if (!mapEditSession || !mapPayload || !mapEditOrigin || !requireSession()) return;
        const { created, affected } = splitCreateTargets(plan, rooms);
        const undoId = undoStack.push(canvasState);
        for (const room of created) rooms.push(room);
        for (const a of affected) {
            const index = findRoomIndex(rooms, a.x, a.y);
            if (index >= 0) adoptExits(index, a.after);
        }
        unackedCreates.push({
            coords: created.map(({ x, y }) => ({ x, y })),
            affected: affected.map(({ x, y, before }) => ({ x, y, before })),
        });
        mapEditSession.createRooms(plan.rooms, plan.exits);
        createUndo.push({ undoId, created, affected });
        createRedo.length = 0;
        syncRoomCells();
        // The squares are rooms now, not a selection: drop the yellow
        // selection outline so the room-color outline (when shown) is what
        // remains. This also hides the button via onSelectionChange.
        selectionTool.clearSelection(context);
        roomEditor.setRooms(rooms);
        roomEditor.setStatus('');
        refreshRoomPanel();
        updateCreateRoomsButton();
    }

    function undoCreateRooms(entry: CreateJournalEntry): void {
        for (const a of entry.affected) {
            const index = findRoomIndex(rooms, a.x, a.y);
            if (index >= 0) {
                adoptExits(index, a.before);
                sendExits(a.x, a.y, index, a.after, a.before);
            }
        }
        // Third-party survivors linking into the created rooms are
        // stripped by the server delete too: adopt the stripped lists
        // locally (rooms the create already touched restored their
        // pre-create befores above, which cannot target new rooms, so
        // they never appear here). The ack forgets the session
        // tracking; a deny re-appends the journaled copies below.
        const stripped = mapPayload
            ? computeStrippedSurvivors(entry.created, rooms, mapPayload.area, mapPayload.z)
            : [];
        for (const s of stripped) {
            const index = findRoomIndex(rooms, s.x, s.y);
            if (index >= 0) adoptExits(index, s.after);
        }
        const removed = removeRoomsByCoords(rooms, entry.created);
        syncRoomCells();
        const deletes = buildDeleteEntries(removed, rooms);
        unackedDeletes.push({
            coords: removed.map(({ x, y }) => ({ x, y })),
            affected: [
                ...entry.affected.map(({ x, y, before }) => ({ x, y, before })),
                ...stripped.map((s) => ({ x: s.x, y: s.y, before: s.before })),
            ],
            removed: removed.map(cloneRoom),
        });
        mapEditSession?.deleteRooms(deletes);
        roomEditor.setRooms(rooms);
        roomEditor.setStatus('Undid room creation.');
        refreshRoomPanel();
        updateCreateRoomsButton();
    updateDeleteRoomsButton();
    }

    function redoCreateRooms(entry: CreateJournalEntry): void {
        for (const room of entry.created) {
            if (findRoomIndex(rooms, room.x, room.y) < 0) rooms.push(cloneRoom(room));
        }
        for (const a of entry.affected) {
            const index = findRoomIndex(rooms, a.x, a.y);
            if (index >= 0) adoptExits(index, a.after);
        }
        const resend = buildCreateResend(entry);
        unackedCreates.push({
            coords: entry.created.map(({ x, y }) => ({ x, y })),
            affected: entry.affected.map(({ x, y, before }) => ({ x, y, before })),
        });
        // A redo re-sends the full original plan: coords that survived as
        // server-side shells are skipped there and just regain their links.
        mapEditSession?.createRooms(resend.rooms, resend.exits);
        syncRoomCells();
        roomEditor.setRooms(rooms);
        roomEditor.setStatus('Redid room creation.');
        refreshRoomPanel();
        updateCreateRoomsButton();
    updateDeleteRoomsButton();
    }

    const roomEditor = new RoomEditor('room-editor-container', (room) => {
        if (!requireSession()) return;
        const saved = rooms.find(r => r.x === room.x && r.y === room.y);
        if (saved) Object.assign(saved, { name: room.name, desc: room.desc });
        mapEditSession?.saveRoom(room.x, room.y, room.name, room.desc);
    }, {
        onExitsChange: (change) => {
            const index = rooms.findIndex((r) => r.x === change.roomX && r.y === change.roomY);
            if (index >= 0) applyExitsAtIndex(index, change.exits);
        },
        onDeleteExit: (del) => { void requestDeleteExit(del.roomX, del.roomY, del.index); },
        onPickLink: (pick) => startLinkPick(pick.roomX, pick.roomY, pick.index),
    });
    roomEditor.setRooms(rooms);
    selectionTool.onSelectionChange(() => { refreshRoomPanel(); updateCreateRoomsButton(); updateDeleteRoomsButton(); });
    updateCreateRoomsButton();
    updateDeleteRoomsButton();

    // Link-target picking: the next canvas click resolves to a room whose
    // coords become the exit target. Hoisted (the linkpick tool above
    // references it) — runs only after roomEditor exists.
    let linkPick: { roomX: number; roomY: number; index: number; prevTool: string } | null = null;
    let pickEscapeHandler: ((e: KeyboardEvent) => void) | null = null;

    function startLinkPick(roomX: number, roomY: number, index: number): void {
        if (!requireSession() || !mapPayload) return;
        if (linkPick) {
            linkPick = { roomX, roomY, index, prevTool: linkPick.prevTool };
        } else {
            linkPick = { roomX, roomY, index, prevTool: appState.activeToolId };
        }
        appState.activeToolId = 'linkpick';
        toolbarInst.refreshToolDisplay();
        roomEditor.setPicking(true);
        if (!pickEscapeHandler && typeof window !== 'undefined') {
            pickEscapeHandler = (e: KeyboardEvent) => {
                if (e.key === 'Escape' && linkPick) {
                    endLinkPick();
                    e.preventDefault();
                }
            };
            window.addEventListener('keydown', pickEscapeHandler);
        }
    }

    function endLinkPick(): void {
        if (linkPick) {
            appState.activeToolId = linkPick.prevTool;
            toolbarInst.refreshToolDisplay();
        }
        linkPick = null;
        roomEditor.setPicking(false);
    }

    function pickLinkTarget(cell: { x: number; y: number }): void {
        if (!linkPick || !mapPayload) return;
        const world = canvasToWorld(cell.x, cell.y);
        const target = rooms.find((r) => r.x === world.x && r.y === world.y);
        if (!target) {
            roomEditor.setStatus('Click a room for the exit to lead to…');
            return;
        }
        const { roomX, roomY, index } = linkPick;
        const room = rooms.find((r) => r.x === roomX && r.y === roomY);
        const exit = room?.exits[index];
        endLinkPick();
        if (!room || !exit || !requireSession()) return;
        const after = cloneExits(room.exits);
        after[index] = { ...after[index], coord: [mapPayload.area, target.x, target.y, mapPayload.z] };
        applyExitsAtIndex(rooms.indexOf(room), after);
    }

    async function requestDeleteExit(roomX: number, roomY: number, index: number): Promise<void> {
        const roomIndex = rooms.findIndex((r) => r.x === roomX && r.y === roomY);
        const room = roomIndex >= 0 ? rooms[roomIndex] : undefined;
        const exit = room?.exits[index];
        if (!room || !exit || !requireSession() || !mapPayload) return;
        // A return exit back to this room prompts: delete it too?
        const [tArea, tx, ty, tz] = exit.coord;
        const target = (tArea === mapPayload.area && tz === mapPayload.z)
            ? rooms.find((r) => r.x === tx && r.y === ty)
            : undefined;
        const backIndex = target?.exits.findIndex((e) =>
            e.coord[0] === mapPayload!.area && e.coord[1] === roomX && e.coord[2] === roomY && e.coord[3] === mapPayload!.z) ?? -1;
        if (target && backIndex >= 0) {
            const confirmed = await confirmDialog.confirm(
                `Delete the return exit '${target.exits[backIndex].name}' in (${tx}, ${ty}) too?`);
            if (confirmed) {
                const targetIndex = rooms.indexOf(target);
                applyExitsAtIndex(targetIndex, target.exits.filter((_, i) => i !== backIndex));
            }
        }
        applyExitsAtIndex(roomIndex, room.exits.filter((_, i) => i !== index));
    }

    const moveDeniedDialog = new MessageDialog('move-denied-modal', { dismissable: false });
    const mapErrorDialog = new MessageDialog('map-error-modal', { dismissable: false });
    const confirmDialog = new ConfirmDialog('confirm-modal');
    const legendEditor = new LegendEditorDialog((legend) => {
        if (!requireSession()) return;
        legendEntries = legend.map((e) => ({ ...e }));
        mapEditSession?.saveLegend(legendEntries);
    }, charMapDialog, () => appState.fontFamily);
    document.getElementById('btn-edit-legend')?.addEventListener('click', () => {
        if (!requireSession()) return;
        legendEditor.open(legendEntries);
    });
    btnCreateRooms?.addEventListener('click', () => {
        if (!mapEditSession || !mapPayload || !mapEditOrigin || !requireSession()) return;
        const selected: { x: number; y: number }[] = [];
        for (const cellKey of selectionTool.getSelectedCells()) {
            const [col, row] = cellKey.split(',').map(Number);
            if (!Number.isInteger(col) || !Number.isInteger(row)) continue;
            selected.push(canvasToWorld(col, row));
        }
        const plan = planCreateRooms(selected, rooms, mapPayload.area, mapPayload.z);
        if (!plan) {
            roomEditor.setStatus('Selected squares are already rooms.');
            return;
        }
        applyCreateRooms(plan);
    });

    // Undo of a direct delete: re-append the journaled copies, restore
    // the stripped survivors' before lists, and re-queue the full restore
    // (create first — a before list may target a re-created room) so a
    // deny rolls back through the create journal below.
    function undoDeleteRooms(entry: DeleteJournalEntry): void {
        for (const room of entry.removed) {
            if (findRoomIndex(rooms, room.x, room.y) < 0) rooms.push(cloneRoom(room));
        }
        for (const s of entry.stripped) {
            const index = findRoomIndex(rooms, s.x, s.y);
            if (index >= 0) {
                adoptExits(index, s.before);
                sendExits(s.x, s.y, index, s.after, s.before);
            }
        }
        const resend = buildDeleteUndoResend(entry);
        unackedCreates.push({
            coords: entry.removed.map(({ x, y }) => ({ x, y })),
            affected: entry.stripped.map((s) => ({ x: s.x, y: s.y, before: s.after })),
        });
        mapEditSession?.createRooms(resend.rooms, resend.exits);
        syncRoomCells();
        roomEditor.setRooms(rooms);
        roomEditor.setStatus('Undid room deletion.');
        refreshRoomPanel();
        updateCreateRoomsButton();
        updateDeleteRoomsButton();
    }

    // Redo of a direct delete: drop the rooms again and re-queue the
    // original delete entries (the server strips the survivors again).
    function redoDeleteRooms(entry: DeleteJournalEntry): void {
        const redone = removeRoomsByCoords(rooms, entry.removed);
        syncRoomCells();
        for (const s of entry.stripped) {
            const index = findRoomIndex(rooms, s.x, s.y);
            if (index >= 0) adoptExits(index, s.after);
        }
        unackedDeletes.push({
            coords: entry.removed.map(({ x, y }) => ({ x, y })),
            affected: entry.stripped.map((s) => ({ x: s.x, y: s.y, before: s.before })),
            removed: redone.map(cloneRoom),
        });
        mapEditSession?.deleteRooms(entry.deletes);
        roomEditor.setRooms(rooms);
        roomEditor.setStatus('Redid room deletion.');
        refreshRoomPanel();
        updateCreateRoomsButton();
        updateDeleteRoomsButton();
    }

    btnDeleteRooms?.addEventListener('click', () => {
        if (!mapEditSession || !mapPayload || !mapEditOrigin || !requireSession()) return;
        const targets = selectedRoomCoords();
        if (targets.length === 0) {
            roomEditor.setStatus('No rooms selected.');
            return;
        }
        // Direct delete: strip the survivors' inbound links (the server
        // strips the same lists), drop the rooms locally, and queue the
        // batch. Include the nearest surviving room in case the server needs
        // to relocate the builder. The ack forgets the session tracking; a deny
        // re-appends the journaled copies and restores the before lists.
        // The op pushes a canvas checkpoint so Ctrl+Z restores the batch.
        const stripped = computeStrippedSurvivors(targets, rooms, mapPayload.area, mapPayload.z);
        const undoId = undoStack.push(canvasState);
        for (const s of stripped) {
            const index = findRoomIndex(rooms, s.x, s.y);
            if (index >= 0) adoptExits(index, s.after);
        }
        const removed = removeRoomsByCoords(rooms, targets);
        syncRoomCells();
        const deletes: DeleteRoomEntry[] = buildDeleteEntries(removed, rooms);
        unackedDeletes.push({
            coords: removed.map(({ x, y }) => ({ x, y })),
            affected: stripped.map((s) => ({ x: s.x, y: s.y, before: s.before })),
            removed: removed.map(cloneRoom),
        });
        mapEditSession.deleteRooms(deletes);
        deleteUndo.push({ undoId, removed: removed.map(cloneRoom), stripped, deletes });
        deleteRedo.length = 0;
        roomEditor.setRooms(rooms);
        // Interior deletions are invisible on canvas (neighbors' shared
        // outlines paint the same pixels), so confirm the count here; the
        // ack replaces this with 'Saved to server.', a deny with its reason.
        roomEditor.setStatus(`Deleted ${removed.length === 1 ? '1 room' : `${removed.length} rooms`}.`);
        refreshRoomPanel();
        updateDeleteRoomsButton();
    });

    // Safe to register here: websocket events are async and cannot fire
    // before the synchronous setup below this point has completed.
    // Revert one optimistic move batch (denied by the server or dropped
    // as stale): repaint its squares from its pre-move snapshot, walk the
    // room list back, rebuild overlays. Later strokes elsewhere survive;
    // undo depths never shift so the journals need no pruning. Entries
    // retain the move objects so a partial refusal finds its full snapshot.
    const revertOptimisticMoves = (moves: RoomMove[]): void => {
        const idx = pendingMoveSnapshots.findIndex(e => e.moved.has(moves[0]));
        if (idx < 0) return;
        const [entry] = pendingMoveSnapshots.splice(idx, 1);
        if (mapEditOrigin) {
            const batch = restoreDeniedSquares(
                canvasState, entry.snapshot, moves,
                mapEditOrigin.originX, mapEditOrigin.originY, entry.originX, entry.originY);
            if (batch.length > 0) canvasState.applyBatch(batch);
        }
        // Walk the list back from the optimistic relocation, then
        // rebuild. No surgical key swap: a raw to→from key revert
        // could hand a square to the wrong room when creates,
        // deletes, or later moves landed between send and deny,
        // planting a highlight on a square with no room while the
        // panel stayed empty.
        const movedRooms = new Set(entry.moved.values());
        revertAcceptedMoves(rooms.filter(room => movedRooms.has(room)), moves);
        roomEditor.setRooms(rooms);
        syncRoomCells();
        refreshRoomPanel();
    };
    mapEditSession?.onEvent((event) => {
        if (!mapEditSession) return;
        if (event.type === 'reject') {
            showConnectionStatus('disconnected', `Server rejected the map edit session (${event.reason}). Export ANSI to keep a local copy.`);
        } else if (event.type === 'error') {
            console.warn(`Map edit failed: ${event.message}.`);
            mapErrorDialog.show(event.message);
        } else if (event.type === 'legend_saved') {
            if ((import.meta as unknown as { env?: { DEV?: boolean } }).env?.DEV) console.log('Legend saved.');
        } else if (event.type === 'room_saved') {
            if ((import.meta as unknown as { env?: { DEV?: boolean } }).env?.DEV) console.log('Room saved.');
            roomEditor.setStatus('Saved to server.');
        } else if (event.type === 'room_denied') {
            console.warn(`Room save denied: ${event.reason}.`);
            mapErrorDialog.show(event.reason);
            roomEditor.setStatus(`Denied: ${event.reason}`);
        } else if (event.type === 'exits_saved') {
            dropUnackedExits(event.x, event.y);
            if ((import.meta as unknown as { env?: { DEV?: boolean } }).env?.DEV) console.log('Exits saved.');
            roomEditor.setStatus('Saved to server.');
        } else if (event.type === 'exits_denied') {
            console.warn(`Exits save denied: ${event.reason}.`);
            mapErrorDialog.show(event.reason);
            // Roll back to the pre-save list so the panel never shows
            // exits the server refused.
            const at = unackedExits.findIndex((u) => u.x === event.x && u.y === event.y);
            const entry = at >= 0 ? unackedExits[at] : undefined;
            if (at >= 0) unackedExits.splice(at, 1);
            if (entry) {
                adoptExits(entry.index, entry.before);
                refreshRoomPanel();
            }
            roomEditor.setStatus(`Denied: ${event.reason}`);
        } else if (event.type === 'created') {
            unackedCreates.shift();
            fillCreatedDefaults(rooms, event.rooms);
            roomEditor.setRooms(rooms);
            if ((import.meta as unknown as { env?: { DEV?: boolean } }).env?.DEV) console.log('Rooms created.');
            roomEditor.setStatus('Saved to server.');
            refreshRoomPanel();
        } else if (event.type === 'create_denied') {
            console.warn(`Room creation denied: ${event.reason}.`);
            mapErrorDialog.show(event.reason);
            // Roll back the optimistic apply so the panel never shows rooms
            // the server refused. The deny carries the planned coords, so a
            // second queued create is never rolled back by mistake.
            const wanted = new Set(event.rooms.map((c) => `${c.x},${c.y}`));
            const at = unackedCreates.findIndex((u) =>
                u.coords.length === event.rooms.length
                && u.coords.every((c) => wanted.has(`${c.x},${c.y}`)));
            const pending = at >= 0 ? unackedCreates.splice(at, 1)[0] : unackedCreates.shift();
            if (pending) {
                removeRoomsByCoords(rooms, pending.coords);
                for (const a of pending.affected) {
                    const index = findRoomIndex(rooms, a.x, a.y);
                    if (index >= 0) adoptExits(index, a.before);
                }
                syncRoomCells();
                const undoneAt = createUndo.findIndex((e) =>
                    e.created.length === pending.coords.length
                    && e.created.every((c) => wanted.has(`${c.x},${c.y}`)));
                if (undoneAt >= 0) createUndo.splice(undoneAt, 1);
                roomEditor.setRooms(rooms);
                refreshRoomPanel();
                updateCreateRoomsButton();
                updateDeleteRoomsButton();
            }
            roomEditor.setStatus(`Denied: ${event.reason}`);
        } else if (event.type === 'deleted') {
            unackedDeletes.shift();
            roomEditor.setRooms(rooms);
            if ((import.meta as unknown as { env?: { DEV?: boolean } }).env?.DEV) console.log('Rooms deleted.');
            roomEditor.setStatus('Saved to server.');
            refreshRoomPanel();
            updateCreateRoomsButton();
            updateDeleteRoomsButton();
        } else if (event.type === 'delete_denied') {
            console.warn(`Room deletion denied: ${event.reason}.`);
            mapErrorDialog.show(event.reason);
            // Roll back the optimistic removal: the server refused, so the
            // rooms are still there. A create-undo delete keeps its journal
            // entry in createRedo (the toolbar moved it there when undoing),
            // so it stays put — a later redo re-sends the create plan over
            // the survivors. A direct delete drops its deleteUndo entry:
            // the batch is back with its original lists, so there is
            // nothing left to undo.
            const wanted = new Set(event.rooms.map((c) => `${c.x},${c.y}`));
            const at = unackedDeletes.findIndex((u) =>
                u.coords.length === event.rooms.length
                && u.coords.every((c) => wanted.has(`${c.x},${c.y}`)));
            const pending = at >= 0 ? unackedDeletes.splice(at, 1)[0] : unackedDeletes.shift();
            if (pending) {
                for (const room of pending.removed) {
                    if (findRoomIndex(rooms, room.x, room.y) < 0) rooms.push(cloneRoom(room));
                }
                for (const a of pending.affected) {
                    const index = findRoomIndex(rooms, a.x, a.y);
                    if (index >= 0) adoptExits(index, a.before);
                }
                syncRoomCells();
                const undoneDeleteAt = deleteUndo.findIndex((e) =>
                    e.removed.length === pending.coords.length
                    && e.removed.every((c) => wanted.has(`${c.x},${c.y}`)));
                if (undoneDeleteAt >= 0) deleteUndo.splice(undoneDeleteAt, 1);
                roomEditor.setRooms(rooms);
                refreshRoomPanel();
                updateCreateRoomsButton();
                updateDeleteRoomsButton();
            }
            roomEditor.setStatus(`Denied: ${event.reason}`);
        } else if (event.type === 'saved') {
            if ((import.meta as unknown as { env?: { DEV?: boolean } }).env?.DEV) console.log('Saved to server.');
        } else if (event.type === 'moves_accepted') {
            // The list moved at drag time. Applying the translation again
            // would move a neighbor that now occupies a former source.
            const at = pendingMoveSnapshots.findIndex(e => e.moved.has(event.moves[0]));
            if (at >= 0) pendingMoveSnapshots.splice(at, 1);
        } else if (event.type === 'moves_save_denied') {
            applyAcceptedMoves(rooms, event.moves.map(({ fromX, fromY, toX, toY }) => ({
                fromX: toX, fromY: toY, toX: fromX, toY: fromY,
            })));
            roomEditor.setRooms(rooms);
            syncRoomCells();
            refreshRoomPanel();
            moveDeniedDialog.show(formatMovesDeniedMessage(event.moves));
        } else if (event.type === 'moves_denied') {
            console.warn('Room move denied by server — restoring denied squares.');
            revertOptimisticMoves(event.moves);
            moveDeniedDialog.show(formatMovesDeniedMessage(event.moves));
        } else if (event.type === 'moves_dropped') {
            // Stale queued batch the session discarded after a deny: its
            // optimistic canvas effects never reached the server, so they
            // revert the same surgical way. No dialog (the deny already
            // showed); the panel notes the dropped strokes.
            console.warn('Stale queued room moves dropped after a deny.');
            revertOptimisticMoves(event.moves);
            roomEditor.setStatus(`Dropped ${event.moves.length === 1 ? '1 stale queued move' : `${event.moves.length} stale queued moves`}.`);
        }
    });

    function resizeFontGrid(family: string) {
        // Preserve the visible map coordinates when the pixel size of
        // the 128-cell margin changes with the display font or zoom.
        const col = (canvasScroller?.scrollLeft ?? 0) / metrics.width;
        const row = (canvasScroller?.scrollTop ?? 0) / metrics.height;
        metrics = measureCellMetrics(family, currentFontSize);
        controller.updateMetrics(metrics);
        renderer.updateMetrics(metrics);
        syncScrollerGrid(metrics);
        if (canvasScroller) {
            const x = col * metrics.width;
            const y = row * metrics.height;
            renderer.ensureViewForViewport(x, y, canvasScroller.clientWidth, canvasScroller.clientHeight);
            canvasScroller.scrollLeft = x;
            canvasScroller.scrollTop = y;
        }
    }

    // Shared font-change path: the toolbar select and settings-restore
    // both funnel through here so metrics, CSS var, and palette repaint.
    const handleFontChange = async (fontFamily: string) => {
        if (document.fonts) {
            const fam = toCssFontFamily(fontFamily);
            try { await document.fonts.load(`${currentFontSize}px ${fam}`, ' '); } catch {}
            try { await document.fonts.load(`${currentFontSize}px ${fam}`, 'M'); } catch {}
        }
        resizeFontGrid(fontFamily);

        document.documentElement.style.setProperty('--main-font', toCssFontFamily(fontFamily));
        charPalette.reRender();
    };

    context.restoreState = (newState: CanvasState) => {
        finishLine();
        if (newState === canvasState) return;
        // Each world edit follows its own canvas checkpoint through undo and redo.
        const undone = exitUndo.length > 0 ? exitUndo[exitUndo.length - 1] : undefined;
        const undoneCreate = createUndo.length > 0 ? createUndo[createUndo.length - 1] : undefined;
        const undoneDelete = deleteUndo.length > 0 ? deleteUndo[deleteUndo.length - 1] : undefined;
        if (undone && undone.undoId === undoStack.lastUndoId) {
            exitUndo.pop();
            const room = rooms[undone.index];
            if (room) {
                adoptExits(undone.index, undone.before);
                sendExits(room.x, room.y, undone.index, undone.after, undone.before);
                roomEditor.setStatus('Undid exit change.');
                refreshRoomPanel();
            }
            exitRedo.push(undone);
        } else if (undoneCreate && undoneCreate.undoId === undoStack.lastUndoId) {
            createUndo.pop();
            undoCreateRooms(undoneCreate);
            createRedo.push(undoneCreate);
        } else if (undoneDelete && undoneDelete.undoId === undoStack.lastUndoId) {
            deleteUndo.pop();
            undoDeleteRooms(undoneDelete);
            deleteRedo.push(undoneDelete);
        } else {
            const redone = exitRedo.length > 0 ? exitRedo[exitRedo.length - 1] : undefined;
            const redoneCreate = createRedo.length > 0 ? createRedo[createRedo.length - 1] : undefined;
            const redoneDelete = deleteRedo.length > 0 ? deleteRedo[deleteRedo.length - 1] : undefined;
            if (redone && redone.undoId === undoStack.lastRedoId) {
                exitRedo.pop();
                const room = rooms[redone.index];
                if (room) {
                    adoptExits(redone.index, redone.after);
                    sendExits(room.x, room.y, redone.index, redone.before, redone.after);
                    roomEditor.setStatus('Redid exit change.');
                    refreshRoomPanel();
                }
                exitUndo.push(redone);
            } else if (redoneCreate && redoneCreate.undoId === undoStack.lastRedoId) {
                createRedo.pop();
                redoCreateRooms(redoneCreate);
                createUndo.push(redoneCreate);
            } else if (redoneDelete && redoneDelete.undoId === undoStack.lastRedoId) {
                deleteRedo.pop();
                redoDeleteRooms(redoneDelete);
                deleteUndo.push(redoneDelete);
            }
        }
        canvasState = newState;
        context.state = canvasState;
        renderer.updateState(canvasState);
        layerManager.updateState(canvasState);
        const undoneNew = newCanvasUndo.at(-1);
        const redoneNew = newCanvasRedo.at(-1);
        if (undoneNew && undoneNew.undoId === undoStack.lastUndoId) {
            newCanvasUndo.pop();
            newCanvasRedo.push(captureRoomDefinitions(undoneNew.undoId));
            replaceRoomDefinitions(undoneNew);
        } else if (redoneNew && redoneNew.undoId === undoStack.lastRedoId) {
            newCanvasRedo.pop();
            newCanvasUndo.push(captureRoomDefinitions(redoneNew.undoId));
            replaceRoomDefinitions(redoneNew);
        }
        refreshRoomPanel();
        updateCreateRoomsButton();
        updateDeleteRoomsButton();
        // Undo/redo swaps the canvas object: keep the session bound to it.
        mapEditSession?.rebindCanvas(canvasState, { keepBaseline: true });
    };

    const toolbarInst = new Toolbar(appState, undoStack, () => {
        AnsiExporter.download(canvasState, 'art.ans', {
            map: mapPayload ? { area: mapPayload.area, z: mapPayload.z, grid: mapPayload.grid,
                rooms: roomEditor.snapshotRooms(), legend: legendEntries, playerSymbol } : null,
            originX: mapEditOrigin?.originX ?? 0, originY: mapEditOrigin?.originY ?? 0,
            settings: currentSettings(), drawOverlay: !!appState.drawOverlay,
        });
    }, context.restoreState, async (fontFamily: string) => {
        await handleFontChange(fontFamily);
    }, () => {
        textToolDialog.open();
    });
    context.onPaste = () => {
        finishLine();
        if (linkPick) endLinkPick();
        appState.activeToolId = 'move';
        toolbarInst.refreshToolDisplay();
    };
    toolbarInst.clearSelectionCallback = () => selectionTool.deselect();
    toolbarInst.onRotateAction = (mode) => {
        rotateTool.applyTransform(context, mode);
    };

    const leftResizer = new SidebarResizer('sidebar', 'sidebar-resizer');
    const rightResizer = new SidebarResizer('right-sidebar', 'right-sidebar-resizer', true);

    const previewWindow = new PreviewWindow(
        () => canvasState,
        () => appState.fontFamily
    );
    document.getElementById('btn-preview')?.addEventListener('click', () => {
        previewWindow.open();
    });

    window.addEventListener('beforeunload', () => {
        leftResizer.destroy();
        rightResizer.destroy();
        previewWindow.destroy();
        toolbarInst.destroy();
    });

    let roomVisible = true;
    let roomColor: [number, number, number] = [0, 204, 204];
    const btnRoomToggle = document.querySelector<HTMLInputElement>('#btn-room-toggle');
    const roomColorSwatch = document.getElementById('room-color-swatch');
    const applyRoomColor = () => {
        if (roomColorSwatch) roomColorSwatch.style.backgroundColor = cssColor(roomColor);
        renderer.setRoomColor(cssColor(roomColor));
    };
    btnRoomToggle?.addEventListener('change', () => {
        roomVisible = btnRoomToggle.checked;
        renderer.setRoomVisible(roomVisible);
    });
    document.getElementById('btn-room-color')?.addEventListener('click', () => {
        ColorPickerModal.getInstance().open(roomColor).then((result) => {
            if (result) {
                roomColor = result;
                applyRoomColor();
            }
        });
    });
    applyRoomColor();

    // Settings saved by an earlier Save-to-server ride the launch_draw
    // grant: restore them now that every widget exists. Older servers send
    // no settings, which is a no-op here.
    async function restoreSettings(settings: MapEditPayload['editorSettings']) {
        await applyEditorSettings(settings, {
            appState,
            fgPicker,
            bgPicker,
            gradientPicker,
            charPalette,
            toolbar: toolbarInst,
            setFontSize: (size) => { currentFontSize = size; },
            applyFont: (family) => handleFontChange(family),
            applyRoom: (color, visible) => {
                roomColor = [...color] as Color;
                roomVisible = visible;
                if (btnRoomToggle) {
                    btnRoomToggle.checked = roomVisible;
                }
                applyRoomColor();
                renderer.setRoomVisible(roomVisible);
            },
        });
    }

    await restoreSettings(mapPayload?.editorSettings);
    updatePaintPreview();
    const about = document.querySelector<HTMLDialogElement>('#about-editor')!;
    about.querySelector('#about-version')!.textContent = __WEBCLIENT_VERSION__;
    document.getElementById('btn-about')!.addEventListener('click', () => about.showModal());
    // Keep editor shortcuts from changing the map while the dialog has focus.
    about.addEventListener('keydown', event => event.stopPropagation());

    const fileMenu = document.querySelector<HTMLDetailsElement>('#file-menu');
    if (fileMenu) {
        document.addEventListener('click', (event) => {
            if (event.target instanceof Element && (!fileMenu.contains(event.target) || event.target.closest('button'))) {
                fileMenu.open = false;
            }
        });
        fileMenu.addEventListener('keydown', (event) => {
            if (event.key === 'Escape') {
                fileMenu.open = false;
                fileMenu.querySelector('summary')?.focus();
            }
        });
    }

    new NewCanvasDialog((w, h) => {
        // New means a cleared map, and the picked size is the server grid
        // (what gets sent back), not the viewport: the viewport fits the
        // container with a working margin around the centered grid so there
        // is room to draw past the violet line. The reset helper owns the
        // full sequence (undo push, room/selection overlay clears, state
        // rebind) so the wiring itself stays unit-tested. The mapedit
        // session stays bound so Save still targets the same map, and the
        // world origin is untouched: a fresh grid at the same origin keeps
        // world-coord math (and the wipe-as-deletions baseline) stable.
        const MARGIN = 8;
        const container = canvasEl.parentElement;
        const fitW = container && metrics.width > 0
            ? Math.ceil(container.clientWidth / metrics.width) : 0;
        const fitH = container && metrics.height > 0
            ? Math.ceil(container.clientHeight / metrics.height) : 0;
        const vw = Math.min(2048, Math.max(fitW, w + MARGIN));
        const vh = Math.min(2048, Math.max(fitH, h + MARGIN));
        const created = beginNewCanvas({
            undoStack,
            renderer,
            selection: selectionTool,
            layers: layerManager,
            tools: context,
        }, w, h, {
            viewportW: vw,
            viewportH: vh,
            bounds: { col: Math.floor((vw - w) / 2), row: Math.floor((vh - h) / 2), w, h },
        });
        canvasState = created.state;
        roomCellSet = created.roomCells;
        newCanvasUndo.push(captureRoomDefinitions(created.undoId));
        pendingMoveSnapshots.length = 0;
        replaceRoomDefinitions();
        // New is a deliberate clear: keep the old baseline so the next
        // save expresses the wipe as deletions (a re-baseline here would
        // make the cleared map unsendable). The rebind adopts the new
        // bounds for the diff rect.
        mapEditSession?.rebindCanvas(created.state, { keepBaseline: true });
        // Older room edits still belong to their undo entries when New is undone.
        unackedExits.length = 0;
        unackedCreates.length = 0;
        unackedDeletes.length = 0;
        // Fresh storage and a fresh diff rect: re-cover the viewport and
        // put the new grid on screen (the view never shrinks on its own).
        fitCanvasToViewport();
        scrollContentIntoView();
    });

    new ImageImportDialog(async (buffer, w, h, config) => {
        try {
            const ansi = await convertImageToAnsi(buffer, w, h, config);
            const cells = await parseAnsiToCells(ansi, w, h);
            
            undoStack.push(canvasState);
            
            canvasState = new CanvasState(w, h);
            context.state = canvasState;
            undoStack.setCurrentState(canvasState);
            layerManager.updateState(canvasState);
            
            // Map flat parsed cells array to batch format for CanvasState
            const batch = [];
            for (let i = 0; i < cells.length; i++) {
                const col = i % w;
                const row = Math.floor(i / w);
                if (row < h) {
                    batch.push({ col, row, cell: cells[i] });
                }
            }
            canvasState.applyBatch(batch);
            renderer.updateState(canvasState);
            // Image import replaces the canvas object: rebind the session.
            mapEditSession?.rebindCanvas(canvasState, { keepBaseline: true });
            clearRoomEditHistory();
        } catch (e) {
            console.error("Failed to load image:", e);
            if (config.aniTerm) alert(e instanceof Error ? e.message : String(e));
        }
    });

    const btnLoadImage = document.getElementById('btn-load-image');
    const imageUpload = document.getElementById('image-upload');
    btnLoadImage?.addEventListener('click', () => {
        imageUpload?.click();
    });

    const btnLoadAnsi = document.getElementById('btn-load-ansi');
    const ansiUpload = document.getElementById('ansi-upload') as HTMLInputElement;
    btnLoadAnsi?.addEventListener('click', () => ansiUpload?.click());

    function currentSettings() {
        return buildEditorSettings({
            appState,
            fgSlots: fgPicker.getHistory(),
            bgSlots: bgPicker.getHistory(),
            customChars: charPalette.getCustomChars(),
            fontSize: currentFontSize,
            roomColor: [...roomColor] as Color,
            roomVisible,
        });
    }

    const btnSaveServer = document.getElementById('btn-save-server');
    btnSaveServer?.addEventListener('click', () => {
        if (!requireSession(false)) return;
        mapEditSession?.saveToServer(currentSettings());
    });

    ansiUpload?.addEventListener('change', () => {
        const file = ansiUpload.files?.[0];
        if (!file) return;
        const reader = new FileReader();
        reader.onload = async (e) => {
            const text = e.target?.result as string;
            if (!text) return;
            try {
                // Detect the file's true dimensions so the canvas is never clipped
                let loaded;
                let picture = text;
                try {
                    loaded = readDocument(text);
                } catch (error) {
                    if (!await confirmDialog.confirm(String(error) + ' Load the visible artwork only?')) return;
                    picture = documentPicture(text);
                }
                const { width, height } = detectAnsiDimensions(picture);
                const newState = loaded?.state ?? await parseAnsiToState(picture, width, height);
                if (loaded && !mapEditSession) {
                    const saved = loaded.context;
                    mapPayload = saved?.map ?? null;
                    localMap = !!mapPayload;
                    // The room panel keeps unfinished exits alongside committed ones.
                    // Seed the panel with both and keep its drafts out of the committed list.
                    const fileRooms = mapPayload?.rooms ?? [];
                    rooms = fileRooms.map(room => ({ ...room, exits: room.exits.filter(exit => exit.name && exit.coord[0]) }));
                    legendEntries = mapPayload?.legend ?? [];
                    playerSymbol = mapPayload?.playerSymbol ?? 'X';
                    roomCellSet = new Set();
                    mapEditOrigin = mapPayload && saved ? { originX: saved.originX, originY: saved.originY,
                        roomCells: roomCellSet, rooms, serverBounds: newState.serverBounds } : null;
                    clearRoomEditHistory();
                    pendingMoveSnapshots.length = 0;
                    undoStack.reset();
                    newCanvasUndo.length = 0;
                    newCanvasRedo.length = 0;
                    selectionTool.clearSelection(context);
                    roomEditor.setRooms([]);
                    roomEditor.setRooms(fileRooms);
                    roomEditor.setStatus('');
                    endLinkPick();
                    renderer.setRoomCells(roomCellSet);
                } else {
                    const undoId = undoStack.push(canvasState);
                    const saved = loaded?.context;
                    if (mapEditOrigin && saved?.map && saved.map.area === mapPayload?.area && saved.map.z === mapPayload.z
                        && (mapEditOrigin.originX !== saved.originX || mapEditOrigin.originY !== saved.originY)) {
                        newCanvasUndo.push(captureRoomDefinitions(undoId));
                        mapEditOrigin.originX = saved.originX;
                        mapEditOrigin.originY = saved.originY;
                        mapEditSession?.setOrigin(mapEditOrigin);
                    }
                    selectionTool.clearSelection(context);
                }
                if (loaded) {
                    appState.drawOverlay = loaded.context?.drawOverlay ?? false;
                    const toggle = document.querySelector('#toggle-overlay');
                    toggle?.setAttribute('aria-pressed', String(appState.drawOverlay));
                    toggle?.classList.toggle('active', appState.drawOverlay);
                }
                canvasState = newState;
                context.state = canvasState;
                undoStack.setCurrentState(canvasState);
                renderer.updateState(canvasState);
                layerManager.updateState(canvasState);
                mapEditSession?.rebindCanvas(canvasState, { keepBaseline: true });
                renderer.setServerBounds(canvasState.serverBounds);
                if (loaded || mapEditSession) {
                    if (mapEditOrigin) {
                        roomCellSet = buildRoomCellKeys(rooms, mapEditOrigin.originX, mapEditOrigin.originY, canvasState.height);
                        mapEditOrigin.roomCells = roomCellSet;
                        mapEditOrigin.serverBounds = canvasState.serverBounds;
                        renderer.setRoomCells(roomCellSet);
                    }
                    refreshRoomPanel();
                    updateCreateRoomsButton();
                    updateDeleteRoomsButton();
                    const settings = loaded?.context?.settings;
                    if (Array.isArray(settings?.customChars)) charPalette.replaceCustomChars(settings.customChars);
                    if (loaded) await restoreSettings(settings);
                    fitCanvasToViewport();
                    scrollContentIntoView();
                    updatePaintPreview();
                }
            } catch (err) {
                console.error('Failed to load ANSI file:', err);
            }
        };
        reader.readAsText(file);
        ansiUpload.value = '';
    });

    let previewState: CanvasState | null = null;
    
    const applyAdjustmentsToState = (state: CanvasState, opts: ColorAdjustOptions, applyToAll: boolean) => {
        const startIdx = applyToAll ? 0 : state.activeLayerIndex;
        const endIdx = applyToAll ? state.layers.length - 1 : state.activeLayerIndex;
        for (let i = startIdx; i <= endIdx; i++) {
            const layer = state.layers[i];
            for (let r = 0; r < state.height; r++) {
                for (let c = 0; c < state.width; c++) {
                    const cell = layer.cells[r][c];
                    cell.fg = applyColorAdjustments(cell.fg, opts);
                    if (cell.overlay) cell.overlay.fg = applyColorAdjustments(cell.overlay.fg, opts);
                    if (cell.bg[0] !== -1) {
                        cell.bg = applyColorAdjustments(cell.bg, opts);
                    }
                }
            }
            if (layer.overflowCells) {
                for (const [, cell] of layer.overflowCells.entries()) {
                    cell.fg = applyColorAdjustments(cell.fg, opts);
                    if (cell.overlay) cell.overlay.fg = applyColorAdjustments(cell.overlay.fg, opts);
                    if (cell.bg[0] !== -1) {
                        cell.bg = applyColorAdjustments(cell.bg, opts);
                    }
                }
            }
        }
    };

    const colorAdjustDialog = new ColorAdjustDialog(
        (opts, all) => {
            // On Preview
            if (!previewState) previewState = canvasState.clone();
            const tempState = previewState.clone();
            applyAdjustmentsToState(tempState, opts, all);
            renderer.updateState(tempState);
        },
        (opts, all) => {
            // On Apply
            if (!previewState) previewState = canvasState.clone();
            applyAdjustmentsToState(previewState, opts, all);
            
            undoStack.push(canvasState);
            canvasState = previewState;
            previewState = null;
            
            context.state = canvasState;
            undoStack.setCurrentState(canvasState);
            renderer.updateState(canvasState);
            layerManager.updateState(canvasState);
            // Color-adjust apply swaps in the preview clone: rebind it.
            mapEditSession?.rebindCanvas(canvasState, { keepBaseline: true });
        },
        () => {
            previewState = null;
            renderer.updateState(canvasState);
        }
    );

    document.getElementById('btn-color-adjust')?.addEventListener('click', () => {
        previewState = canvasState.clone();
        colorAdjustDialog.open();
    });

    const btnZoomIn = document.getElementById('btn-zoom-in');
    const btnZoomOut = document.getElementById('btn-zoom-out');

    const updateFontMetrics = async () => {
        if (document.fonts) {
            const fam = toCssFontFamily(appState.fontFamily);
            try { await document.fonts.load(`${currentFontSize}px ${fam}`, ''); } catch {}
            try { await document.fonts.load(`${currentFontSize}px ${fam}`, 'M'); } catch {}
        }
        resizeFontGrid(appState.fontFamily);
        charPalette.reRender();
    };

    btnZoomIn?.addEventListener('click', () => {
        if (currentFontSize < 72) {
            currentFontSize += 2;
            void updateFontMetrics();
        }
    });

    btnZoomOut?.addEventListener('click', () => {
        if (currentFontSize > 6) {
            currentFontSize -= 2;
            void updateFontMetrics();
        }
    });
}
