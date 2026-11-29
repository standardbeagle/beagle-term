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
