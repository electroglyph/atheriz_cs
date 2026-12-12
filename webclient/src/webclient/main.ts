import { FitAddon } from '@xterm/addon-fit';
import { Unicode11Addon } from '@xterm/addon-unicode11';
import { WebglAddon } from '@xterm/addon-webgl';
import { WebLinksAddon } from '@xterm/addon-web-links';
import { Terminal } from '@xterm/xterm';
import '@xterm/xterm/css/xterm.css';
import '../../fonts/FiraCode.css';
import '../../fonts/KreativeSquare.css';
import { WebSocketConnection, GAME_CLIENT_MAX_RECONNECT_ATTEMPTS } from './connection';
import { CommandHistory } from './history';
import { launchDraw } from './launch';
import { MapPayload, WebClientElements, WireMessage } from './types';
import { SessionRecorder } from './recorder';
import { MAP_CLEAR_SEQUENCE, mergeBackgrounds, parseBackground, renderMap as renderMapText } from './map';
import { mapLayout, recordingDividerPct, resizeWidth } from './layout';
import { inputHeight, isCaretAtEnd, shouldClearSubmittedInput, shouldFocusInputOnKeydown, shouldNavigateHistory, submissionFeedback } from './input';
import { formatPrompt, formatTextOutput, stripAnsiBroad } from './text';
import { SequentialWriter, chunkEndsWithNewline, drainTrailer } from './buffer';
import { playAudio as playAudioElement } from './audio';
import { screenReaderFeedback, settingFeedback } from './feedback';
import { shouldResetSession } from './session';
import { TerminalScrollbar } from './scrollbar';
import { asBoolean, asMapPayload, asLegend, asPosition, asString } from './payload';
import './style.css';

export { asBoolean, asMapPayload };
export { normalizeShowLegend } from './payload';

const elements = getElements();
if (elements.rightTerminal.hidden) {
    elements.divider.hidden = true;
    elements.leftTerminal.style.width = '100%';
}
const history = new CommandHistory();
let screenReaderEnabled = readBooleanSetting('reader', false);
let leftCustomGlyphs = readBooleanSetting('glyphs', true);
const terminalOptions = {
    convertEol: true,
    allowProposedApi: true,
    cursorInactiveStyle: 'none' as const,
    cursorStyle: readSetting('cursorstyle', 'block') as 'block' | 'underline' | 'bar',
    fontFamily: readSetting('font', '"Fira Custom", Menlo, monospace'),
    fontKerning: true,
    fontSize: readNumberSetting('fontsize', 19),
    cursorBlink: readBooleanSetting('cursorblink', true),
    scrollback: readNumberSetting('scrollback', 8192),
    minimumContrastRatio: readNumberSetting('contrast', 1),
    screenReaderMode: screenReaderEnabled,
};

const left = new Terminal(terminalOptions);
const right = new Terminal({ ...terminalOptions, cursorBlink: false, cursorStyle: 'bar', screenReaderMode: screenReaderEnabled, fontFamily: 'KreativeSquare', squareCells: true });
const leftFit = new FitAddon();
const rightFit = new FitAddon();
let mapEnabled = false;
let mapWanted = false;
let readerHidMap = false;
let prompt = '';
let promptPrinted = false;
let censorInput = true;
let connected = false;
let mapPayload: MapPayload | null = null;
let disconnectedMap: MapPayload | null = null;
let pendingBackground: MapPayload['background'];
// Whether the most recently enqueued chunk ended in a newline. The drain
// trailer commits the live line only when it did not (prompt-only and raw
// `buffer` drains); after a newline-terminated drain (every server `text`
// frame) the extra newline would print a blank line.
let lastChunkEndedNewline = false;
let audio: HTMLAudioElement | null = null;
let autosaveSetting = readBooleanSetting('autosave', false);
let commandSubmitted = false;
const recorder = new SessionRecorder();
const writer = new SequentialWriter(
    (chunk, done) => {
        try {
            left.write(chunk, done);
        } catch {
            done();
        }
    },
    () => {
        const trailer = drainTrailer(lastChunkEndedNewline);
        left.write(trailer);
        recorder.output('o', trailer);
        redrawPrompt();
    },
);
const DIVIDER_POSITION_KEY = 'xtermDividerPos';
let lastRecordedLayout = '';

