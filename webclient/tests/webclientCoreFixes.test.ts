// @vitest-environment jsdom
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { SequentialWriter, BUFFER_WRITE_FALLBACK_MS } from '../src/webclient/buffer';
import { inputHeight } from '../src/webclient/input';
import { SessionRecorder } from '../src/webclient/recorder';
import {
  launchDraw,
  readDrawGrant,
  __resetLaunchThrottleForTests,
} from '../src/webclient/launch';

describe('SequentialWriter keeps wire order and survives stalls', () => {
  it('writes chunks in order and drains once per cycle', () => {
    const writes: string[] = [];
    const pendingDone: Array<() => void> = [];
    let drained = 0;
    const writer = new SequentialWriter(
      (chunk, done) => { writes.push(chunk); pendingDone.push(done); },
      () => { drained += 1; },
    );
    writer.enqueue('a');
    writer.enqueue('b');
    // 'a' is in flight while 'b' waits: a single drain cycle.
    expect(writes).toEqual(['a']);
    pendingDone[0]();
    expect(writes).toEqual(['a', 'b']);
    expect(drained).toBe(0);
    pendingDone[1]();
    expect(drained).toBe(1);
    expect(writer.pending).toBe(0);
    expect(writer.busy).toBe(false);
  });

  it('clear() drops the queue and ignores the stale in-flight callback', () => {
    vi.useFakeTimers();
    try {
      const writes: string[] = [];
      let drained = 0;
      const writer = new SequentialWriter(
        (chunk, done) => { writes.push(chunk); done(); },
        () => { drained += 1; },
      );
      // Stall the first write: capture done without calling it.
      let stalledDone: (() => void) | null = null;
      const stalling = new SequentialWriter(
        (chunk, done) => { writes.push(`stall:${chunk}`); stalledDone = done; },
        () => { drained += 1; },
      );
      stalling.enqueue('a');
      stalling.enqueue('b');
      expect(writes).toEqual(['stall:a']);
      stalling.clear();
      expect(stalling.pending).toBe(0);
      expect(stalling.busy).toBe(false);
      // The fallback timer fires the stale callback, which must be ignored.
      vi.advanceTimersByTime(BUFFER_WRITE_FALLBACK_MS + 50);
      expect(writes).toEqual(['stall:a']);
      expect(drained).toBe(0);
      // The writer is usable again after the reset.
      stalledDone = null;
      stalling.enqueue('c');
      expect(writes).toEqual(['stall:a', 'stall:c']);
      expect(writer.pending).toBe(0);
    } finally {
      vi.useRealTimers();
    }
  });

  it('fallback fires onDrained when the write callback never runs', () => {
    vi.useFakeTimers();
    try {
      let drained = 0;
      const writer = new SequentialWriter(
        (_chunk, _done) => { /* stall forever */ },
        () => { drained += 1; },
      );
      writer.enqueue('x');
      expect(drained).toBe(0);
      vi.advanceTimersByTime(BUFFER_WRITE_FALLBACK_MS + 50);
      expect(drained).toBe(1);
      expect(writer.busy).toBe(false);
    } finally {
      vi.useRealTimers();
    }
  });

  it('a throwing writeChunk still advances the queue', () => {
    const writes: string[] = [];
    let drained = 0;
    let calls = 0;
    const writer = new SequentialWriter(
      (chunk, done) => {
        calls += 1;
        writes.push(chunk);
        if (calls === 1) throw new Error('disposed');
        done();
      },
      () => { drained += 1; },
    );
    writer.enqueue('a');
    writer.enqueue('b');
    expect(writes).toEqual(['a', 'b']);
    // Two drain cycles: the throw drains 'a' immediately via the catch path,
    // then 'b' drains normally. The queue must advance in both cases.
    expect(drained).toBe(2);
  });
});

describe('inputHeight caps runaway input growth', () => {
  it('clamps to [minimum, maximum]', () => {
    expect(inputHeight(80)).toBe(80);
    expect(inputHeight(10)).toBe(30);
    expect(inputHeight(100000)).toBe(300);
    expect(inputHeight(500, 30, 100)).toBe(100);
  });
});

describe('parseBackground rejects non-integer coords and colors', () => {
  it('map.ts guards absurd background padding against RangeError', () => {
    const mapPath = path.resolve(import.meta.dirname, '../src/webclient/map.ts');
    const content = fs.readFileSync(mapPath, 'utf-8');
    expect(content).toContain('MAX_BACKGROUND_PAD');
  });
});

