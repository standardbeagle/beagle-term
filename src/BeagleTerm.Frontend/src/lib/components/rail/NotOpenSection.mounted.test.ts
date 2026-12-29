// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// "Not open here": ending a desktop from its row, and clearing out a group, through the real listing
// store, sequence and dialog words. Only the wire and the desktop store are stood in for.
//
// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const wire = vi.hoisted(() => ({
  previews: {} as Record<string, unknown>,
  results: {} as Record<string, unknown>,
  shutdowns: [] as { id: string; options: Record<string, unknown> }[],
  lists: 0,
  desktops: [] as unknown[],
  detached: [] as unknown[],
  toasts: [] as unknown[][]
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (type: string, p: { id: string }) => {
    if (type === 'desktop:list') { wire.lists++; return { ok: true, value: { status: 'ok', desktops: wire.desktops } }; }
    if (type === 'desktop:shutdownPreview') return { ok: true, value: wire.previews[p.id] };
    return { ok: false, error: { code: 'timeout', message: 'unexpected ' + type } };
  }
}));
vi.mock('$lib/stores/desktop.svelte', async () => {
  const { noteDesktopEdit } = await import('$lib/stores/desktop-edits');
  return {
    desktopStore: {
      desktops: [],
      get detachedDesktops() { return wire.detached; },
      attachOwnedDesktop: vi.fn(),
      shutdownDesktop: async (id: string, options: Record<string, unknown>) => {
        wire.shutdowns.push({ id, options });
        const said = wire.results[id];
        if (said && !options.forget) return said;
        noteDesktopEdit({ kind: 'gone', id });
        return { ok: true };
      }
    }
  };
});
vi.mock('$lib/stores/session-manager.svelte', () => ({ sessionManagerStore: { sessionManagers: new Map() } }));
vi.mock('$lib/stores/connection.svelte', () => ({ connectionStore: { getConnectionState: () => ({ state: 'connected' }) } }));
vi.mock('$lib/stores/pinned-hosts.svelte', () => ({ pinnedHosts: { start: () => {}, connections: () => {}, get: () => undefined, list: () => [{ key: KEY, uri: HOST, label: 'beagle-x', order: 0 }] } }));
vi.mock('$lib/stores/notifications.svelte', () => ({ notificationStore: { showToast: (...a: unknown[]) => wire.toasts.push(a) } }));
vi.mock('$lib/utils/connection-summary', () => ({
  hostLabelOf: (_k: string, l: string) => l, hostReconnect: () => ({ view: () => undefined }), performHostAct: vi.fn()
}));
vi.mock('$lib/utils/host-name', () => ({ hostLabelOf: (_k: string, l: string) => l }));

import { mount, unmount, flushSync } from 'svelte';
import NotOpenSection from './NotOpenSection.svelte';
import { hostDesktopsStore } from '$lib/stores/host-desktops.svelte';
import { desktopShutdowns } from '$lib/stores/desktop-shutdowns.svelte';
import { resetGoneDesktops } from '$lib/stores/desktop-edits';

const HOST = vi.hoisted(() => 'workspace://me@beagle-x:22');
const KEY = vi.hoisted(() => 'me@beagle-x:22');
const FAR = { key: 'me@beagle-y:22', label: 'beagle-y' };

const shell = { id: 'p', type: 'powershell', state: 'running' };
const row = (id: string, over: object = {}) => ({ id, name: id, detachedAt: '2026-12-14T00:00:00Z', processes: [shell], attachments: [], ...over });
const look = (work: unknown[] = [], detached = true) => ({ known: true, detached, work, editors: 0 });
const term = (id: string, host: unknown = null) => ({ id, kind: 'terminal', host });

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