left.loadAddon(leftFit);
right.loadAddon(rightFit);
left.loadAddon(new WebLinksAddon());
right.loadAddon(new WebLinksAddon());
left.loadAddon(new Unicode11Addon());
right.loadAddon(new Unicode11Addon());
// xterm caches its first measurement even when the map starts hidden.
if (document.fonts?.load) {
    const mapFont = `${right.options.fontSize}px ${right.options.fontFamily}`;
    await Promise.allSettled([document.fonts.load(mapFont, 'W'), document.fonts.load(mapFont, '█')]);
}
left.open(elements.leftTerminal);
right.open(elements.rightTerminal);
// Custom scrollbar thumb for the left terminal (native thumbs stay
// invisible under overlay scrollbars): visible while scrolled up, and a
// resize can clamp the viewport back to the bottom without firing scroll.
const leftScrollbar = new TerminalScrollbar(left, elements.leftTerminal, (() => {
    const thumb = document.createElement('div');
    thumb.className = 'terminal-scrollbar-thumb';
    return thumb;
})());
const updateLeftScrollbar = () => leftScrollbar.update();
const setLeftCustomGlyphs = installWebgl(left, leftCustomGlyphs);
installWebgl(right, false);
write('\x1b[1;97mxtermia3\x1b[0m terminal emulator (made with xterm.js)\n');
write(`version \x1b[1;97m${__WEBCLIENT_VERSION__}\x1b[0m\n`);
write('Enter :help for a list of \x1b[1;97mxtermia3\x1b[0m commands');

const connection = new WebSocketConnection({
    // Restart-sized retry budget (see GAME_CLIENT_MAX_RECONNECT_ATTEMPTS):
    // a restart gap is seconds to minutes, not a blip. The class default
    // of 3 gives up after ~3.5 s, before the replacement binds. On top of
    // that, a server-announced restart is waited out below without
    // consuming the budget at all.
    maxReconnectAttempts: GAME_CLIENT_MAX_RECONNECT_ATTEMPTS,
    onMessage: handleMessage,
    onStateChange: (state) => {
        const wasConnected = connected;
        connected = state === 'open';
        if (shouldResetSession(wasConnected, state)) resetSessionState();
        if (state === 'idle') return;
        // While waiting out a server-announced restart the notice on the
        // `restarting` frame stands on its own: per-attempt connecting /
        // lost banners would just spam until the replacement binds.
        const waiting = connection.isWaitingForRestart();
        if (state === 'connecting' && !waiting) write('\n======== Connecting...\n');
        if (state === 'closed' && !waiting) {
            write('\n======== Connection lost. Retrying...\n');
            if (autosaveSetting) saveTerminalHistory();
        }
        if (state === 'failed') {
            write('\n======== Connection lost. Reload the page to reconnect.\n');
            if (autosaveSetting) saveTerminalHistory();
        }
        if (state === 'open') {
            disconnectedMap = null;
            clearMapTerminal();
            write('\n======== Connected.\n');
            fitAndReportSize();
            connection.send('screenreader', [screenReaderEnabled]);
            connection.send('client_ready');
        }
    },
    onInvalidMessage: () => write('\n======== Invalid server message.\n'),
    onError: (event) => {
        console.error('WebSocket error', event);
        if (!connection.isWaitingForRestart()) write('\n======== Connection error.\n');
    },
});

const startConnection = () => {
    fitAndReportSize();
    connection.connect();
};
if (document.fonts) void document.fonts.ready.then(startConnection);
else startConnection();
installInputHandlers();
installResizeHandlers();
window.addEventListener('focus', () => elements.input.focus());
window.addEventListener('beforeunload', () => history.save());
elements.input.focus();

function getElements(): WebClientElements {
    const leftTerminal = document.getElementById('left-terminal');
    const rightTerminal = document.getElementById('right-terminal');
    const divider = document.getElementById('divider');
    const input = document.getElementById('input-box');
    if (!(leftTerminal instanceof HTMLElement) || !(rightTerminal instanceof HTMLElement) ||
        !(divider instanceof HTMLElement) || !(input instanceof HTMLTextAreaElement)) {
        throw new Error('Webclient markup is incomplete');
    }
    return { leftTerminal, rightTerminal, divider, input };
}

function readSetting(key: string, fallback: string): string {
    try {
        return window.localStorage.getItem(key) ?? fallback;
    } catch {
        return fallback;
    }
}

function readNumberSetting(key: string, fallback: number): number {
    const value = Number.parseFloat(readSetting(key, String(fallback)));
    return Number.isFinite(value) ? value : fallback;
}

