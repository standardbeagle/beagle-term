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
import FleetStats from './FleetStats.svelte';
import { fixtureSnapshot } from './fleet-fixtures';
import { diskCleanupStore } from '$lib/stores/disk-cleanup.svelte';
import type { DiskCleanupHost, HostDiskCleanup } from '$lib/types/disk-cleanup';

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
const acts = () => asked.filter((a) => a.type.startsWith('cleanup:') && a.type !== 'cleanup:list');

const HOUR = 3_600_000;
const reading = (over: Partial<HostDiskCleanup> = {}): HostDiskCleanup => ({
  supported: true, goesOn: false, mode: 'report', pinned: false, limit: 20, originalHours: 12,
  counts: { due: 30, stays: 1, unproven: 1 }, dueBytes: 3 * 1048576,
  items: [
    { kind: 'folder', path: '/work/t/run-1', verdict: 'due', why: 'the run that made it ended', bytes: 1048576 },
    { kind: 'folder', path: '/work/t/odd', verdict: 'unproven', why: 'its files can not be read', bytes: 0 },
    { kind: 'transcript', path: '/c/projects/p/one.jsonl', verdict: 'stays', why: 'a chat has it open', bytes: 0 }
  ],
  records: [
    { id: 'r1', kind: 'folder', path: '/work/t/gone', state: 'freed', at: Date.now() - HOUR, changedAt: Date.now() - HOUR, why: '', bytes: 5 },
    { id: 'r2', kind: 'transcript', path: '/c/projects/p/two.jsonl', state: 'trimmed', at: Date.now() - HOUR, changedAt: Date.now() - HOUR, why: '', bytes: 9 }
  ],
  freed: 0, hours: [], ...over
});

/** The Fleet panel with these hosts, and what each act is answered. */
async function open(hosts: DiskCleanupHost[]) {
  answers['fleet:allocation'] = async () => ({ ok: true, value: fixtureSnapshot() });
  answers['fleet:status'] = async () => ({ ok: true, value: { leases: [] } });
  answers['cleanup:list'] = async () => ({ ok: true, value: { hosts } });
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(FleetPanel as never, { target: host, props: { onClose: vi.fn() } }) as Record<string, unknown>;
  await settle();
}

beforeEach(() => {
  asked.length = 0;
  for (const k of Object.keys(answers)) delete answers[k];
  diskCleanupStore.resetForTests();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  handlers.clear();
});

