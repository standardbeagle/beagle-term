import { describe, it, expect } from 'vitest';
import { agoWords, cwdSlot, placeSourceLine, startedInLine } from './place-display';
import type { PlaceView } from '$lib/stores/process-identity';

const view = (over: Partial<PlaceView> = {}): PlaceView => ({
  cwd: '/home/u/work/core/beagle-term', project: 'beagle-term', branch: 'main', source: 'agent', observedAt: 0,
  startedIn: '/home/u/work/client/client-site', remoteHost: null, home: '/home/u', platform: 'linux', ...over
});

describe('the cwd slot', () => {
  it('shows the path with home collapsed, elided in the middle to its room', () => {
    expect(cwdSlot(view()).text).toBe('~/work/core/beagle-term');
    expect(cwdSlot(view(), 18).text).toBe('~/…/beagle-term');
  });
  it('never vanishes: a dash when nothing is known, `location unknown` behind ssh', () => {
    expect(cwdSlot(view({ cwd: null, source: null }))).toMatchObject({ text: '—', faint: true, hasPath: false });
    expect(cwdSlot(view({ cwd: null, source: 'pending' })).text).toBe('—');
    expect(cwdSlot(view({ cwd: null, source: 'unknown' })).text).toBe('location unknown');
  });
  it('an ended terminal says where it was last', () => {
    expect(cwdSlot(view({ source: 'last' })).text).toBe('last in ~/work/core/beagle-term');
  });
  it('in words, as a launch header says where it runs: "in ~/…", still "last in" once ended, nothing for no path', () => {
    expect(cwdSlot(view(), undefined, { inWords: true }).text).toBe('in ~/work/core/beagle-term');
    expect(cwdSlot(view({ source: 'start' }), undefined, { inWords: true }).text).toBe('in ~/work/core/beagle-term');
    expect(cwdSlot(view({ source: 'last' }), undefined, { inWords: true }).text).toBe('last in ~/work/core/beagle-term');
    expect(cwdSlot(view({ cwd: null, source: null }), undefined, { inWords: true }).text).toBe('—');
  });
});

describe('the place card', () => {
  it('says which fact placed it, and how long ago', () => {
    expect(placeSourceLine(view({ observedAt: 0 }), 12_000)).toBe("live · the agent's own report · 12 s ago");
    expect(placeSourceLine(view({ source: 'last', observedAt: undefined }), 0)).toBe('last seen before it ended');
  });
  it('shows where it started only when that is somewhere else', () => {
    expect(startedInLine(view())).toBe('started in ~/work/client/client-site');
    expect(startedInLine(view({ startedIn: '/home/u/work/core/beagle-term' }))).toBeNull();
  });
  it('words an age', () => {
    expect(agoWords(0, 59_000)).toBe('59 s ago');
    expect(agoWords(0, 4 * 60_000)).toBe('4 min ago');
    expect(agoWords(0, 3 * 3_600_000)).toBe('3 h ago');
  });
});