function readBooleanSetting(key: string, fallback: boolean): boolean {
    const value = readSetting(key, String(fallback));
    return value === 'true' ? true : value === 'false' ? false : fallback;
}

function resetSessionState(): void {
    censorInput = true;
    prompt = '';
    promptPrinted = false;
    // Keep the last frame available for resize while disconnected.
    disconnectedMap = mapPayload ?? disconnectedMap;
    mapPayload = null;
    pendingBackground = undefined;
    commandSubmitted = false;
    writer.clear();
    audio?.pause();
    if (recorder.active) {
        const recording = recorder.stop();
        if (recording) downloadText('recording.cast', recording, 'application/json');
    }
    history.reset();
    elements.input.value = '';
    elements.input.style.height = '';
}

function installInputHandlers(): void {
    const hint = document.createElement('textarea');
    hint.id = 'input-box-ghost';
    hint.readOnly = true;
    hint.tabIndex = -1;
    hint.setAttribute('aria-hidden', 'true');
    elements.input.parentElement?.insertBefore(hint, elements.input);
    const resizeInput = () => {
        elements.input.style.height = 'auto';
        elements.input.style.height = `${inputHeight(elements.input.scrollHeight)}px`;
        hint.style.height = elements.input.style.height;
        hint.scrollTop = elements.input.scrollTop;
        hint.scrollLeft = elements.input.scrollLeft;
        window.setTimeout(fitAndReportSize, 0);
    };
    const updateHint = () => {
        // Only show the ghost when the caret is collapsed at the end;
        // otherwise the hint would paint under existing text while
        // ArrowRight just steps the caret and looks broken.
        const atEnd = isCaretAtEnd(elements.input.value, elements.input.selectionStart, elements.input.selectionEnd);
        hint.value = atEnd ? history.getSuggestion() : '';
        hint.scrollTop = elements.input.scrollTop;
        hint.scrollLeft = elements.input.scrollLeft;
    };
    elements.input.addEventListener('keydown', (event) => {
        if (shouldClearSubmittedInput(event.key, commandSubmitted, event.ctrlKey, event.altKey, event.metaKey)) {
            commandSubmitted = false;
            elements.input.value = '';
            history.reset();
            resizeInput();
            updateHint();
            return;
        }
        const suggestion = history.getSuggestion();
        const caretAtEnd = isCaretAtEnd(elements.input.value, elements.input.selectionStart, elements.input.selectionEnd);
        if (suggestion && caretAtEnd && (event.key === 'Tab' || event.key === 'ArrowRight')) {
            event.preventDefault();
            elements.input.value = suggestion;
            elements.input.setSelectionRange(suggestion.length, suggestion.length);
            history.reset();
            resizeInput();
            updateHint();
            return;
        }
        if (event.key === 'Escape') {
            event.preventDefault();
            commandSubmitted = false;
            history.reset();
            updateHint();
            return;
        }
        if (event.key === 'ArrowUp' || event.key === 'ArrowDown') {
            if (shouldNavigateHistory(
                event.key,
                elements.input.value,
                elements.input.selectionStart,
                elements.input.selectionEnd,
                history.isNavigating(),
            )) {
                event.preventDefault();
                commandSubmitted = false;
                elements.input.value = history.navigate(event.key === 'ArrowUp' ? 'up' : 'down', elements.input.value);
                elements.input.setSelectionRange(elements.input.value.length, elements.input.value.length);
                history.findCompletions(elements.input.value);
                resizeInput();
                updateHint();
            }
            return;
        }
        if (event.key !== 'Enter' || event.shiftKey || event.isComposing || event.keyCode === 229) return;

        event.preventDefault();
        const command = elements.input.value;
        const trimmed = command.trim();
        if (!trimmed) {
            elements.input.value = '';
            resizeInput();
            history.reset();
            updateHint();
            const feedback = submissionFeedback(connection.send('text', ['\n']));
            if (feedback) write(feedback);
            return;
        }
        if (trimmed.startsWith(':')) {
            const handled = handleInternalCommand(trimmed);
            elements.input.value = '';
            resizeInput();
            history.reset();
            updateHint();
            if (handled) return;
            write(`\r\nUnknown command: ${stripAnsiBroad(trimmed.split(/\s+/)[0])}\r\nEnter :help for a list of commands.\r\n`);
            return;
        }
        const feedback = submissionFeedback(connection.send('text', [trimmed]));
        if (feedback) {
            write(feedback);
            commandSubmitted = false;
            return;
        }
        if (!censorInput) history.add(trimmed);
        if (!censorInput) writeSelf(trimmed);
        elements.input.select();
        commandSubmitted = true;
    });
    elements.input.addEventListener('input', () => {
        commandSubmitted = false;
        history.reset();
        history.findCompletions(elements.input.value);
        resizeInput();
        updateHint();
    });
    elements.input.addEventListener('scroll', () => {
        hint.scrollTop = elements.input.scrollTop;
        hint.scrollLeft = elements.input.scrollLeft;
    });
    // Caret moves (arrow keys, mouse, select-all) never fire `input`, so the
    // ghost would otherwise linger while the caret is mid-line — visible but
    // uncompletable, since acceptance requires the caret at the end. Refresh
    // on caret movement so display and ArrowRight/Tab stay in sync.
    elements.input.addEventListener('keyup', updateHint);
    elements.input.addEventListener('click', updateHint);
    elements.input.addEventListener('select', updateHint);
    // Typing anywhere outside an editable lands in the command input.
    // Capture phase: xterm.js stops keydown propagation inside the
    // terminal panes, so a bubble listener never sees those keys.
    // Stopping propagation keeps xterm from swallowing the keystroke;
    // the browser default then types it into the newly focused input.
    document.addEventListener('keydown', (event) => {
        if (!shouldFocusInputOnKeydown(event.key, event.target, elements.input, event.ctrlKey, event.altKey, event.metaKey)) return;
        event.stopPropagation();
        elements.input.focus();
    }, true);
    resizeInput();
    document.fonts?.ready.then(() => resizeInput());
}

