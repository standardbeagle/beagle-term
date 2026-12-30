// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL components; force Svelte's client build (see file-editor.test.ts).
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
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(), on: () => () => {}, getConnectionStatus: () => 'connected', onConnectionChange: () => () => {}, discardQueued: () => {}
}));
const world = vi.hoisted(() => ({
  hosts: {} as Record<string, unknown>, asked: [] as Array<{ type: string; payload: Record<string, unknown> }>, refuse: null as string | null, branches: [] as unknown[]
}));
vi.mock('$lib/stores/backlog.svelte', () => ({ backlogStore: { host: (h: string) => world.hosts[h] ?? null } }));
vi.mock('$lib/stores/host-routes', () => ({ hostRoutes: { reaches: () => true, idOf: (h: string) => h } }));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (type: string, payload: Record<string, unknown>) => {
    world.asked.push({ type, payload });
    if (type === 'backlog:branches') return { ok: true, value: { branches: world.branches } };
    return world.refuse ? { ok: false, error: new Error(world.refuse) } : { ok: true, value: {} };
  }
}));

import axe from 'axe-core';
import { flushSync, mount, tick, unmount } from 'svelte';
import LeftoverBranches from './LeftoverBranches.svelte';
import { branchesStore } from '$lib/stores/branches.svelte';
import { planAccess } from '$lib/stores/plan-access.svelte';

const NOW = Date.UTC(2026, 11, 27, 12);
const left = { name: 'bl/one', tip: 'abc', standing: 'leftover', commits: 2, uncommitted: 1, changedAt: NOW - 2 * 86_400_000, by: 'Fix login', requestTold: true, request: { number: 7, state: 'closed' } };
const busy = { name: 'bl/two', tip: 'def', standing: 'at-work', commits: 1, uncommitted: 0, requestTold: true, request: null };

let host: HTMLElement;
let page: Record<string, unknown> | null = null;
const all = (q: string) => [...host.querySelectorAll<HTMLElement>(q)];
const words = (e?: Element | null) => e?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
const button = (name: string) => all('button').find((b) => (b.getAttribute('aria-label') ?? words(b)) === name) as HTMLButtonElement | undefined;
async function settle() { for (let i = 0; i < 5; i++) { await new Promise((r) => setTimeout(r)); flushSync(); await tick(); } }
async function show(counts: unknown = [{ project: 'p', name: 'app', notOnMain: 2, leftovers: 1 }], items: Record<string, unknown> = {}) {
  world.hosts = { local: { branches: counts, items } };
  page = mount(LeftoverBranches, { target: host, props: { queues: [{ hostKey: 'local', project: 'p' }], now: NOW } });
  await settle();
}

beforeEach(() => {
  host = document.body.appendChild(document.createElement('div'));
  Object.assign(world, { asked: [], refuse: null, branches: [left, busy] });
});
afterEach(async () => {
  if (page) await unmount(page);
  page = null;
  planAccess.reset();
  branchesStore.reset();
  host.remove();
});

describe('the branches that are not on main', () => {
  it('say what is on each, why nothing new starts, and offer nothing for one an agent works on', async () => {
    await show();
    expect(words(host.querySelector('.sec'))).toBe('Not on main2 branches, 1 left over');
    expect(words(host.querySelector('[data-testid="branches-hold"]'))).toContain('Nothing new starts in this project until it is merged or dropped');
    expect(all('[data-testid="branch"]').map((b) => words(b.querySelector('small')))).toEqual([
      'Left over. 2 commits, 1 file not committed, #7 closed, changed 2 days ago, by Fix login', 'Being worked on. 1 commit']);
    expect(button('Merge bl/two')).toBeUndefined();
    expect((await axe.run(host, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false } } })).violations).toEqual([]);
  });

  it('names the branch the work is for, where that is not main', async () => {
    world.branches = [{ ...left, target: 'trial' }, busy];
    await show();
    expect(words(host.querySelector('.sec'))).toBe('Not merged2 branches, 1 left over');
    expect(all('[data-testid="branch"]').map((b) => words(b.querySelector('small')))).toEqual([
      'Left over. 2 commits, 1 file not committed, not on trial, #7 closed, changed 2 days ago, by Fix login', 'Being worked on. 1 commit']);
  });

  it('are not asked for where all is on main, or the host follows none', async () => {
    await show([]);
    expect(host.querySelector('section')).toBeNull();
    await unmount(page!);
    await show(null);
    expect(host.querySelector('section')).toBeNull();
    expect(world.asked).toEqual([]);
  });

  it('are dropped only with a reason, and a refusal keeps what was written', async () => {
    await show();
    button('Drop bl/one')!.click();
    await settle();
    expect(button('Drop it')!.disabled).toBe(true);
    const input = host.querySelector('input')!;
    expect(document.activeElement).toBe(input);
    input.value = 'main has it';
    input.dispatchEvent(new Event('input', { bubbles: true }));
    flushSync();
    world.refuse = 'The branch has moved on since you looked at it';
    button('Drop it')!.click();
    await settle();
    expect(words(host.querySelector('[role="alert"]'))).toBe(world.refuse);
    expect(host.querySelector('input')!.value).toBe('main has it');
    world.refuse = null;
    button('Drop it')!.click();
    await settle();
    expect(world.asked.filter((a) => a.type === 'backlog:dropBranch').at(-1)!.payload).toEqual({ sessionManagerId: 'local', project: 'p', branch: 'bl/one', tip: 'abc', reason: 'main has it' });
    expect(host.querySelector('input')).toBeNull();
  });

  it('are given to one agent all together, and that is not offered twice', async () => {
    await show();
    world.refuse = 'No old branch is left over in this project';
    button('Settle them all')!.click();
    await settle();
    expect(words(host.querySelector('[role="alert"]'))).toBe(world.refuse);
    expect(world.asked.filter((a) => a.type === 'backlog:settleBranches').map((a) => a.payload)).toEqual([{ sessionManagerId: 'local', project: 'p' }]);
    const again = async (item: Record<string, unknown>) => { await unmount(page!); await show(undefined, { a: { settlesBranches: true, project: 'p', state: 'queued', ...item } }); };
    await again({});
    expect(button('Settle them all')).toBeUndefined();
    expect(host.querySelector('[data-testid="branches-being-settled"]')).not.toBeNull();
    await again({ state: 'finished' });
    expect(button('Settle them all')).toBeDefined();
    await again({ project: 'other' });
    expect(button('Settle them all')).toBeDefined();
    await unmount(page!);
    await show([{ project: 'p', name: 'app', notOnMain: 2, leftovers: 0 }]);
    expect(button('Settle them all')).toBeUndefined();
  });

  it('can be looked at from a paired device, and not merged or dropped', async () => {
    planAccess.ofDevice(true);
    await show();
    expect(all('[data-testid="branch"]')).toHaveLength(2);
    expect(all('button')).toEqual([]);
  });
});
