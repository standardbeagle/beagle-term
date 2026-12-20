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

const over = (stage: string, extra: Partial<NonNullable<FleetAllocation['overuse']>> = {}) =>
  ({ since: NOW - 120_000, booked: 1, measured: 11, stage, incident: 'ov-0123456789ab', ...extra }) as FleetAllocation['overuse'];

describe('FleetAllocations: the over-use marker follows the incident', () => {
  it('says where the incident is: agent notified, then its answer, then escalated', () => {
    const t = render([
      run('told', { overuse: over('told') }),
      run('replied', { overuse: over('replied', { reply: 'finishing', replyNote: 'two minutes left' }) }),
      run('asked', { overuse: over('asked', { escalated: 'no-reply' }) }),
      run('fine', {}),
    ]);
    const marker = (id: string) => t.querySelector<HTMLElement>(`[data-allocation-id="${id}"] [data-testid="fleet-overuse"]`);
    expect(marker('told')!.textContent).toBe('over booking: 11/1c · agent notified');
    expect(marker('told')!.dataset.stage).toBe('told');
    expect(marker('told')!.dataset.incident).toBe('ov-0123456789ab');
    expect(marker('replied')!.textContent).toBe('over booking: 11/1c · agent replied: finishing');
    expect(marker('replied')!.title).toContain('"two minutes left"');
    expect(marker('asked')!.textContent).toBe('over booking: 11/1c · asked you');
    expect(marker('asked')!.title).toContain('asked you: its agent did not answer');
    expect(marker('fine')).toBeNull();
  });

  it('shows memory when that is what it is over on, and marks a severe incident', () => {
    const t = render([run('mem', { overuse: over('told', { reasons: ['cores', 'memory'], memMb: 5530, bookedMemMb: 1024, need: 'oom-risk', severe: true }) })]);
    const m = t.querySelector<HTMLElement>('[data-testid="fleet-overuse"]')!;
    expect(m.textContent).toBe('over booking: 11/1c 5.4 GB/1.0 GB · agent notified');
    expect(m.classList.contains('severe')).toBe(true);
    expect(m.title).toContain('the machine is running out of memory');
  });
});
