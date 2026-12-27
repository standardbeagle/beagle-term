// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

// Mounts the real note; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});
const wire = vi.hoisted(() => ({ connected: true, sent: [] as string[] }));
vi.mock('$lib/stores/messages', () => ({
  on: () => () => {}, send: vi.fn(), onConnectionChange: () => () => {}, discardQueued: () => {},
  getConnectionStatus: () => (wire.connected ? 'connected' : 'disconnected')
}));
vi.mock('$lib/stores/rpc', () => ({ tryRequest: () => new Promise(() => {}) }));
vi.mock('$lib/stores/process.svelte', () => ({
  processStore: { getProcess: () => undefined, sendInput: (_p: string, data: string) => { wire.sent.push(data); return `c${wire.sent.length}`; } }
}));
vi.mock('$lib/stores/process-activity.svelte', () => ({ processActivity: { get: () => ({ agent: 'claude' }) } }));
vi.mock('$lib/stores/unread-typing.svelte', () => ({ TYPIST: 'page', unreadTyping: { kept: () => {} } }));

import { flushSync, mount, tick, unmount } from 'svelte';
import { typingQueues } from '$lib/stores/typing-queues.svelte';
import TypingNote from './TypingNote.svelte';

let host: HTMLElement;
let mounted: Record<string, unknown>;
const el = (id: string) => document.querySelector<HTMLElement>(`[data-testid="${id}"]`);

/** Esc in the terminal, and whether its program would have got it. */
function esc(): boolean {
  let reached = false;
  const terminal = host.querySelector('input')!;
  terminal.onkeydown = () => { reached = true; };
  terminal.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
  flushSync();
  return reached;
}
async function later(ms: number) {
  vi.advanceTimersByTime(ms);
  flushSync();
  await tick();
  flushSync();
}

describe('the note of typing that has not arrived', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    [wire.connected, wire.sent] = [true, []];
    typingQueues.reset();
    host = document.body.appendChild(document.createElement('div'));
    host.appendChild(document.createElement('input'));
    mounted = mount(TypingNote, { target: host, props: { processId: 'p1' } });
  });
  afterEach(async () => {
    await unmount(mounted);
    host.remove();
    vi.useRealTimers();
  });

  it('Esc closes the card the user opened, and the next one is the program\u2019s', async () => {
    typingQueues.type('p1', 'hello');
    expect(el('typing-note')).toBeNull();
    await later(400);
    expect(el('typing-note')!.textContent).toContain('5 keys');
    el('typing-note')!.click();
    flushSync();
    expect(el('typing-panel')).not.toBeNull();
    expect(esc()).toBe(false);
    expect(el('typing-panel')).toBeNull();
    expect(esc()).toBe(true);
  });

  it('a question that came by itself leaves every key to the terminal', async () => {
    typingQueues.type('p1', 'x');
    typingQueues.refused({ error: 'lost', code: 'delivery-uncertain', correlationId: `c${wire.sent.length}` });
    await later(400);
    expect(el('typing-note')!.dataset.state).toBe('asking');
    expect(el('typing-panel')).not.toBeNull();
    expect(esc()).toBe(true);
    expect(el('typing-panel')).not.toBeNull();
  });

  it('Show letters shows what is there, and counts what is typed after that', async () => {
    typingQueues.type('p1', 'hello');
    await later(400);
    el('typing-note')!.click();
    flushSync();
    expect(el('typing-text')!.textContent).toBe('(5 keys)');
    el('typing-reveal')!.click();
    flushSync();
    expect(el('typing-text')!.textContent).toBe('hello');
    expect(el('typing-reveal')!.getAttribute('aria-pressed')).toBe('true');
    typingQueues.type('p1', 'hunter2');
    await later(100);
    expect(el('typing-text')!.textContent).toBe('hello(7 keys)');
    typingQueues.shown('p1', { run: 0, through: 0, shows: 'hidden', place: null }, '');
    await later(100);
    expect(el('typing-text')!.textContent).toBe('(12 keys)');
    expect(el('typing-reveal')).toBeNull();
  });

  it('text being changed leaves the screen once the program hides what is typed', async () => {
    const shows = (s: 'box' | 'hidden') => typingQueues.shown('p1', { run: 0, through: 0, shows: s, place: '7.runs' }, '');
    typingQueues.type('p1', 'a');
    shows('box');
    wire.connected = false;
    typingQueues.type('p1', 'hunter2');
    await later(400);
    el('typing-note')!.click();
    flushSync();
    el('typing-edit-start')!.click();
    await later(100);
    expect((el('typing-edit') as HTMLTextAreaElement).value).toBe('hunter2');
    shows('hidden');
    await later(100);
    expect(el('typing-edit')).toBeNull();
    expect(host.textContent).not.toContain('hunter2');
    expect(wire.sent).toEqual(['a']);
  });

  it('what Ctrl+C threw away comes back once, and nothing of it goes out', async () => {
    typingQueues.type('p1', 'a');
    typingQueues.shown('p1', { run: 0, through: 0, shows: 'box', place: '7.runs' }, '');
    wire.connected = false;
    typingQueues.type('p1', ' long prompt');
    typingQueues.type('p1', '\x03');
    await later(400);
    el('typing-undo')!.click();
    flushSync();
    expect(el('typing-text')!.textContent).toContain(' long prompt');
    expect(el('typing-undo')).toBeNull();
    expect(wire.sent).toEqual(['a']);
  });
});