function installResizeHandlers(): void {
    const resize = () => window.setTimeout(fitAndReportSize, 0);
    window.addEventListener('resize', resize);
    elements.divider.addEventListener('pointerdown', (event) => {
        event.preventDefault();
        const startX = event.clientX;
        const startWidth = elements.leftTerminal.getBoundingClientRect().width;
        const parentWidth = elements.leftTerminal.parentElement?.getBoundingClientRect().width ?? 1;
        const dividerWidth = elements.divider.getBoundingClientRect().width || 5;
        document.body.style.cursor = 'col-resize';
        document.body.style.userSelect = 'none';
        document.body.style.pointerEvents = 'none';
        elements.leftTerminal.style.pointerEvents = 'none';
        elements.rightTerminal.style.pointerEvents = 'none';
        const pointerId = event.pointerId;
        try {
            elements.divider.setPointerCapture(pointerId);
        } catch {
            // Mouse input and older browsers may not support capture; blur fallback covers them.
        }
        const move = (moveEvent: PointerEvent) => {
            const next = resizeWidth(startWidth, parentWidth, moveEvent.clientX - startX, dividerWidth);
            elements.leftTerminal.style.width = `${next}px`;
            leftFit.fit();
            rightFit.fit();
        };
        const stop = () => {
            window.removeEventListener('pointermove', move);
            window.removeEventListener('pointerup', stop);
            window.removeEventListener('pointercancel', stop);
            window.removeEventListener('blur', stop);
            try {
                if (elements.divider.hasPointerCapture(pointerId)) elements.divider.releasePointerCapture(pointerId);
            } catch {
                // Capture was never taken or already released.
            }
            document.body.style.cursor = '';
            document.body.style.userSelect = '';
            document.body.style.pointerEvents = '';
            elements.leftTerminal.style.pointerEvents = '';
            elements.rightTerminal.style.pointerEvents = '';
            saveDividerPosition();
            fitAndReportSize();
        };
        window.addEventListener('pointermove', move);
        window.addEventListener('pointerup', stop);
        window.addEventListener('pointercancel', stop);
        window.addEventListener('blur', stop);
    });
}

function usesSquareCells(): boolean {
    return (mapPayload ?? disconnectedMap)?.area !== 'maptext';
}

function fitMap(): void {
    right.options.squareCells = usesSquareCells();
    rightFit.fit();
}

function fitAndReportSize(): void {
    try {
        leftFit.fit();
        if (!elements.rightTerminal.hidden) fitMap();
    } catch {
        return;
    }
    updateLeftScrollbar();
    if (mapEnabled) renderMap();
    recordLayout();
    if (!connected) return;
    connection.send('term_size', [left.cols, left.rows]);
    if (mapEnabled) connection.send('map_size', [right.cols, Math.max(1, right.rows - 1)]);
}

