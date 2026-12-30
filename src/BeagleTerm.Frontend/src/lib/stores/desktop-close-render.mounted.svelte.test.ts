// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

// Draws with the real stores; force Svelte's client build (see file-editor.test.ts).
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

const { handlers, listed } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  /** The folder listings the page asked for and has no answer to yet. */
  listed: [] as Array<Record<string, unknown>>
}));
vi.mock('$lib/stores/messages', () => ({
  send: (type: string, payload: Record<string, unknown>) => { if (type === 'filetree:list') listed.push(payload); },
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  },
  onConnectionChange: () => () => {},
  getConnectionStatus: () => 'connected',
  discardQueued: () => false
}));
vi.mock('$lib/stores/capabilities.svelte', () => ({ capabilityRegistry: { isAvailable: () => true } }));

import { flushSync, mount, tick, unmount } from 'svelte';
import Fixture, { view } from './desktop-close-render.fixture.svelte';
import { desktopStore } from './desktop.svelte';
import { fileTreeStore } from './filetree.svelte';

let host: HTMLElement;
let mounted: Record<string, unknown>;
let warn: ReturnType<typeof vi.spyOn>;

async function settle() {
  for (let i = 0; i < 5; i++) { await tick(); await Promise.resolve(); }
}

/** Answers every folder listing asked for so far. */
async function answerLists(error: string | null) {
  await settle();
  for (const { correlationId, sessionManagerId, path } of listed.splice(0)) {
    const entries = error ? [] : [{ name: 'a.txt', path: `${path}/a.txt`, kind: 'file', size: 1, mtime: '' }];
    handlers.get('filetree:listResult')?.forEach((h) => h({ correlationId, sessionManagerId, path, entries, truncated: false, error }));
  }
  await settle();
}

const shown = () => [...host.querySelectorAll('.desktop-content:not(.hidden)')].map((el) => el.getAttribute('data-desktop-id'));
/** Svelte's word that a `flushSync` ran inside an update that was still being drawn. */
const nestedFlushes = () => warn.mock.calls.filter((call: unknown[]) => call.some((a) => String(a).includes('flush_sync_ignored')));

beforeEach(() => {
  warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
  view.fileTree = true;
  fileTreeStore.initialize();
  host = document.body.appendChild(document.createElement('div'));
  mounted = mount(Fixture, { target: host });
  for (const id of ['d1', 'd2', 'd3']) desktopStore.createDesktop(id, undefined, { id });
});

afterEach(async () => {
  await unmount(mounted);
  host.remove();
  fileTreeStore.cleanup();
  listed.length = 0;
  warn.mockRestore();
});

/**
 * A file tree that goes away with its desktop tells its store. When the store forced an update (`flushSync`) there, inside the
 * update that was removing the desktop, the other desktops missed their part of it: the one that came to the front stayed
 * `hidden`, and the window was empty until another desktop was brought forward.
 */
describe.each([
  ['listed its folder', null],
  ['could not list its folder', 'refused']
])('desktops whose file tree %s', (_, error) => {
  it('closed one after the other, always leave the active one on screen', async () => {
    await answerLists(error);
    expect(shown()).toEqual(['d3']);

    desktopStore.closeDesktop('d3');
    expect(shown()).toEqual(['d2']);
    desktopStore.closeDesktop('d2');
    expect(shown()).toEqual(['d1']);
    expect(desktopStore.activeDesktopId).toBe('d1');
    expect(nestedFlushes()).toEqual([]);
  });

  it('all lose the tree when it is switched off', async () => {
    await answerLists(error);
    expect(host.querySelectorAll('.filetree-panel')).toHaveLength(3);

    flushSync(() => { view.fileTree = false; });
    expect(host.querySelectorAll('.filetree-panel')).toHaveLength(0);
    expect(nestedFlushes()).toEqual([]);
  });
});
