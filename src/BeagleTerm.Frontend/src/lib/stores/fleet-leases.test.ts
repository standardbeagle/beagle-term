import { describe, it, expect, vi, beforeEach } from 'vitest';

// The dock's leases: drawn from fleet:status, asked again on fleet:changed, released as the user.
const handlers = new Map<string, (p: unknown) => void>();
const asked: Array<{ type: string; payload: unknown }> = [];
let answers: Record<string, () => Promise<unknown>> = {};

vi.mock('./messages', () => ({
  on: (type: string, h: (p: unknown) => void) => {
    handlers.set(type, h);
    return () => handlers.delete(type);
  },
  send: vi.fn(),
  onConnectionChange: () => () => {},
  discardQueued: vi.fn(),
}));
vi.mock('./rpc', () => ({
  tryRequest: (type: string, payload: unknown) => {
    asked.push({ type, payload });
    return (answers[type] ?? (async () => ({ ok: true, value: {} })))();
  },
}));

const { fleetLeaseStore, fleetHolderLabel, fleetAge } = await import('./fleet-leases.svelte');

const tick = () => new Promise((r) => setTimeout(r, 0));

function lease(id: string, state: 'held' | 'queued', position = 0, host = 'local') {
  return {
    id, target: 'e2e-windows', resource: state === 'held' ? 'basebox-win' : null, kind: 'e2e-windows', state,
    reason: 'e2e', holder: { host, processId: 'p-' + id, name: 'claude' },
    requestedAt: 1_000, grantedAt: state === 'held' ? 2_000 : null, expiresAt: 999_999, position,
  };
}

describe('fleetLeaseStore', () => {
  beforeEach(() => {
    asked.length = 0;
    answers = {};
    fleetLeaseStore.reset();
  });

  it('lists held leases before the queue, asks again on fleet:changed, and stops listening when stopped', async () => {
    answers['fleet:status'] = async () => ({ ok: true, value: { leases: [lease('q2', 'queued', 2), lease('h', 'held'), lease('q1', 'queued', 1)] } });
    const stop = fleetLeaseStore.start();
    await tick();
    expect(fleetLeaseStore.leases.map((l) => l.id)).toEqual(['h', 'q1', 'q2']);

    answers['fleet:status'] = async () => ({ ok: true, value: { leases: [] } });
    handlers.get('fleet:changed')!({});
    await tick();
    expect(fleetLeaseStore.count).toBe(0);
    expect(asked.filter((a) => a.type === 'fleet:status')).toHaveLength(2);

    stop();
    expect(handlers.has('fleet:changed')).toBe(false);
  });

  it('keeps the last answer when the table cannot be asked', async () => {
    answers['fleet:status'] = async () => ({ ok: true, value: { leases: [lease('h', 'held')] } });
    await fleetLeaseStore.refresh();
    answers['fleet:status'] = async () => ({ ok: false, error: { message: 'down' } });
    await fleetLeaseStore.refresh();
    expect(fleetLeaseStore.count).toBe(1);
  });

  it('releases by lease id, and hands back the refusal', async () => {
    answers['fleet:status'] = async () => ({ ok: true, value: { leases: [lease('h', 'held')] } });
    await fleetLeaseStore.refresh();
    answers['fleet:release'] = async () => ({ ok: false, error: { message: 'No such lease' } });
    expect(await fleetLeaseStore.release('h')).toBe('No such lease');
    expect(fleetLeaseStore.count).toBe(1);

    answers['fleet:release'] = async () => ({ ok: true, value: { released: [] } });
    answers['fleet:status'] = async () => ({ ok: true, value: { leases: [] } });
    expect(await fleetLeaseStore.release('h')).toBeNull();
    expect(asked.find((a) => a.type === 'fleet:release')!.payload).toEqual({ leaseId: 'h' });
    expect(fleetLeaseStore.count).toBe(0);
  });

  it('labels a remote holder with its host, and ages from the grant', () => {
    expect(fleetHolderLabel(lease('a', 'held'))).toBe('claude');
    expect(fleetHolderLabel(lease('a', 'held', 0, 'beagle@buildhost3:22'))).toBe('claude @ beagle@buildhost3:22');
    expect(fleetAge(lease('a', 'held'), 2_000 + 65 * 60_000)).toBe('1h 5m');
    expect(fleetAge(lease('a', 'queued'), 31_000)).toBe('30s');
  });
});