beforeEach(() => {
  Object.assign(wire, { previews: {}, results: {}, shutdowns: [], lists: 0, desktops: [], detached: [], toasts: [] });
  resetGoneDesktops();
  hostDesktopsStore.reset();
  desktopShutdowns.reset();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

async function render(): Promise<HTMLElement> {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(NotOpenSection, { target: host, props: { collapsed: false } });
  flushSync();
  await vi.waitFor(() => expect(hostDesktopsStore.listings[KEY]?.status).toBe('ok'));
  flushSync();
  return host;
}

const rows = (el: HTMLElement) => [...el.querySelectorAll('.host-item')].map((n) => n.getAttribute('data-desktop-id'));
const button = (el: HTMLElement, label: string) => el.querySelector<HTMLButtonElement>(`button[aria-label="${label}"]`);
const question = () => vi.waitFor(() => { const q = desktopShutdowns.question; if (!q) throw new Error('no question'); return q; });

describe('NotOpenSection: shutting down', () => {
  it("ends a host's desktop from its row, never opened here, and the row goes without a new listing", async () => {
    wire.desktops = [row('web'), row('api')];
    wire.previews.web = look([term('p')]);
    const el = await render();
    const listed = wire.lists;
    button(el, 'Shut down web')!.click();
    expect((await question()).title).toBe('Shut down “web”?');
    desktopShutdowns.answer(true);
    await vi.waitFor(() => expect(rows(el)).toEqual(['api']));
    expect(wire.shutdowns).toEqual([{ id: 'web', options: { seen: ['p'], host: HOST } }]);
    expect(wire.lists).toBe(listed);
  });

  it('ends one that holds an agent chat', async () => {
    wire.desktops = [row('talk')];
    wire.previews.talk = look([{ id: 'c', kind: 'chat', host: null }]);
    const el = await render();
    button(el, 'Shut down talk')!.click();
    expect((await question()).lines).toEqual(['This ends 1 agent chat. It cannot be undone.']);
    desktopShutdowns.answer(true);
    await vi.waitFor(() => expect(rows(el)).toEqual([]));
  });

  it('ends an empty one at once', async () => {
    wire.desktops = [row('scratch', { processes: [] })];
    wire.previews.scratch = look();
    const el = await render();
    button(el, 'Shut down scratch')!.click();
    await vi.waitFor(() => expect(rows(el)).toEqual([]));
    expect(desktopShutdowns.question).toBeNull();
  });

  it('a kept desktop says why on its row', async () => {
    wire.desktops = [row('web')];
    wire.previews.web = look([term('far', FAR)]);
    wire.results.web = { ok: false, code: 'work-running', message: '', failures: [{ ...term('far', FAR), unreachable: true }] };
    const el = await render();
    button(el, 'Shut down web')!.click();
    await question();
    desktopShutdowns.answer(true);
    await vi.waitFor(() => expect(desktopShutdowns.question?.forgets).toBe(true));
    desktopShutdowns.answer(false);
    await vi.waitFor(() => expect(el.querySelector('[data-testid="shutdown-kept"]')?.textContent)
      .toBe("Not shut down. beagle-y can't be reached, so 1 terminal there can't be stopped."));
    expect(rows(el)).toEqual(['web']);
    expect(button(el, 'Shut down web')!.disabled).toBe(false);
  });

  it('clears out closed and empty desktops with one question, never one open with work on it', async () => {
    wire.desktops = [row('a'), row('b'), row('blank', { detachedAt: null, processes: [] }), row('busy', { detachedAt: null })];
    wire.previews = { a: look([term('1'), term('2')]), b: look([term('3')]), blank: look([], false) };
    const el = await render();
    button(el, 'Shut down closed desktops: 3 on beagle-x')!.click();
    expect((await question()).desktops).toEqual([
      { id: 'a', name: 'a', detail: '2 terminals' }, { id: 'b', name: 'b', detail: '1 terminal' },
      { id: 'blank', name: 'blank', detail: 'nothing running' }
    ]);
    desktopShutdowns.answer(true);
    await vi.waitFor(() => expect(rows(el)).toEqual(['busy']));
    expect(wire.toasts).toEqual([['Shut down 3 desktops', 'a, b, blank', 'success']]);
    expect(el.querySelector('[data-act="clear-out"]')).toBeNull();
  });

  it("a desktop a host lists is not repeated in Closed here; this computer's own are, with the same act", async () => {
    const closed = (id: string) => ({ id, name: id, detachedAt: '2026-12-14T00:00:00Z', processCount: 1 });
    wire.desktops = [row('web')];
    wire.detached = [closed('web'), closed('mine'), closed('other')];
    const el = await render();
    expect(rows(el)).toEqual(['web']);
    expect([...el.querySelectorAll('.detached-title')].map((n) => n.textContent)).toEqual(['mine', 'other']);
    expect(button(el, 'Shut down closed desktops: 2')).not.toBeNull();
  });

  it('the name a screen reader says holds the words on the button (WCAG 2.5.3)', async () => {
    wire.desktops = [row('a'), row('b')];
    const el = await render();
    const clearOut = el.querySelector('[data-act="clear-out"]')!;
    expect(clearOut.getAttribute('aria-label')).toContain(clearOut.textContent!.trim().replace('…', ''));
  });
});