function write(text: string): void {
    lastChunkEndedNewline = chunkEndsWithNewline(text);
    writer.enqueue(text);
    recorder.output('o', text);
}

function writeSelf(text: string): void {
    write(`\x1b[38;5;220m${stripAnsiBroad(text)}\x1b[0m\r\n`);
}

function handleMessage(message: WireMessage): void {
    switch (message.command) {
        case 'text':
            writeText(asString(message.args[0]));
            break;
        case 'restarting':
            // The server's handover is committed and it is about to stop:
            // hold reconnects (see notifyRestarting) instead of treating
            // the drop as a failure. Sessions die with the old process, so
            // the replacement greets back at the login prompt.
            connection.notifyRestarting();
            write('\r\n======== The server is restarting. Waiting for it to come back up...\r\n');
            break;
        case 'prompt':
            setPrompt(asString(message.args[0]));
            break;
        case 'logged_in':
            censorInput = false;
            fitAndReportSize();
            break;
        case 'screenreader':
            if (typeof message.args[0] === 'boolean') applyScreenReader(message.args[0], true);
            break;
        case 'map_enable':
            mapWanted = true;
            readerHidMap = screenReaderEnabled;
            setMapVisibility(!screenReaderEnabled);
            break;
        case 'map_disable':
            mapWanted = false;
            readerHidMap = false;
            setMapVisibility(false);
            fitAndReportSize();
            break;
        case 'get_map_size':
            if (mapEnabled) connection.send('map_size', [right.cols, Math.max(1, right.rows - 1)]);
            break;
        case 'map': {
            const previousBackground = mapPayload?.background;
            disconnectedMap = null;
            mapPayload = asMapPayload(message.args[0]);
            // A fresh map frame never carries the highlight itself, so a
            // background that arrived before its map used to be dropped when
            // the new payload replaced the old one (maze pathfind wins the
            // race against the move's map). Keep the live highlight across
            // map refreshes; only `unbackground` clears it.
            if (previousBackground) {
                mapPayload.background = mapPayload.background
                    ? mergeBackgrounds(previousBackground, mapPayload.background)
                    : previousBackground;
            }
            if (pendingBackground) {
                mapPayload.background = mergeBackgrounds(mapPayload.background, pendingBackground);
                pendingBackground = undefined;
            }
            const fonts = (document as unknown as { fonts?: { status?: string; ready?: Promise<void> } }).fonts;
            const fontsNotReady = !!fonts && fonts.status !== 'loaded';
            if (right.cols <= 0 || right.rows <= 0 || elements.rightTerminal.hidden || fontsNotReady) {
                requestAnimationFrame(() => {
                    fitAndReportSize();
                    if (mapEnabled && mapPayload) renderMap();
                });
                if (fontsNotReady && fonts?.ready) {
                    void fonts.ready.then(() => {
                        if (mapEnabled && mapPayload) fitAndReportSize();
                    });
                }
                break;
            }
            if (right.options.squareCells !== usesSquareCells()) fitAndReportSize();
            else renderMap();
            break;
        }
        case 'legend':
            if (mapPayload) {
                const legendData = message.args[0];
                if (typeof legendData === 'object' && legendData !== null && !Array.isArray(legendData)) {
                    const data = legendData as { area?: unknown; legend?: unknown; show_legend?: unknown };
                    mapPayload.legend = asLegend(data.legend);
                    if (typeof data.area === 'string') mapPayload.area = data.area;
                    if (typeof data.show_legend === 'boolean') mapPayload.show_legend = data.show_legend;
                } else {
                    mapPayload.legend = asLegend(legendData);
                }
                if (right.options.squareCells !== usesSquareCells()) fitAndReportSize();
                else renderMap();
            }
            break;
        case 'pos':
            if (mapPayload) {
                mapPayload.pos = asPosition(message.args[0]);
                if (typeof message.args[1] === 'string') mapPayload.symbol = message.args[1];
                renderMap();
            }
            break;
        case 'buffer':
            writeBuffer(message.args);
            break;
        case 'audio':
            playAudio(asString(message.args[0]));
            break;
        case 'audio_pause':
            audio?.pause();
            break;
        case 'player_commands':
            history.setPlayerCommands(Array.isArray(message.args[0])
                ? message.args[0].filter((value): value is string => typeof value === 'string')
                : []);
            break;
        case 'launch_draw':
            handleLaunchDraw(
                typeof message.args[0] === 'string' ? message.args[0] : undefined,
                message.args[1],
            );
            break;
        case 'background':
            applyBackground(message.args[0]);
            break;
        case 'unbackground':
            pendingBackground = undefined;
            if (mapPayload) {
                mapPayload.background = undefined;
                renderMap();
            }
            break;
        default:
            write(`\r\nUnknown server command: ${stripAnsiBroad(message.command)}\r\n`);
    }
}

