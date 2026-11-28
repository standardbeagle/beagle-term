import { describe, it, expect } from 'vitest';
import {
  COALESCE_CAP_MS, COALESCE_WINDOW_MS, defaultSummary, joinsGroup, memberCount, mergeMember, nameList,
  strongerDemand, worseSeverity
} from './notification-coalesce';
import {
  summarizeDaemonRestarted, summarizeInterrupted, summarizeLost, summarizeReconnected, summarizeReplaceRestart
} from './restart-messages';

describe('the coalescing window', () => {
  it('slides from the last member, so a staggered burst stays one group', () => {
    const clock = { openedAt: 0, lastAt: 0 };
    expect(joinsGroup(clock, COALESCE_WINDOW_MS - 1)).toBe(true);
    // Measured from the last arrival, not the first: 2s, 4s, 6s all join.
    expect(joinsGroup({ openedAt: 0, lastAt: 4000 }, 6000)).toBe(true);
    expect(joinsGroup(clock, COALESCE_WINDOW_MS)).toBe(false);
  });

  it('closes at the cap however steadily members arrive', () => {
    expect(joinsGroup({ openedAt: 0, lastAt: COALESCE_CAP_MS - 100 }, COALESCE_CAP_MS)).toBe(false);
  });
});

describe('merging members', () => {
  it('adds new ids in arrival order and merges the same id in place', () => {
    let m = mergeMember([], { id: 'a', label: 'buildhost2', detail: 'first' });
    m = mergeMember(m, { id: 'b', label: 'buildhost3' });
    m = mergeMember(m, { id: 'a', label: 'buildhost2', detail: 'second', count: 2 });
    expect(m.map((x) => x.id)).toEqual(['a', 'b']);
    expect(m[0]).toMatchObject({ count: 3, detail: 'second' });
    expect(memberCount(m)).toBe(4);
  });

  it('never clears a failure: a later success for the same id keeps it failed', () => {
    let m = mergeMember([], { id: 'a', label: 'a', failed: true });
    m = mergeMember(m, { id: 'a', label: 'a' });
    expect(m[0].failed).toBe(true);
  });

  it('keeps the first origin', () => {
    let m = mergeMember([], { id: 'a', label: 'a', origin: { processId: 'p1' } });
    m = mergeMember(m, { id: 'a', label: 'a', origin: { processId: 'p2' } });
    expect(m[0].origin).toEqual({ processId: 'p1' });
  });
});

describe('wording', () => {
  it('names up to three, then counts the rest', () => {
    expect(nameList(['a'])).toBe('a');
    expect(nameList(['a', 'b'])).toBe('a and b');
    expect(nameList(['a', 'b', 'c'])).toBe('a, b and c');
    expect(nameList(['a', 'b', 'c', 'd', 'e'])).toBe('a, b, c and 2 more');
    expect(nameList(['a', 'a'])).toBe('a');
  });

  it('rates a merged entry by its worst member', () => {
    expect(worseSeverity('success', 'warning')).toBe('warning');
    expect(worseSeverity('error', 'info')).toBe('error');
    expect(strongerDemand('Outcome', 'Decide')).toBe('Decide');
    expect(strongerDemand('Decide', 'Outcome')).toBe('Decide');
  });

  it('keeps the raiser\'s sentence for one member and names several', () => {
    const s = defaultSummary('T', 'one thing');
    expect(s([{ id: 'a', label: 'A' }])).toEqual({ title: 'T', message: 'one thing' });
    expect(s([{ id: 'a', label: 'A' }, { id: 'b', label: 'B' }]).message).toBe('A and B');
  });

  it('says the restart family\'s bursts once, naming the hosts', () => {
    const hosts = [
      { id: 'k1', label: 'buildhost2', count: 2 },
      { id: 'k2', label: 'buildhost3', count: 1 },
      { id: 'k3', label: 'WSL Ubuntu', count: 3 }
    ];
    expect(summarizeReconnected(hosts)).toEqual({
      title: 'Reconnected to 3 hosts',
      message: 'Reconnected to buildhost2, buildhost3 and WSL Ubuntu — 6 sessions restored'
    });
    expect(summarizeReconnected([hosts[0]]).title).toBe('Reconnected');
    expect(summarizeDaemonRestarted(hosts).message).toContain('buildhost2, buildhost3 and WSL Ubuntu');
    expect(summarizeDaemonRestarted([hosts[0]]).title).toBe('Session daemon restarted');
    expect(summarizeInterrupted(hosts).message).toMatch(/^6 panes on buildhost2, buildhost3 and WSL Ubuntu/);
    expect(summarizeInterrupted([{ id: 'k', label: 'x', detail: '1 terminal could not be reattached' }]).message)
      .toBe('1 terminal could not be reattached');
    expect(summarizeLost(hosts).message).toBe('6 sessions lost on buildhost2, buildhost3 and WSL Ubuntu');
    expect(summarizeReplaceRestart([{ id: 'k', label: 'buildhost2', detail: 'no command', count: 1 }]).message)
      .toBe('A pane on buildhost2 could not be restarted: no command');
  });
});
