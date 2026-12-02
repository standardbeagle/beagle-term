/**
 * A typed FleetSnapshot for the Fleet panel's tests, shaped as the contract describes it: a hub, a
 * physical host with a WSL and a Windows surface, a runner that cannot be reached, a box without
 * tman and one whose reading went stale. Test-only; nothing in the app imports it.
 */
import type { FleetSnapshot } from '$lib/types/fleet';

export const NOW = 1_800_000_000_000;

export function fixtureSnapshot(over: Partial<FleetSnapshot> = {}): FleetSnapshot {
  return {
    rev: 7,
    at: NOW - 2_000,
    instanceId: 'inst-a',
    hosts: [
      { name: 'basebox', cores: 16, memMb: 32_768, userReserve: { cores: 2, memMb: 4096 }, surfaces: ['basebox', 'basebox-win'] },
      { name: 'hub', cores: 8, memMb: 16_384, userReserve: { cores: 2, memMb: 6144 }, surfaces: ['hub'] }
    ],
    machines: [
      {
        name: 'hub', role: 'hub', reach: 'local', state: 'ok', polledAt: NOW - 1_000, host: 'hub', os: 'linux', surface: 'native',
        queues: [
          { name: 'default', budget: { cores: 6, memMb: 10_240 }, booked: { cores: 4, memMb: 6144 }, free: { cores: 2, memMb: 4096 },
            unattributed: { cores: 1, memMb: 2048 }, exclusiveHeld: false, admittedCount: 2, waitingCount: 1 },
          { name: 'agents', budget: { cores: 0, memMb: 0, slots: 4 }, booked: { cores: 0, memMb: 0, slots: 3 }, free: { slots: 1 },
            unattributed: { cores: 1, memMb: 2048 }, admittedCount: 3, waitingCount: 0 }
        ]
      },
      {
        name: 'basebox', role: 'runner', reach: 'ssh', state: 'ok', polledAt: NOW - 4_000, host: 'basebox', os: 'linux', surface: 'wsl',
        queues: [
          { name: 'default', budget: { cores: 8, memMb: 16_384 }, booked: { cores: 3, memMb: 8192 }, free: { cores: 5, memMb: 8192 },
            unattributed: { cores: 0, memMb: 0 }, exclusiveHeld: true, admittedCount: 1, waitingCount: 0 }
        ],
        worktrees: [
          { repo: 'beagle-term', name: 'fleet-panel', idleHours: 0.5, sizeBytes: 1_500_000_000, live: true },
          { repo: 'tman', name: 'slots', idleHours: 30, sizeBytes: 300_000_000, live: false }
        ]
      },
      {
        name: 'basebox-win', role: 'e2e', reach: 'ssh', state: 'ok', polledAt: NOW - 4_000, host: 'basebox', os: 'windows', surface: 'native',
        queues: [
          { name: 'default', budget: { cores: 6, memMb: 12_288 }, booked: { cores: 4, memMb: 4096 }, free: { cores: 2, memMb: 8192 },
            unattributed: { cores: 3, memMb: 2048 }, admittedCount: 1, waitingCount: 0 }
        ],
        leases: [{ resource: 'basebox-win', kind: 'win-e2e', capacity: 1, held: ['l1'], queued: ['l2'] }]
      },
      { name: 'buildhost3', role: 'runner', reach: 'ssh', state: 'unreachable', error: 'ssh: connect to host buildhost3 port 22: timed out', polledAt: NOW - 90_000 },
      { name: 'basebox2-win', role: 'e2e', reach: 'ssh', state: 'no-tman', error: 'tman not found on PATH', polledAt: NOW - 10_000 },
      { name: 'mac', role: 'runner', reach: 'ssh', state: 'stale', polledAt: NOW - 600_000, capacity: { cores: 10, memMb: 16_384 },
        queues: [{ name: 'default', budget: { cores: 8, memMb: 12_288 }, booked: { cores: 0, memMb: 0 }, free: { cores: 8, memMb: 12_288 } }] }
    ],
    allocations: [
      { id: 'r1', machine: 'hub', queue: 'default', kind: 'test', state: 'running', program: 'tman', name: 'gate',
        labels: { kind: 'test', agent: 'fleet-panel', repo: 'beagle-term' }, agentLabel: 'fleet-panel',
        cores: 4, memMb: 6144, peakCores: 3.6, peakMemMb: 5000, admittedAt: NOW - 120_000, hold: false, service: false, exclusive: false, source: 'tman' },
      { id: 'r2', machine: 'hub', queue: 'default', kind: 'build', state: 'waiting', program: 'dotnet', labels: { kind: 'build', agent: 'daemon' },
        agentLabel: 'daemon', cores: 4, memMb: 4096, position: 1, queuedAt: NOW - 30_000, hold: false, service: false, exclusive: false, source: 'tman' },
      { id: 'a1', machine: 'hub', queue: 'agents', kind: 'agent', state: 'admitted', program: 'claude', labels: { kind: 'agent', agent: 'fleet-panel' },
        agentLabel: 'fleet-panel', slots: 1, admittedAt: NOW - 3_600_000, hold: true, service: false, exclusive: false, source: 'beagleterm',
        actions: ['cancel', 'unreserve'] },
      { id: 'r3', machine: 'basebox', queue: 'default', kind: 'e2e', state: 'running', program: 'pwsh', labels: { kind: 'e2e', agent: 'daemon' },
        agentLabel: 'daemon', cores: 3, memMb: 8192, admittedAt: NOW - 60_000, hold: false, service: false, exclusive: true, source: 'tman' },
      { id: 'r4', machine: 'hub', kind: 'lint', state: 'exited', program: 'eslint', labels: { kind: 'lint' }, hold: false, service: false, exclusive: false, source: 'tman' },
      { id: 'l1', machine: 'basebox-win', kind: 'e2e', state: 'held', name: 'basebox-win lease', labels: { kind: 'e2e', agent: 'daemon' },
        agentLabel: 'daemon', hold: false, service: false, exclusive: false, source: 'lease' }
    ],
    agents: [
      { id: 'g1', host: 'local', processId: 'p-1', name: 'fleet-panel', tool: 'claude', activity: 'working', childIds: ['g2'], allocationIds: ['r1', 'a1'] },
      { id: 'g2', host: 'local', name: 'reviewer', tool: 'claude', activity: 'needs-input', parentId: 'g1', childIds: [], allocationIds: [] },
      { id: 'g3', host: 'beagle@buildhost3:22', processId: 'p-9', name: 'daemon', tool: 'codex', activity: 'stalled', childIds: [], allocationIds: ['r2', 'r3', 'l1'] }
    ],
    ...over
  };
}
