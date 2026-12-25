// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL allocations table; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, flushSync } from 'svelte';
import FleetAllocations from './FleetAllocations.svelte';
import type { FleetAllocation } from '$lib/types/fleet';

const NOW = Date.parse('2026-12-08T12:00:00Z');

function run(id: string, extra: Partial<FleetAllocation>): FleetAllocation {
  return {
    id, machine: 'buildhost3', queue: 'default', kind: 'other', state: 'running', name: id, source: 'tman',
    cores: 1, memMb: 1024, labels: {}, ...extra
  } as FleetAllocation;
}

let app: ReturnType<typeof mount> | null = null;
afterEach(() => {
  if (app) unmount(app);
  app = null;
  document.body.innerHTML = '';
});

function render(allocations: FleetAllocation[]) {
  const target = document.createElement('div');
  document.body.appendChild(target);
  app = mount(FleetAllocations, { target, props: { allocations, now: NOW, onCancel: () => {}, onUnreserve: () => {} } });
  flushSync();
  return target;
}

describe('FleetAllocations: started by', () => {
  it('marks every traced run with its project, agent and pane, and says how it was found', () => {
    const t = render([
      run('bookworm-r4n', {
        origin: { method: 'ssh-socket', host: 'basehub', processId: 'abc123', pane: '%6', agent: 'claude', project: 'story', hostKey: 'hub' }
      }),
      run('labelled', { origin: { method: 'label', host: 'hub', processId: 'def456', name: 'pwsh' } }),
      run('lost', { origin: { method: 'unknown' } }),
      run('untraced', {})
    ]);
    const byRow = (id: string) => t.querySelector(`[data-allocation-id="${id}"] [data-testid="fleet-origin"]`);

    const ssh = byRow('bookworm-r4n')!;
    expect(ssh.textContent).toBe('started by story · claude %6');
    expect(ssh.getAttribute('data-method')).toBe('ssh-socket');
    expect(ssh.getAttribute('title')).toContain('the ssh connection it arrived on');

    expect(byRow('labelled')!.textContent).toBe('started by pwsh on hub');
    expect(byRow('lost')!.textContent).toBe('origin unknown');
    expect(byRow('lost')!.classList.contains('unknown')).toBe(true);
    // Not traced yet: nothing is claimed.
    expect(byRow('untraced')).toBeNull();
  });

  it('shows a hold the same way', () => {
    const t = render([run('h1', { hold: true, source: 'beagleterm', state: 'held', origin: { method: 'label', host: 'hub', processId: 'p1', name: 'claude' } })]);
    expect(t.querySelector('[data-testid="fleet-origin"]')!.textContent).toBe('started by claude on hub');
  });
});

describe('FleetAllocations: a run inside another', () => {
  it('says which run it is a part of, and nothing when that run is not listed or on another machine', () => {
    const el = render([
      run('outer', { agentLabel: 'unit tests' }),
      run('inner', { tmanParentId: 'outer', cores: undefined, memMb: undefined }),
      run('orphan', { tmanParentId: 'ended' }),
      run('elsewhere', { tmanParentId: 'outer', machine: 'box' })
    ]);
    const inside = (id: string) => el.querySelector(`[data-allocation-id="${id}"] [data-testid="fleet-inside"]`)?.textContent;
    expect([inside('outer'), inside('inner'), inside('orphan'), inside('elsewhere')]).toEqual([undefined, 'inside unit tests', undefined, undefined]);
  });

  it('knows a hold BeagleTerm supervises by its id in tman, which is what the run inside names', () => {
    const el = render([
      run('held', { tmanId: 't-held', hold: true, source: 'beagleterm', state: 'held', agentLabel: 'slot' }),
      run('in-slot', { tmanParentId: 't-held' })
    ]);
    expect(el.querySelector('[data-allocation-id="in-slot"] [data-testid="fleet-inside"]')?.textContent).toBe('inside slot');
  });
});
