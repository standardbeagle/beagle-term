// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL list; force Svelte's client build (see file-editor.test.ts).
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
  on: () => () => {},
  send: () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: { getSessionManager: (id: string) => (id === 'sm-hub' ? { connectionKey: 'wsl://hub-a', hostLabel: 'hub-a' } : undefined) }
}));

import { mount, unmount, tick } from 'svelte';
import FleetAgentRows from './FleetAgentRows.svelte';
import { processActivity } from '$lib/stores/process-activity.svelte';
import type { FleetSnapshot } from '$lib/types/fleet';

/**
 * The Agents list: one row per agent across hosts, blocked and possibly stuck first in the daemon's order, each with
 * the daemon's why-line, its age, and the fleet runs it started. A row that is not an agent is not listed.
 */
let mounted: Record<string, unknown> | null = null;
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  processActivity.reset();
  document.body.innerHTML = '';
});

const NOW = Date.now();

function render(snapshot: FleetSnapshot | null, onFocus?: (agent: { processId?: string }) => boolean) {
  const host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(FleetAgentRows, { target: host, props: { snapshot, onFocus } }) as Record<string, unknown>;
  return host;
}

describe('FleetAgentRows', () => {
  it('lists agents stuck-first with their why-line, age and runs', async () => {
    processActivity.apply({
      processId: 'p-work', sessionManagerId: 'sm-hub', state: 'working', agent: 'claude',
      why: { level: 'waiting', rank: 2, headline: 'Working', detail: 'waiting on 1 fleet run queued on build-a (memory full, #4 in line)', ageStyle: 'trailing', ageFrom: NOW - 3 * 60_000,
        estimate: { kind: 'starts', at: NOW + 15 * 60_000 + 30_000, basis: 'p90 of 32 runs' } }
    });
    processActivity.apply({
      processId: 'p-ask', sessionManagerId: 'sm-hub', state: 'needs-input', agent: 'codex',
      why: { level: 'needs-you', rank: 0, headline: 'Waiting on you', detail: 'permission prompt' }
    });
    processActivity.apply({
      processId: 'p-quiet', sessionManagerId: 'sm-x', state: 'working', agent: 'claude',
      why: { level: 'stuck', rank: 1, headline: 'Quiet', detail: 'nothing queued, so it may be stuck', ageStyle: 'headline', ageFrom: NOW - 12 * 60_000, quietAfterMs: 0 }
    });
    processActivity.apply({ processId: 'p-shell', sessionManagerId: 'sm-hub', state: 'working', status: 'building' });
    const snapshot = {
      rev: 1, instanceId: 'i', machines: [], hosts: [], agents: [],
      allocations: [{ id: 'r1', machine: 'build-a', kind: 'test', state: 'waiting', name: 'tman gate', group: 'test', position: 4, waitReason: 'memory full', estimatedStartAt: NOW + 15 * 60_000 + 30_000, predictedRuns: 32, origin: { method: 'label', processId: 'p-work' } }]
    } as unknown as FleetSnapshot;
    const focused: string[] = [];
    const host = render(snapshot, (agent) => { focused.push(agent.processId ?? ''); return true; });
    await tick();

    const rows = [...host.querySelectorAll('[data-testid="agent-row"]')] as HTMLElement[];
    expect(rows.map((r) => r.dataset.processId)).toEqual(['p-ask', 'p-quiet', 'p-work']);
    expect(rows[1].querySelector('[data-testid="agent-row-why"]')?.textContent).toBe('Quiet 12m · nothing queued, so it may be stuck');
    expect(rows[1].querySelector('[data-testid="activity-age"]')?.hasAttribute('data-alarm')).toBe(true);
    expect(rows[2].querySelector('[data-testid="agent-row-why"]')?.textContent)
      .toBe('Working · waiting on 1 fleet run queued on build-a (memory full, #4 in line) · next run starts in ~15m · last activity 3m ago');
    expect(rows[2].querySelector('[data-testid="agent-row-estimate"]')?.textContent).toBe('next run starts in ~15m');
    expect(rows[2].querySelector('[data-testid="agent-row-run-estimate"]')?.textContent?.trim()).toBe('· starts in ~15m');
    expect(rows[2].querySelector('[data-testid="activity-age"]')?.textContent).toBe('3m');
    expect(rows[2].querySelector('[data-testid="activity-age"]')?.hasAttribute('data-alarm')).toBe(false);
    expect(rows[2].querySelector('[data-testid="agent-row-run"]')?.textContent).toBe('tman gate — queued on build-a · #4 in line · memory full · starts in ~15m');
    expect(rows[2].textContent).toContain('hub-a');

    (rows[0].querySelector('button') as HTMLButtonElement).click();
    expect(focused).toEqual(['p-ask']);
  });

  it('counts the runs past the first five, and draws the same run id on two machines', async () => {
    processActivity.apply({ processId: 'p-many', sessionManagerId: 'sm-hub', state: 'working', agent: 'claude' });
    const one = (id: string, machine: string) => ({ id, machine, kind: 'test', state: 'waiting', group: 'test', origin: { method: 'label', processId: 'p-many' } });
    const allocations = [one('r0', 'build-a'), one('r0', 'build-b'), ...Array.from({ length: 98 }, (_, i) => one(`r${i + 1}`, 'build-a'))];
    const host = render({ rev: 1, instanceId: 'i', machines: [], hosts: [], agents: [], allocations } as unknown as FleetSnapshot);
    await tick();
    expect(host.querySelectorAll('[data-testid="agent-row-run"]')).toHaveLength(5);
    expect(host.querySelector('[data-testid="agent-row-runs-more"]')!.textContent).toBe('and 95 more');
  });

  it('says so when no agent is running', async () => {
    const host = render(null);
    await tick();
    expect(host.querySelector('[data-testid="agent-rows-empty"]')).not.toBeNull();
  });
});
