import { describe, it, expect } from 'vitest';
import { consentHolds, syncConsentHolds, consentEvidence } from './secret-consent-activity';

const q = (connectionKey: string, names = ['A']) => ({ correlationId: connectionKey, connectionKey, names, kind: 'lend' as const, delivery: 'on-request' as const, replacing: [], terminal: null, timeoutMs: 1, deadline: 1 });

const none = () => false;

describe('consent holds (SPEC §6.2)', () => {
  const procs = [
    { id: 't1', daemonProcessId: 'd1', sessionManagerId: 'sm-a' },
    { id: 't2', sessionManagerId: 'sm-a' },
    { id: 't3', sessionManagerId: 'sm-b' }
  ];
  const keyOf = (p: { sessionManagerId?: string }) => (p.sessionManagerId === 'sm-a' ? 'u@a:22' : 'local');

  it('holds every terminal on an asked host, by its daemon id when it has one', () => {
    expect([...consentHolds([q('u@a:22')], procs, keyOf, none).keys()]).toEqual(['d1', 't2']);
    expect(consentHolds([q('u@other:22')], procs, keyOf, none).size).toBe(0);
    expect(consentHolds([q('')], procs, keyOf, none).size).toBe(0);
  });

  it('shows the first question not cleared: one put away does not hide the next', () => {
    const [first, second] = [{ ...q('u@a:22', ['A']), correlationId: 'c1' }, { ...q('u@a:22', ['B']), correlationId: 'c2' }];
    const shown = (...cleared: string[]) => consentHolds([first, second], procs, keyOf, (ask) => cleared.includes(ask)).get('d1')?.ask;
    expect([shown(), shown('c1'), shown('c2'), shown('c1', 'c2')]).toEqual(['c1', 'c2', 'c1', 'c1']);
  });

  it('a question of a terminal on this computer holds that one alone, and none when it has gone', () => {
    const here = (processId: string | null) => ({ ...q('local'), kind: 'store' as const, terminal: { processId, stores: [], command: '', timeoutSeconds: null, folder: null, currentFolder: null, adoptsRecoveryKey: false } });
    const two = [{ id: 'x1', daemonProcessId: 'p1' }, { id: 'x2', daemonProcessId: 'p2' }];
    expect([...consentHolds([here('p1')], two, () => 'local', none)]).toEqual([['p1', { evidence: 'Asking whether to store A', ask: 'local' }]]);
    expect(consentHolds([here(null)], two, () => 'local', none).size).toBe(0);
  });

  it('names at most three secrets', () => {
    expect(consentEvidence({ kind: 'lend', names: ['A', 'B', 'C', 'D', 'E'] })).toBe('Asking whether A, B, C and 2 more may be used on this host');
  });

  it('sync releases only what it held', () => {
    const calls: string[] = [];
    const store = { hold: (id: string) => calls.push(`hold ${id}`), release: (id: string) => calls.push(`release ${id}`), heldIds: () => [] };
    const owned = new Set<string>();
    syncConsentHolds(store, new Map([['d1', { evidence: 'e', ask: 'q1' }]]), owned);
    syncConsentHolds(store, new Map(), owned);
    expect(calls).toEqual(['hold d1', 'release d1']);
    expect(owned.size).toBe(0);
  });
});
