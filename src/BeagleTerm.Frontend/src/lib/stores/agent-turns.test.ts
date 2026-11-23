import { describe, it, expect, beforeEach } from 'vitest';
import { agentTurns, readTurnState, MAX_PENDING_TURN_KEYS, type TurnStateWire } from './agent-turns.svelte';

function st(stateVersion: number, turnOrdinal: number, completedOrdinal: number,
  extra: Partial<TurnStateWire> = {}): TurnStateWire {
  return { stateVersion, turnOrdinal, completedOrdinal, uncertain: false, errorReported: false, ...extra };
}

describe('agentTurns', () => {
  beforeEach(() => agentTurns.reset());

  it('has no state for a key nothing has reported on', () => {
    expect(agentTurns.stateOf('k')).toBeUndefined();
  });

  it('created() is a zero baseline: live messages then apply', () => {
    agentTurns.created('k');
    expect(agentTurns.stateOf('k')).toEqual({
      turnOrdinal: 0, completedOrdinal: 0, running: false, uncertain: false, errorReported: false
    });
    expect(agentTurns.apply('k', 'began', st(1, 1, 0))).toMatchObject({ applied: true, advanced: true });
    expect(agentTurns.stateOf('k')?.running).toBe(true);
    agentTurns.apply('k', 'ended', st(2, 1, 1, { lastOutcome: { ordinal: 1, outcome: 'done' } }));
    expect(agentTurns.stateOf('k')).toEqual({
      turnOrdinal: 1, completedOrdinal: 1, running: false, uncertain: false, errorReported: false,
      lastOutcome: { ordinal: 1, outcome: 'done' }
    });
  });

  it('applies only a strictly newer version, and replaces whole', () => {
    agentTurns.apply('k', 'snapshot', st(5, 2, 1, { uncertain: true }));
    // A stale "running" snapshot after the completion, a repeated idle, a late began: all older.
    expect(agentTurns.apply('k', 'snapshot', st(4, 2, 1))).toEqual({ applied: false, reason: 'stale' });
    expect(agentTurns.apply('k', 'ended', st(5, 2, 2))).toEqual({ applied: false, reason: 'stale' });
    expect(agentTurns.stateOf('k')?.uncertain).toBe(true);
    // Newer replaces whole: no merge keeps the old `uncertain`.
    agentTurns.apply('k', 'ended', st(6, 2, 2));
    expect(agentTurns.stateOf('k')).toMatchObject({ completedOrdinal: 2, uncertain: false, running: false });
  });

  it('a flag-only change is applied but does not advance', () => {
    agentTurns.apply('k', 'snapshot', st(3, 1, 0));
    expect(agentTurns.apply('k', 'ended', st(4, 1, 0, { errorReported: true })))
      .toMatchObject({ applied: true, advanced: false });
    expect(agentTurns.stateOf('k')?.errorReported).toBe(true);
  });

  it('holds a live message until the baseline, then drops it as older', () => {
    // An attach: the journal replays turnBegan/idle before the *.attached snapshot.
    expect(agentTurns.apply('k', 'began', st(1, 1, 0))).toEqual({ applied: false, reason: 'pending' });
    expect(agentTurns.apply('k', 'ended', st(2, 1, 1))).toEqual({ applied: false, reason: 'pending' });
    expect(agentTurns.stateOf('k')).toBeUndefined();
    agentTurns.apply('k', 'snapshot', st(2, 1, 1));
    expect(agentTurns.stateOf('k')).toMatchObject({ completedOrdinal: 1, running: false });
    expect(agentTurns.retainedCounts().pending).toBe(0);
  });

  it('applies the held record after the baseline when it is newer', () => {
    agentTurns.apply('k', 'began', st(7, 3, 2));
    const r = agentTurns.apply('k', 'snapshot', st(6, 2, 2));
    expect(r).toMatchObject({ applied: true, state: { turnOrdinal: 3, running: true } });
  });

  it('keeps at most one pending record per key, the newest', () => {
    agentTurns.apply('k', 'ended', st(4, 2, 2));
    agentTurns.apply('k', 'began', st(3, 2, 1)); // older: ignored
    agentTurns.apply('k', 'snapshot', st(1, 1, 1));
    expect(agentTurns.stateOf('k')).toMatchObject({ turnOrdinal: 2, completedOrdinal: 2 });
  });

  it('bounds the pending records, evicting the oldest key', () => {
    for (let i = 0; i <= MAX_PENDING_TURN_KEYS; i++) agentTurns.apply(`k${i}`, 'began', st(1, 1, 0));
    expect(agentTurns.retainedCounts().pending).toBe(MAX_PENDING_TURN_KEYS);
    agentTurns.apply('k0', 'snapshot', st(0, 0, 0));
    expect(agentTurns.stateOf('k0')?.running).toBe(false); // its record was the one evicted
    agentTurns.apply('k1', 'snapshot', st(0, 0, 0));
    expect(agentTurns.stateOf('k1')?.running).toBe(true);
  });

  it('a null snapshot leaves the key unresolved, and the next state applies whatever its version', () => {
    agentTurns.apply('k', 'snapshot', st(9, 4, 4));
    expect(agentTurns.apply('k', 'snapshot', null)).toMatchObject({ applied: true, state: undefined });
    expect(agentTurns.stateOf('k')).toBeUndefined();
    expect(agentTurns.apply('k', 'began', st(1, 1, 0))).toMatchObject({ applied: true });
    expect(agentTurns.stateOf('k')?.running).toBe(true);
  });

  it('invalidate drops the baseline: live messages wait for the next snapshot', () => {
    agentTurns.apply('k', 'snapshot', st(2, 1, 0));
    agentTurns.invalidate('k');
    expect(agentTurns.stateOf('k')).toBeUndefined();
    expect(agentTurns.apply('k', 'ended', st(3, 1, 1))).toEqual({ applied: false, reason: 'pending' });
    // A reconnect snapshot that already contains the completion; the held idle is the same version.
    agentTurns.apply('k', 'snapshot', st(3, 1, 1));
    expect(agentTurns.stateOf('k')).toMatchObject({ completedOrdinal: 1, running: false });
  });

  it('forget drops everything, the pending record included', () => {
    agentTurns.apply('a', 'snapshot', st(1, 1, 0));
    agentTurns.apply('b', 'began', st(1, 1, 0));
    agentTurns.forget('a');
    agentTurns.forget('b');
    expect(agentTurns.retainedCounts()).toEqual({ held: 0, pending: 0 });
  });

  it('created() never overrides a baseline already held', () => {
    agentTurns.apply('k', 'snapshot', st(3, 1, 0));
    agentTurns.created('k');
    expect(agentTurns.stateOf('k')?.running).toBe(true);
  });
});