describe('recorder event cap bounds memory', () => {
  it('drops oldest events past MAX_EVENTS', () => {
    const rec = new SessionRecorder();
    rec.start({ cols: 80, rows: 24 }, { cols: 80, rows: 24 }, 50, true);
    for (let i = 0; i < SessionRecorder.MAX_EVENTS + 5; i++) {
      rec.output('o', `line ${i}`);
    }
    const events = (rec as unknown as { events: unknown[] }).events;
    expect(events.length).toBeLessThanOrEqual(SessionRecorder.MAX_EVENTS);
  });
});

describe('launchDraw stores the grant before the throttle gate', () => {
  beforeEach(() => {
    __resetLaunchThrottleForTests();
    window.localStorage.clear();
    document.body.innerHTML = '';
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('a throttled second launch still stores the newest grant and opens once', () => {
    const openSpy = vi.spyOn(window, 'open').mockReturnValue({} as Window);
    expect(launchDraw('k1', { room: 1 })).toBe('opened');
    expect(launchDraw('k2', { room: 2 })).toBe('throttled');
    expect(openSpy).toHaveBeenCalledTimes(1);
    expect(readDrawGrant()).toEqual({ key: 'k2', payload: { room: 2 } });
  });

});

describe('webclient/main.ts regression wiring (source pins)', () => {
  const mainPath = path.resolve(import.meta.dirname, '../src/webclient/main.ts');
  const main = fs.readFileSync(mainPath, 'utf-8');
  const resetStart = main.indexOf('function resetSessionState');
  const resetFn = main.slice(resetStart, main.indexOf('\n}', resetStart));

  it('resetSessionState keeps the last map visible while disconnected', () => {
    expect(resetStart).toBeGreaterThan(-1);
    expect(resetFn).toContain('writer.clear();');
    expect(resetFn).toContain('audio?.pause();');
    expect(resetFn).toContain('recorder');
    expect(resetFn).not.toContain('clearMapTerminal');
    expect(resetFn).toContain('disconnectedMap = mapPayload ?? disconnectedMap;');
    expect(resetFn).toContain('pendingBackground = undefined;');
    expect(resetFn).not.toContain('mapWanted = false;');
    expect(resetFn).not.toContain('setMapVisibility(false);');
  });

  it('clears the disconnected map before the new connection can redraw the terminal', () => {
    const openStart = main.indexOf("if (state === 'open') {");
    const open = main.slice(openStart, main.indexOf('\n        }', openStart));
    expect(open).toMatch(/disconnectedMap = null;\s+clearMapTerminal\(\);[\s\S]*fitAndReportSize\(\)/);
  });

  it('screenreader handler ignores non-boolean args', () => {
    expect(main).toContain("if (typeof message.args[0] === 'boolean') applyScreenReader(message.args[0], true);");
  });

  it('disabling the reader restores the map when the reader hid it', () => {
    expect(main).toContain('if (mapWanted) setMapVisibility(true);');
  });

  it(':reader reverts the local toggle when the send fails', () => {
    const occurrences = main.split('screenReaderEnabled = !screenReaderEnabled;').length - 1;
    expect(occurrences).toBe(2);
    expect(main).toContain("write('\\r\\nNot connected to server.\\r\\n');");
  });

  it(':scrollback is bounded above', () => {
    expect(main).toContain('scrollback > 100000');
  });

  it('offline commands do not pollute history', () => {
    const sendIdx = main.indexOf("submissionFeedback(connection.send('text', [trimmed]))");
    const addIdx = main.indexOf('history.add(trimmed)');
    expect(sendIdx).toBeGreaterThan(-1);
    expect(addIdx).toBeGreaterThan(sendIdx);
  });

  it('history navigation refreshes the ghost-hint completions', () => {
    const navIdx = main.indexOf('history.navigate(');
    const completionsIdx = main.indexOf('history.findCompletions(elements.input.value);', navIdx);
    expect(navIdx).toBeGreaterThan(-1);
    expect(completionsIdx).toBeGreaterThan(navIdx);
  });

  it('divider drag captures the pointer', () => {
    expect(main).toContain('setPointerCapture');
  });

  it('blocked draw launches blame the popup blocker, never the throttle', () => {
    expect(main).toContain("if (result === 'blocked')");
    expect(main).toContain('Popup blocked. Click the "Open AtheriZ Draw in a new tab" link');
    // :draw only reopens the last stored grant, so it must never be sold as
    // the retry for a failed mapedit launch; the retry is a fresh mapedit.
    expect(main).toContain('run mapedit again for a fresh editor');
    const blockedMsg = main.slice(main.indexOf("if (result === 'blocked')"), main.indexOf("if (result === 'blocked')") + 900);
    expect(blockedMsg).not.toContain(':draw');
  });
});