describe('Disk clean-up in the Fleet panel', () => {
  it('switches one host, and shows what the daemon then says', async () => {
    const hosts: DiskCleanupHost[] = [
      { hostKey: 'local', label: 'this computer', result: reading() },
      { hostKey: 'wsl:box', label: 'box', result: reading({ mode: 'off' }) }
    ];
    await open(hosts);
    const mode = q<HTMLSelectElement>('[data-host="wsl:box"] [data-testid="disk-cleanup-mode"]');
    expect(mode.value).toBe('off');
    hosts[1] = { ...hosts[1], result: reading({ mode: 'auto' }) };
    mode.value = 'auto';
    mode.dispatchEvent(new Event('change', { bubbles: true }));
    await settle();
    expect(acts()).toEqual([{ type: 'cleanup:setting', payload: { hostKey: 'wsl:box', mode: 'auto' } }]);
    expect(q<HTMLSelectElement>('[data-host="wsl:box"] [data-testid="disk-cleanup-mode"]').value).toBe('auto');
    expect(q<HTMLSelectElement>('[data-host="local"] [data-testid="disk-cleanup-mode"]').value).toBe('report');
  });

  it('sends a limit that is one, and puts back what is none', async () => {
    await open([{ hostKey: 'local', label: 'this computer', result: reading() }]);
    const limit = q<HTMLInputElement>('[data-testid="disk-cleanup-limit"]');
    for (const [value, sent] of [['0', []], ['7', [{ type: 'cleanup:setting', payload: { hostKey: 'local', limit: 7 } }]]] as const) {
      limit.value = value;
      limit.dispatchEvent(new Event('change', { bubbles: true }));
      await settle();
      expect(acts()).toEqual(sent);
      if (value === '0') expect(limit.value).toBe('20');
    }
  });

  it('says what a pass would do and why each stays, and offers to put back only what can be', async () => {
    await open([{ hostKey: 'local', label: 'this computer', result: reading() }]);
    expect([...host!.querySelectorAll('[data-testid="disk-cleanup-item"]')].map((g) => g.textContent?.replace(/\s+/g, ' ').trim())).toEqual([
      'run-1 would be cleaned up (1.0 MB): the run that made it ended',
      "odd can't be told: its files can not be read",
      'one.jsonl stays: a chat has it open'
    ]);
    // One pass does no more than the limit, and the button says so.
    expect(q('[data-testid="disk-cleanup-now"]').textContent).toBe('Clean up 20 now');
    const records = host!.querySelectorAll('[data-testid="disk-cleanup-record"]');
    expect(records.length).toBe(1);
    records[0].querySelector('button')!.click();
    await settle();
    expect(acts()).toEqual([{ type: 'cleanup:undo', payload: { hostKey: 'local', name: 'r2' } }]);
  });

  it('shows a refusal, a problem, and a setting that the environment holds', async () => {
    answers['cleanup:run'] = async () => ({ ok: false, error: { message: 'The host is not connected' } });
    await open([{ hostKey: 'local', label: 'this computer', result: reading({ pinned: true, problem: 'cleanup.kdl: folder takes a whole path' }) }]);
    expect(q<HTMLSelectElement>('[data-testid="disk-cleanup-mode"]').disabled).toBe(true);
    expect(q('[data-testid="disk-cleanup"]').textContent).toContain('folder takes a whole path');
    q('[data-testid="disk-cleanup-now"]').click();
    flushSync();
    expect(q<HTMLButtonElement>('[data-testid="disk-cleanup-now"]').disabled).toBe(true);
    await settle();
    expect(q('[data-testid="fleet-notice"]').textContent).toContain('The host is not connected');
  });

  it('leaves out a host where nothing is cleaned up, and names one that can not say', async () => {
    await open([
      { hostKey: 'local', label: 'this computer', result: { supported: false } },
      { hostKey: 'wsl:old', label: 'old', error: "This host's session server is too old to clean up its disk", unsupported: true }
    ]);
    const shown = [...host!.querySelectorAll<HTMLElement>('[data-testid="disk-cleanup-host"]')];
    expect(shown.map((h) => h.dataset.host)).toEqual(['wsl:old']);
    expect(shown[0].textContent).toContain('too old');
  });
});

describe("The space freed, in Fleet's statistics", () => {
  const now = Date.now();
  async function stats(hosts: DiskCleanupHost[]) {
    answers['cleanup:list'] = async () => ({ ok: true, value: { hosts } });
    answers['fleet:stats'] = async () => ({ ok: true, value: {
      days: 2, from: '2026-12-03', to: '2026-12-04', timeZone: 'UTC', at: now, hosts: [],
      fleet: { host: 'fleet', machines: [], capacityCores: 1, days: [], total: { runs: 0, cpuHours: 0 } },
      trend: { verdict: 'not-enough-data', windowDays: 0 }, collection: [], storedHours: 1, retentionDays: 400
    } });
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(FleetStats as never, { target: host, props: { days: 2 } }) as Record<string, unknown>;
    await settle();
  }

  it('sums the connected hosts over the days shown', async () => {
    await stats([
      { hostKey: 'local', label: 'this computer', result: reading({ hours: [{ at: now - 72 * HOUR, bytes: 1e12, byAge: 1e12 }, { at: now - HOUR, bytes: 2 * 1048576, byAge: 1048576, countByAge: 3 }, { at: now, bytes: -1048576, byAge: 0 }] }) },
      { hostKey: 'wsl:box', label: 'box', result: reading({ hours: [{ at: now - 2 * HOUR, bytes: 3 * 1048576, byAge: 0 }] }) },
      { hostKey: 'wsl:old', label: 'old', error: 'too old' },
      { hostKey: 'ssh:mac', label: 'mac', result: { supported: false } }
    ]);
    const freed = q('[data-testid="fleet-stats-freed"]');
    expect(freed.textContent?.replace(/\s+/g, ' ').trim()).toBe('Old transcripts and temporary folders: 4.0 MB freed in these days on 2 connected hosts.'
      + ' 1.0 MB of it by age alone (3 things, each without a handler for its end): whatever made those things neither removed them nor said whose they are.');
    expect(freed.title).toBe('this computer: 1.0 MB\nbox: 3.0 MB');
  });

  it('says nothing when nothing was freed', async () => {
    await stats([{ hostKey: 'local', label: 'this computer', result: reading() }]);
    expect(host!.querySelector('[data-testid="fleet-stats"]')).not.toBeNull();
    expect(host!.querySelector('[data-testid="fleet-stats-freed"]')).toBeNull();
  });
});