function handleLaunchDraw(key: string | undefined, payload: unknown): void {
    const result = launchDraw(key, payload);
    if (result === 'opened') return;
    if (result === 'blocked') {
        // window.open fails outside a user gesture (server-push launches), so
        // the popup blocker — not the throttle — is what bites on every retry.
        // The local draw command is NOT the retry: it only reopens the last
        // stored grant with no fresh data. A real retry needs a fresh grant.
        write('\r\nPopup blocked. Click the "Open AtheriZ Draw in a new tab" link, or allow popups for this site and run mapedit again for a fresh editor.\r\n');
        return;
    }
    write('\r\nDraw launch throttled; the latest grant was saved. Wait a moment and run mapedit again.\r\n');
}

function writeText(text: string): void {
    // Erases a live prompt but never reprints it here: stamping the prompt
    // onto every text chunk seals one ">" per frame into scrollback (each
    // drain's final newline commits the live line to history). The stored
    // prompt is redrawn once per drain by redrawPrompt instead.
    write(formatTextOutput(text, left.cols, screenReaderEnabled, prompt, promptPrinted));
    promptPrinted = false;
}

// Redraws the stored server prompt on the live line after a drain, coalescing
// bursts: N text frames produce one prompt, not N, and a server `prompt`
// frame only updates the stored value plus its own redraw via setPrompt.
// Bypasses the writer queue on purpose: enqueueing here would re-arm the
// drain and loop. The queue is empty and no write is in flight at this point,
// so direct order is preserved.
function redrawPrompt(): void {
    if (promptPrinted || prompt.length === 0) return;
    const chunk = formatPrompt(prompt, prompt, false);
    try {
        left.write(chunk);
    } catch {
        return;
    }
    recorder.output('o', chunk);
    promptPrinted = true;
}

function setPrompt(value: string): void {
    const oldPrompt = prompt;
    prompt = value;
    write(formatPrompt(prompt, oldPrompt, promptPrinted));
    // The prompt stays on the live line: a lone prompt-only drain must not
    // take the committing-newline trailer (that seals ">" into scrollback
    // and drops the cursor a line — the CR after the first prompt).
    lastChunkEndedNewline = true;
    promptPrinted = true;
}

function writeBuffer(args: unknown[]): void {
    const chunks = args.filter((value): value is string => typeof value === 'string');
    for (const chunk of chunks) {
        lastChunkEndedNewline = chunkEndsWithNewline(chunk);
        writer.enqueue(chunk);
        recorder.output('o', chunk);
    }
}

function applyScreenReader(enabled: boolean, announce: boolean): void {
    screenReaderEnabled = enabled;
    left.options.screenReaderMode = enabled;
    right.options.screenReaderMode = enabled;
    if (enabled) {
        if (mapEnabled) readerHidMap = true;
        setMapVisibility(false);
        fitAndReportSize();
    } else if (readerHidMap) {
        readerHidMap = false;
        if (mapWanted) setMapVisibility(true);
    }
    try {
        window.localStorage.setItem('reader', String(enabled));
    } catch {
        // Storage is optional.
    }
    if (announce) write(screenReaderFeedback(enabled));
}

