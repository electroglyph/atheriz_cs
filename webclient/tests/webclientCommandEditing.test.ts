// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest';

afterEach(() => vi.unstubAllGlobals());

it('keeps a recalled command when typing after submission', async () => {
    document.body.innerHTML = '<div id="left-terminal"></div><div id="divider"></div><div id="right-terminal" hidden></div><textarea id="input-box"></textarea>';
    vi.stubGlobal('matchMedia', () => ({ matches: false, addListener() {}, addEventListener() {} }));
    let socket!: WebSocket;
    vi.stubGlobal('WebSocket', class extends EventTarget {
        readyState = 1;
        constructor() { super(); socket = this as unknown as WebSocket; }
        send() {}
    });
    await import('../src/webclient/main');
    socket.onopen?.(new Event('open'));
    socket.onmessage?.(new MessageEvent('message', { data: '["logged_in",[],{}]' }));
    const input = document.querySelector<HTMLTextAreaElement>('#input-box')!;
    const key = (key: string) => input.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true }));
    input.value = 'look';
    input.dispatchEvent(new Event('input'));
    key('Enter');
    key('ArrowUp');
    expect(input.selectionStart).toBe(input.value.length);
    key(' ');
    expect(input.value).toBe('look');
});
