// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL strip; force Svelte's client build (see file-editor.test.ts).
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

const { state, copied } = vi.hoisted(() => ({
  state: { box: 'git st' as string | null, answer: { text: '', withheld: false }, exited: (_: string) => {} },
  copied: [] as string[]
}));
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: (_type: string, handler: (payload: unknown) => void) => {
    state.exited = (processId) => handler({ processId });
    return () => {};
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
vi.mock('$lib/stores/process.svelte', () => ({
  processStore: { takeUnread: async () => ({ ok: true, value: state.answer }) }
}));
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: {
    commandBoxOf: () => (state.box === null ? null : { desktopId: 'd1', text: state.box }),
    setInputOf: (_id: string, value: string) => { state.box = value; }
  }
}));
vi.mock('$lib/stores/center-focus.svelte', () => ({ centerFocus: { request: vi.fn() } }));
vi.mock('$lib/utils/terminal-copy', () => ({ copyText: async (text: string) => { copied.push(text); return true; } }));

import { mount, unmount, tick } from 'svelte';
import UnreadTypingStrip from './UnreadTypingStrip.svelte';
import { unreadTyping } from '$lib/stores/unread-typing.svelte';

let host: HTMLElement;
let mounted: Record<string, unknown>;

const part = (id: string) => host.querySelector<HTMLElement>(`[data-testid="${id}"]`);
const settle = async () => {
  for (let i = 0; i < 3; i++) { await new Promise((r) => setTimeout(r, 0)); await tick(); }
};
async function ended(text: string, withheld = false) {
  state.answer = { text, withheld };
  unreadTyping.noteTyped({ executionId: 'e1', processId: 'p1', ownerProcessId: 'shell', program: 'sleep' });
  unreadTyping.ended('p1', true);
  await settle();
}

beforeEach(() => {
  unreadTyping.reset();
  state.box = 'git st';
  copied.length = 0;
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(UnreadTypingStrip as never, { target: host, props: { executionId: 'e1' } }) as Record<string, unknown>;
});
afterEach(async () => { await unmount(mounted); host.remove(); });

describe('UnreadTypingStrip', () => {
  it('shows nothing until there is something to tell', () => {
    expect(part('unread-typing')).toBeNull();
  });

  it('offers the text, puts it in the box and goes', async () => {
    await ended('one\ntwo\n');
    expect(part('unread-typing')!.textContent).toContain('Not read by sleep: one ⏎ two');
    part('unread-typing-put')!.click();
    await settle();
    expect(state.box).toBe('git st one\ntwo');
    expect(part('unread-typing')).toBeNull();
  });

  it('copies the lines as they were typed', async () => {
    await ended('one\ntwo\n');
    part('unread-typing-copy')!.click();
    await settle();
    expect(copied).toEqual(['one\ntwo']);
    expect(part('unread-typing-copy')!.textContent).toBe('Copied');
  });

  it('tells of withheld typing with nothing but a close button', async () => {
    await ended('', true);
    expect(part('unread-typing')!.textContent!.trim().replace(/\s+/g, ' ')).toBe('Some typing was not read ×');
    expect(part('unread-typing-put')).toBeNull();
    expect(part('unread-typing-copy')).toBeNull();
    part('unread-typing-close')!.click();
    await settle();
    expect(part('unread-typing')).toBeNull();
  });

  it('has no "Put in command box" where the pane has none', async () => {
    state.box = null;
    await ended('ls\n');
    expect(part('unread-typing-put')).toBeNull();
    expect(part('unread-typing-copy')).not.toBeNull();
  });
});
