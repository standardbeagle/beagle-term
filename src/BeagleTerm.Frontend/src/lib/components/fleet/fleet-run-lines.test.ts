import { describe, it, expect, vi, beforeEach } from 'vitest';

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {},
  getConnectionStatus: () => 'connected'
}));

import { fleetRunLine, fleetRunLineSource, FLEET_RUN_SOURCE } from './fleet-run-lines';
import { fleetAllocationStore, fleetPanel } from '$lib/stores/fleet-allocation.svelte';
import { runLineSources } from '$lib/stores/run-line-sources.svelte';
import type { FleetAllocation } from '$lib/types/fleet';

const now = Date.parse('2026-12-06T12:00:00Z');
const a = (over: Partial<FleetAllocation>): FleetAllocation =>
  ({ id: 'a1', machine: 'buildhost3', kind: 'test', state: 'running', name: 'proj-info', group: 'test', repo: 'beagle-term', admittedAt: now / 1000, ...over });
const noKeys = { projectKeyOf: () => undefined };

beforeEach(() => {
  fleetAllocationStore.reset();
  fleetPanel.close();
});

describe('fleet runs as info lines (§6.6)', () => {
  it('a fleet run is a line only when it is a build, test or CI run that names its repository', () => {
    expect(fleetRunLine(a({}), 'buildhost3')).toMatchObject({
      id: 'fleet:a1', source: FLEET_RUN_SOURCE, kind: 'test', name: 'proj-info', state: 'running', repoName: 'beagle-term',
      startedAt: now, detail: 'on buildhost3', openLabel: 'Open in Fleet', openHint: 'opens the Fleet panel'
    });
    expect(fleetRunLine(a({ state: 'waiting', queuedAt: now, group: 'ci' }), 'h')).toMatchObject({ state: 'waiting', kind: 'ci', detail: 'waiting for buildhost3' });
    expect(fleetRunLine(a({ group: 'other' }), 'h')).toBeNull();
    expect(fleetRunLine(a({ group: undefined }), 'h')).toBeNull();
    expect(fleetRunLine(a({ repo: undefined }), 'h')).toBeNull();
  });

  it("opening a line opens the Fleet panel at the run's host", () => {
    fleetRunLine(a({}), 'buildhost3')!.open();
    expect(fleetPanel.isOpen).toBe(true);
    expect(fleetPanel.host).toBe('buildhost3');
  });

  it("the source lists the snapshot's runs under each machine's host, and is registered from fleet's code", () => {
    expect(runLineSources.all).toContain(fleetRunLineSource);
    expect(fleetRunLineSource.lines(noKeys)).toEqual([]);
    fleetAllocationStore.apply({
      rev: 1, instanceId: 'i1',
      machines: [{ name: 'runner-a', role: 'runner', state: 'ok', host: 'buildhost3' } as never],
      allocations: [a({ machine: 'runner-a' }), a({ id: 'a2', machine: 'runner-a', kind: 'agent', group: undefined })],
      agents: []
    });
    const lines = fleetRunLineSource.lines(noKeys);
    expect(lines.map((l) => l.id)).toEqual(['fleet:a1']);
    lines[0].open();
    expect(fleetPanel.host).toBe('buildhost3');
  });
});