function handleInternalCommand(command: string): boolean {
    const [name, ...args] = command.trim().split(/\s+/);
    switch (name) {
        case ':fontsize': {
            const size = Number.parseInt(args[0] ?? '', 10);
            if (!Number.isFinite(size) || size < 6 || size > 72) return reportInvalidCommand(':fontsize <6-72>');
            left.options.fontSize = size;
            right.options.fontSize = size;
            safeSet('fontsize', String(size));
            fitAndReportSize();
            write(settingFeedback('fontsize', String(size)));
            return true;
        }
        case ':help':
            write(`\r\nAvailable commands:\r\n${internalCommandHelp.join('\r\n')}\r\n`);
            return true;
        case ':reader':
            if (!connected) {
                write('\r\nNot connected to server.\r\n');
                return true;
            }
            screenReaderEnabled = !screenReaderEnabled;
            applyScreenReader(screenReaderEnabled, false);
            if (!connection.send('screenreader', [screenReaderEnabled])) {
                screenReaderEnabled = !screenReaderEnabled;
                applyScreenReader(screenReaderEnabled, false);
                write('\r\nNot connected to server.\r\n');
            }
            return true;
        case ':glyphs': {
            const enabled = !leftCustomGlyphs;
            leftCustomGlyphs = enabled;
            setLeftCustomGlyphs(enabled);
            safeSet('glyphs', String(enabled));
            write(`\r\nCustom glyphs are ${enabled ? 'ON' : 'OFF'}.\r\n`);
            return true;
        }
        case ':contrast': {
            const contrast = Number.parseFloat(args[0] ?? '');
            if (!Number.isFinite(contrast) || contrast < 1 || contrast > 21) return reportInvalidCommand(':contrast <1-21>');
            left.options.minimumContrastRatio = contrast;
            right.options.minimumContrastRatio = contrast;
            safeSet('contrast', String(contrast));
            write(settingFeedback('contrast', String(contrast)));
            return true;
        }
        case ':scrollback': {
            const scrollback = Number.parseInt(args[0] ?? '', 10);
            if (!Number.isFinite(scrollback) || scrollback < 0 || scrollback > 100000) return reportInvalidCommand(':scrollback <0-100000>');
            left.options.scrollback = scrollback;
            right.options.scrollback = scrollback;
            safeSet('scrollback', String(scrollback));
            write(settingFeedback('scrollback', String(scrollback)));
            return true;
        }
        case ':fontfamily':
            if (!args[0]) return reportInvalidCommand(':fontfamily <family>');
            left.options.fontFamily = args.join(' ');
            safeSet('font', args.join(' '));
            fitAndReportSize();
            write(settingFeedback('fontfamily', args.join(' ')));
            return true;
        case ':save':
            saveTerminalHistory();
            return true;
        case ':record': {
            if (recorder.active) {
                write('\r\nRecording is already active.\r\n');
                return true;
            }
            const containerWidth = elements.leftTerminal.parentElement?.getBoundingClientRect().width ?? 0;
            const leftWidth = elements.leftTerminal.getBoundingClientRect().width;
            recorder.start(
                { cols: left.cols, rows: left.rows },
                { cols: right.cols, rows: right.rows },
                recordingDividerPct(mapEnabled, containerWidth, leftWidth),
                mapEnabled,
            );
            write('\r\nRecording started.\r\n');
            return true;
        }
        case ':stop': {
            const recording = recorder.stop();
            if (!recording) {
                write("\r\nRecording hasn't begun!\r\n");
            } else {
                downloadText('recording.cast', recording, 'application/json');
                write('\r\nRecording saved.\r\n');
            }
            return true;
        }
        case ':autosave':
            autosaveSetting = !autosaveSetting;
            safeSet('autosave', String(autosaveSetting));
            write(`\r\nAutosave is ${autosaveSetting ? 'ON' : 'OFF'}.\r\n`);
            return true;
        case ':reset':
            try {
                window.localStorage.clear();
            } catch {
                // Storage is optional.
            }
            history.clear();
            window.location.reload();
            return true;
        case ':draw':
            handleLaunchDraw(undefined, undefined);
            return true;
        default:
            return false;
    }
}

function reportInvalidCommand(help: string): true {
    write(`\r\nUsage: ${help}\r\n`);
    return true;
}

const internalCommandHelp = [
    ':help = This lists all available commands',
    ':fontsize <size> = Change font size. Default = 19',
    ':fontfamily <font> = Change font family. Default = "Fira Custom"',
    ':contrast <ratio> = Change minimum contrast ratio. Default = 1',
    ':reader = Toggle screen reader mode',
    ':glyphs = Toggle custom box-drawing glyphs',
    ':scrollback <rows> = Change terminal history size',
    ':save = Save terminal history',
    ':record = Start session recording',
    ':stop = Stop session recording',
    ':autosave = Toggle automatic history saving',
    ':reset = Reset client settings',
    ':draw = Open AtheriZ Draw with the last saved grant',
];

function saveTerminalHistory(): void {
    let output = '';
    for (let index = 0; index < left.buffer.active.length; index += 1) {
        output += `${left.buffer.active.getLine(index)?.translateToString() ?? ''}\n`;
    }
    downloadText('history.txt', output, 'text/plain');
    write('\r\nTerminal history saved.\r\n');
}