describe('readTurnState', () => {
  it('reads the nested form', () => {
    expect(readTurnState({ sessionId: 's', turnState: { stateVersion: 2, turnOrdinal: 1, completedOrdinal: 1,
      uncertain: false, errorReported: true, lastOutcome: { ordinal: 1, outcome: 'failed' } } }))
      .toEqual({ stateVersion: 2, turnOrdinal: 1, completedOrdinal: 1, uncertain: false, errorReported: true,
        lastOutcome: { ordinal: 1, outcome: 'failed' } });
  });

  it('reads the flattened process:turn form', () => {
    expect(readTurnState({ processId: 'p', kind: 'ended', outputSeq: 12, stateVersion: 4, turnOrdinal: 2,
      completedOrdinal: 2, uncertain: true, errorReported: false, lastOutcome: { ordinal: 2, uncertain: true } }))
      .toEqual({ stateVersion: 4, turnOrdinal: 2, completedOrdinal: 2, uncertain: true, errorReported: false,
        lastOutcome: { ordinal: 2, uncertain: true } });
  });

  it('says null when the message reports no state, undefined when it does not speak to it', () => {
    expect(readTurnState({ sessionId: 's', turnState: null })).toBeNull();
    expect(readTurnState({ sessionId: 's' })).toBeUndefined();
    expect(readTurnState({ turnState: { stateVersion: 'x' } })).toBeNull();
    expect(readTurnState(null)).toBeUndefined();
  });
});
