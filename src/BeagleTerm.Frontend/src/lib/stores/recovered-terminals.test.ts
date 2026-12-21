import { describe, it, expect, vi, beforeEach } from 'vitest';

vi.mock('$lib/stores/notifications.svelte', () => ({
  notificationStore: { record: () => ({}), showToast: vi.fn() }
}));
vi.mock('$lib/stores/messages', () => ({ on: vi.fn(() => () => {}) }));

import { createRecoveredTerminals } from './recovered-terminals';
import { interruptions } from './interruptions.svelte';
import type { Execution } from '$lib/types';

const block = (id: string, over: Partial<Execution>): Execution =>
  ({ id, command: '/x htop', sessionId: 'sm', startTime: new Date(), outputs: [], ...over }) as Execution;
const pty = (attachSessionId?: string) => [{ type: 'pty', attachSessionId }] as Execution['outputs'];

function setup(executions: Execution[], opts: { tile?: boolean; live?: Record<string, string> } = {}) {
  const calls: string[] = [];
  const deps = {
    processStates: () => [['owner', { executions }]] as [string, { executions: Execution[] }][],
    liveSession: (id: string) => opts.live?.[id],
    removeBlock: vi.fn((_o: string, id: string) => void calls.push('remove ' + id)),
    revive: vi.fn((id: string) => void calls.push('revive ' + id)),
    verifyTile: vi.fn(() => { if (opts.tile) calls.push('verify'); return !!opts.tile; }),
    attach: vi.fn((_o: string, id: string, _lost: Execution) => void calls.push('attach ' + id))
  };
  return { calls, deps, ...createRecoveredTerminals(deps) };
}

function reportLost(retire = vi.fn()) {
  interruptions.report({ sessionManagerId: 'sm', sessionIds: ['p-1', 'p-2'], reason: 'daemon-restarted', ownerProcessId: 'owner', retire });
  return retire;
}

describe('a terminal reported as lost that the new daemon holds', () => {
  beforeEach(() => interruptions.reset());

  it.each([
    ['ended in place, attached by restore', block('e1', { endTime: new Date(), outputs: pty('p-1') }), {}],
    ['ended in place, spawned here', block('e1', { endTime: new Date(), outputs: pty() }), { e1: 'p-1' }],
    ['drawn as lost after a reload', block('e1', { endTime: new Date(), lostSessionId: 'p-1' }), {}]
  ])('%s: the mark goes, the record stays, and a live block takes its place', (_name, lost, live) => {
    const retire = reportLost();
    const { calls, deps, recover } = setup([lost, block('other', { endTime: new Date(), outputs: pty('p-2') })], { live });

    expect(recover('p-1')).toBe(true);

    expect(calls).toEqual(['remove e1', 'revive p-1', 'attach p-1']);
    expect(deps.attach.mock.calls[0][2]).toBe(lost);
    expect(interruptions.reasonFor('p-1')).toBeUndefined();
    expect(interruptions.entryFor('p-1')).toBeUndefined();
    expect(retire).not.toHaveBeenCalled();
    // The other loss in the same report stands.
    expect(interruptions.reasonFor('p-2')).toBe('daemon-restarted');
    interruptions.dismissSession('p-2');
    expect(retire.mock.calls).toEqual([['p-2']]);
    // Said again (another window's take-over, a repeat): nothing is drawn twice.
    expect(recover('p-1')).toBe(false);
  });

  it("a tile's terminal is verified again in its tile", () => {
    reportLost();
    const { calls, recover } = setup([block('e1', { endTime: new Date(), lostSessionId: 'p-1' })], { tile: true });
    expect(recover('p-1')).toBe(true);
    expect(calls).toEqual(['remove e1', 'revive p-1', 'verify']);
  });

  it('leaves one the user restarted or dismissed', () => {
    reportLost();
    interruptions.dismissSession('p-1');
    const { calls, recover } = setup([block('new', { outputs: pty('p-9') })]);
    expect(recover('p-1')).toBe(false);
    expect(calls).toEqual([]);
  });
});