function downloadText(filename: string, value: string, type: string): void {
    const blob = new Blob([value], { type });
    const link = document.createElement('a');
    link.href = URL.createObjectURL(blob);
    link.download = filename;
    document.body.appendChild(link);
    link.click();
    setTimeout(() => {
        document.body.removeChild(link);
        URL.revokeObjectURL(link.href);
    }, 100);
}

function safeSet(key: string, value: string): void {
    try {
        window.localStorage.setItem(key, value);
    } catch {
        // Storage is optional.
    }
}

function clearMapTerminal(): void {
    right.scrollToBottom();
    right.write(MAP_CLEAR_SEQUENCE);
    recorder.output('r', MAP_CLEAR_SEQUENCE);
}

function renderMap(): void {
    const frame = mapPayload ?? disconnectedMap;
    if (!mapEnabled || !frame) return;
    clearMapTerminal();
    const compact = right.options.squareCells ? right.compactText.bind(right) : undefined;
    const output = renderMapText(frame, right.cols, right.rows, compact);
    right.write(output);
    recorder.output('r', output);
}

function playAudio(source: string): void {
    if (!source) return;
    audio ??= new Audio();
    void playAudioElement(audio, source);
}

function applyBackground(value: unknown): void {
    const background = parseBackground(value);
    if (!background) return;
    if (mapPayload) {
        mapPayload.background = mergeBackgrounds(mapPayload.background, background);
        renderMap();
    } else {
        pendingBackground = mergeBackgrounds(pendingBackground, background);
    }
}

function setMapVisibility(enabled: boolean): void {
    const changed = mapEnabled !== enabled;
    mapEnabled = enabled;
    const layout = mapLayout(enabled, readSetting(DIVIDER_POSITION_KEY, '50'));
    elements.rightTerminal.hidden = layout.rightHidden;
    elements.divider.hidden = layout.dividerHidden;
    elements.leftTerminal.style.width = layout.leftWidth;
    if (changed && recorder.active) recorder.layoutEvent(enabled ? 'show_right' : 'hide_right');
    if (enabled) {
        requestAnimationFrame(() => fitAndReportSize());
        const fonts = (document as unknown as { fonts?: { status?: string; ready?: Promise<void> } }).fonts;
        if (fonts && fonts.status !== 'loaded' && fonts.ready) {
            void fonts.ready.then(() => {
                if (mapEnabled && mapPayload) fitAndReportSize();
            });
        }
    }
}

function saveDividerPosition(): void {
    if (!mapEnabled) return;
    const parentWidth = elements.leftTerminal.parentElement?.getBoundingClientRect().width ?? 0;
    if (parentWidth <= 0) return;
    const percentage = (elements.leftTerminal.getBoundingClientRect().width / parentWidth) * 100;
    safeSet(DIVIDER_POSITION_KEY, percentage.toFixed(2));
}

function recordLayout(): void {
    if (!recorder.active) return;
    const parentWidth = elements.leftTerminal.parentElement?.getBoundingClientRect().width ?? 0;
    const dividerPct = parentWidth > 0
        ? (elements.leftTerminal.getBoundingClientRect().width / parentWidth) * 100
        : 50;
    const layout = JSON.stringify({
        left: { cols: left.cols, rows: left.rows },
        right: { cols: right.cols, rows: right.rows },
        divider_pct: Number(dividerPct.toFixed(2)),
        right_visible: mapEnabled,
    });
    if (layout !== lastRecordedLayout) {
        recorder.resize(JSON.parse(layout));
        lastRecordedLayout = layout;
    }
}

function installWebgl(terminal: Terminal, customGlyphs: boolean): (enabled: boolean) => void {
    let addon: WebglAddon | undefined;
    const attach = (): void => {
        if (addon) return;
        let next: WebglAddon;
        try {
            next = new WebglAddon({ customGlyphs });
        } catch {
            return;
        }
        addon = next;
        next.onContextLoss(() => {
            if (addon !== next) return;
            addon = undefined;
            next.dispose();
            window.setTimeout(attach, 0);
        });
        try {
            terminal.loadAddon(next);
        } catch {
            addon = undefined;
            next.dispose();
        }
    };
    attach();
    return enabled => {
        if (customGlyphs === enabled) return;
        customGlyphs = enabled;
        addon?.dispose();
        addon = undefined;
        attach();
    };
}
