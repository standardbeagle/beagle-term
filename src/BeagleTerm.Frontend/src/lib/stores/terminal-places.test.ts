import { describe, it, expect, afterEach } from 'vitest';
import { terminalPlaces } from './terminal-places.svelte';

afterEach(() => terminalPlaces.clear());

describe('terminalPlaces — the directory facts the daemon sends', () => {
  it('keeps the directory, its source and when it was observed (by this page\'s clock)', () => {
    terminalPlaces.note('p', { project: { key: 'k', name: 'beagle-term', branch: 'main' }, folder: null,
      cwd: '/w/beagle-term', cwdSource: 'agent', cwdObservedAgoMs: 12_000, startedIn: '/w/site' }, false, 100_000);
    const dir = terminalPlaces.of('p')?.dir;
    expect(dir).toMatchObject({ cwd: '/w/beagle-term', source: 'agent', observedAt: 88_000, startedIn: '/w/site' });
  });

  it('a re-sent fact keeps when it was first seen', () => {
    terminalPlaces.note('p', { folder: 'x', cwd: '/w/x', cwdSource: 'osc7', cwdObservedAgoMs: 0 }, false, 1000);
    terminalPlaces.note('p', { folder: 'x', cwd: '/w/x', cwdSource: 'osc7', cwdObservedAgoMs: 0 }, false, 9000);
    expect(terminalPlaces.of('p')?.dir?.observedAt).toBe(1000);
  });

  it('an unknown place has no directory, and an unknown source word is ignored', () => {
    terminalPlaces.note('p', { folder: null, cwd: null, cwdSource: 'unknown' });
    expect(terminalPlaces.of('p')?.dir).toMatchObject({ cwd: null, source: 'unknown' });
    terminalPlaces.note('q', { folder: 'f', cwd: '/x', cwdSource: 'guess' });
    expect(terminalPlaces.of('q')?.dir).toBeUndefined();
  });

  it('a terminal that has gone keeps its last directory for `last in …`', () => {
    terminalPlaces.note('p', { folder: 'f', cwd: '/w/f', cwdSource: 'foreground' });
    terminalPlaces.forget('p');
    expect(terminalPlaces.of('p')).toBeUndefined();
    expect(terminalPlaces.lastOf('p')?.cwd).toBe('/w/f');
  });

  it('a push from an older daemon (no project, no folder, no directory) changes nothing', () => {
    terminalPlaces.note('p', { project: { key: 'k', name: 'n', branch: 'b' }, folder: null, cwd: '/w', cwdSource: 'osc7' });
    const before = terminalPlaces.of('p');
    terminalPlaces.note('p', {});
    expect(terminalPlaces.of('p')).toBe(before);
  });
});
