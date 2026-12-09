import { describe, it, expect } from 'vitest';

/**
 * The window's half of "background work never fully leaves the UI": the ids it shows, which the
 * daemon cannot see when another host owns the desktop, and how an unplaced terminal is named.
 * Which terminals are unplaced is the daemon's decision (process.unplaced) and is tested there.
 */

import { collectPlaced, unplacedLabel } from '$lib/utils/unplaced';
import type { Desktop } from '$lib/types/desktop';

const desk = (processes: Array<{ id: string; daemonProcessId?: string }>) =>
  ({ id: 'd', name: 'd', processes, foregroundProcessId: null }) as unknown as Desktop;

describe('collectPlaced', () => {
  it('names every terminal on a tab and in other hosts\' listings, once each', () => {
    const ids = collectPlaced(
      [desk([{ id: 'a', daemonProcessId: 'p1' }, { id: 'b' }]), desk([{ id: 'c', daemonProcessId: 'p2' }])],
      [{ processes: [{ daemonProcessId: 'p3' }, { daemonProcessId: 'p1' }, { id: 'no-daemon-id' }] }, null, { processes: 'bad' }]
    );
    expect(ids.sort()).toEqual(['p1', 'p2', 'p3']);
  });
});

describe('unplacedLabel', () => {
  it('prefers the pane title, else the command line', () => {
    expect(unplacedLabel({ title: 'stats: buildhost3', name: 'ssh', command: 'ssh', args: ['buildhost3'] })).toBe('stats: buildhost3');
    expect(unplacedLabel({ title: null, name: 'ssh', command: '/usr/bin/ssh', args: ['buildhost3', 'top'] })).toBe('ssh buildhost3 top');
    expect(unplacedLabel({ name: '', command: '', args: [] })).toBe('terminal');
    expect(unplacedLabel({ name: 'x', command: 'x', args: ['y'.repeat(100)] })).toHaveLength(80);
  });
});

describe('unplacedLabel names an agent the way the rail does', () => {
  const claude = { title: null, name: 'claude --dangerously-skip-permissions -c', command: 'claude', args: ['--dangerously-skip-permissions', '-c'] };

  it('by its project, then its session title, before its command line', () => {
    expect(unplacedLabel({ ...claude, agent: 'claude', project: { key: 'k', name: 'beagle-term-private' }, programTitle: '✳ Fix labels' }))
      .toBe('beagle-term-private');
    expect(unplacedLabel({ ...claude, agent: 'claude', programTitle: '✳ Fix labels' })).toBe('Fix labels');
    // Nothing richer known: the command line, once.
    expect(unplacedLabel({ ...claude, agent: 'claude', programTitle: 'claude' })).toBe('claude --dangerously-skip-permissions -c');
  });

  it('an alias or a wrapper (cdsp) and agy get the same: the agent is the daemon\'s word, not the command\'s', () => {
    expect(unplacedLabel({ title: null, name: 'cdsp -c', command: 'cdsp', args: ['-c'], agent: 'claude', project: { name: 'BifrostQL' } }))
      .toBe('BifrostQL');
    expect(unplacedLabel({ title: null, name: 'agy', command: 'agy', args: ['-c'], agent: 'agy', programTitle: 'Project Review And Summit Skill' }))
      .toBe('Project Review And Summit Skill');
  });

  it('a pane title someone chose still wins, and a terminal that is no agent keeps its command line', () => {
    expect(unplacedLabel({ ...claude, title: 'reviewer', agent: 'claude', project: { name: 'x' } })).toBe('reviewer');
    expect(unplacedLabel({ title: null, name: 'htop', command: 'htop', args: [], project: { name: 'x' }, programTitle: 'htop - load' }))
      .toBe('htop');
  });
});
