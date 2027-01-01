// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL panel against a typed snapshot; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { handlers, asked, answers } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  asked: [] as Array<{ type: string; payload: Record<string, unknown> }>,
  answers: {} as Record<string, () => Promise<unknown>>
}));
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  getConnectionStatus: () => 'connected',
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: (type: string, payload: Record<string, unknown>) => {
    asked.push({ type, payload });
    return (answers[type] ?? (async () => ({ ok: true, value: {} })))();
  }
}));

import { mount, unmount, tick, flushSync } from 'svelte';
import FleetPanel from './FleetPanel.svelte';
import { fixtureSnapshot } from './fleet-fixtures';
import { mergedCleanupStore } from '$lib/stores/merged-cleanup.svelte';
import type { HostMergedCleanup, MergedCleanupHost } from '$lib/types/merged-cleanup';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

const settle = async () => {
  for (let i = 0; i < 5; i++) {
    await new Promise((r) => setTimeout(r, 0));
    await tick();
  }
};
const q = <T extends HTMLElement>(sel: string): T => {
  const el = host!.querySelector<T>(sel);
  if (!el) throw new Error(`no ${sel}`);
  return el;
};
const acts = () => asked.filter((a) => a.type.startsWith('mergedCleanup:') && a.type !== 'mergedCleanup:list');

const HOUR = 3_600_000;
const reading = (over: Partial<HostMergedCleanup> = {}): HostMergedCleanup => ({
  supported: true, mode: 'auto', pinned: false, limit: 20, keepFiles: ['.env*'], keptDays: 90,
  counts: { due: 1, stays: 1, unproven: 1 },
  items: [
    { repository: '/work/app', branch: 'bl/one', tip: 'a1', worktree: '/work/wt/one', verdict: 'due', why: 'its work is merged and its item is over' },
    { repository: '/work/app', branch: 'old', tip: 'a2', verdict: 'unproven', why: 'nobody put down whose it is' },
    { repository: 'C:\\work\\site', branch: 'bl/two', tip: 'a3', worktree: 'C:\\wt\\two', verdict: 'stays', why: 'its item bl_2 is not over' }
  ],
  records: [
    { id: 'merged_1', repository: '/work/app', branch: 'bl/three', tip: 'a4', worktree: '/work/wt/three', pushed: true, why: '', at: Date.now() - HOUR, state: 'gone' },
    { id: 'merged_2', repository: '/work/app', branch: 'bl/four', tip: 'a5', pushed: false, why: '', at: Date.now() - HOUR, state: 'broughtBack' },
    { id: 'merged_4', repository: '/work/app', branch: 'bl/six', tip: 'a7', pushed: true, why: '', at: Date.now() - HOUR, state: 'broughtBack', notPushedBack: true },
    { id: 'merged_3', repository: '/work/app', branch: 'bl/five', tip: 'a6', pushed: false, why: '', at: Date.now() - HOUR, state: 'going' }
  ],
  ...over
});

/** The Fleet panel with these hosts. */
async function open(hosts: MergedCleanupHost[]) {
  answers['fleet:allocation'] = async () => ({ ok: true, value: fixtureSnapshot() });
  answers['fleet:status'] = async () => ({ ok: true, value: { leases: [] } });
  answers['mergedCleanup:list'] = async () => ({ ok: true, value: { hosts } });
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(FleetPanel as never, { target: host, props: { onClose: vi.fn() } }) as Record<string, unknown>;
  await settle();
}

beforeEach(() => {
  asked.length = 0;
  for (const k of Object.keys(answers)) delete answers[k];
  mergedCleanupStore.resetForTests();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  handlers.clear();
});

describe('Merged work in the Fleet panel', () => {
  it('switches one host, and shows what the daemon then says', async () => {
    const hosts: MergedCleanupHost[] = [
      { hostKey: 'local', label: 'this computer', result: reading() },
      { hostKey: 'wsl:box', label: 'box', result: reading() }
    ];
    await open(hosts);
    const mode = q<HTMLSelectElement>('[data-host="wsl:box"] [data-testid="merged-cleanup-mode"]');
    hosts[1] = { ...hosts[1], result: reading({ mode: 'off' }) };
    mode.value = 'off';
    mode.dispatchEvent(new Event('change', { bubbles: true }));
    await settle();
    expect(acts()).toEqual([{ type: 'mergedCleanup:setting', payload: { hostKey: 'wsl:box', mode: 'off' } }]);
    expect(q<HTMLSelectElement>('[data-host="wsl:box"] [data-testid="merged-cleanup-mode"]').value).toBe('off');
    expect(q<HTMLSelectElement>('[data-host="local"] [data-testid="merged-cleanup-mode"]').value).toBe('auto');
  });

  it('sends a limit that is one, and puts back what is none', async () => {
    await open([{ hostKey: 'local', label: 'this computer', result: reading() }]);
    const limit = q<HTMLInputElement>('[data-testid="merged-cleanup-limit"]');
    for (const [value, sent] of [['0', []], ['7', [{ type: 'mergedCleanup:setting', payload: { hostKey: 'local', limit: 7 } }]]] as const) {
      limit.value = value;
      limit.dispatchEvent(new Event('change', { bubbles: true }));
      await settle();
      expect(acts()).toEqual(sent);
      if (value === '0') expect(limit.value).toBe('20');
    }
  });

  it('says which go and why the others stay, and brings back only what is gone', async () => {
    await open([{ hostKey: 'local', label: 'this computer', result: reading() }]);
    expect([...host!.querySelectorAll('[data-testid="merged-cleanup-item"]')].map((g) => g.textContent?.replace(/\s+/g, ' ').trim())).toEqual([
      'bl/one app, goes next: its work is merged and its item is over',
      "old app, can't be told: nobody put down whose it is",
      'bl/two site, stays: its item bl_2 is not over'
    ]);
    const records = [...host!.querySelectorAll<HTMLElement>('[data-testid="merged-cleanup-record"]')];
    expect(records.map((r) => [r.dataset.state, !!r.querySelector('button')])).toEqual([['gone', true], ['broughtBack', false], ['broughtBack', true], ['going', false]]);
    records[0].querySelector('button')!.click();
    await settle();
    expect(acts()).toEqual([{ type: 'mergedCleanup:undo', payload: { hostKey: 'local', id: 'merged_1' } }]);
  });

  it('shows a refusal, and a setting that the environment holds', async () => {
    answers['mergedCleanup:undo'] = async () => ({ ok: false, error: { message: 'There is a branch of that name at another commit' } });
    await open([{ hostKey: 'local', label: 'this computer', result: reading({ pinned: true }) }]);
    expect(q<HTMLSelectElement>('[data-testid="merged-cleanup-mode"]').disabled).toBe(true);
    const back = q<HTMLButtonElement>('[data-testid="merged-cleanup-record"] button');
    back.click();
    flushSync();
    expect(back.disabled).toBe(true);
    await settle();
    expect(q('[data-testid="fleet-notice"]').textContent).toContain('at another commit');
  });

  it('names a host that can not say', async () => {
    await open([{ hostKey: 'wsl:old', label: 'old', error: "This host's session server is too old to say what it removes after a merge", unsupported: true }]);
    expect(q('[data-testid="merged-cleanup-host"]').textContent).toContain('too old');
  });
});
