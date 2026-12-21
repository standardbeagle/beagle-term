import { describe, it, expect } from 'vitest';
import { nextPlace, parsePlace, placeJson, placeOf, samePlace } from './process-place';
import { placesToRecord } from '$lib/stores/process-places.svelte';
import type { DesktopProcess } from '$lib/types/desktop';

const repo = { state: 'repo' as const, root: '/w/app', mainRoot: '/w/app', branch: 'main', originUrl: 'github.com/acme/app', projectKey: 'origin:github.com/acme/app' };

describe('a process place', () => {
  it('round-trips through the JSON its row stores', () => {
    const place = placeOf('/w/app/src', repo)!;
    expect(parsePlace(placeJson(place))).toEqual(place);
    expect(parsePlace(JSON.parse(placeJson(place)))).toEqual(place);
  });

  it('keeps nothing from a failed read, and nothing at all from junk', () => {
    expect(placeOf(undefined, { state: 'error' })).toBeUndefined();
    expect(placeOf('/w', { state: 'error' })).toEqual({ cwd: '/w' });
    expect(parsePlace('not json')).toBeUndefined();
    expect(parsePlace('[1,2]')).toBeUndefined();
    expect(parsePlace(null)).toBeUndefined();
    expect(parsePlace({ cwd: 42, repo: { state: 'repo' } })).toBeUndefined();
  });

  it('says a folder in no repository is in none', () => {
    expect(placeOf('/work', { state: 'none' })).toEqual({ cwd: '/work', repo: { state: 'none' } });
  });

  it('keeps the repository for the same directory reported without one, and drops it for another', () => {
    const last = placeOf('/w/app', repo);
    expect(nextPlace(last, { cwd: '/w/app' })).toEqual(last);
    expect(nextPlace(last, { cwd: '/work' })).toEqual({ cwd: '/work' });
    expect(nextPlace(last, undefined)).toBeUndefined();
  });

  it('compares by content, whatever order the fields arrived in', () => {
    expect(samePlace({ repo: { ...repo }, cwd: '/w' }, { cwd: '/w', repo })).toBe(true);
    expect(samePlace({ cwd: '/w' }, { cwd: '/x' })).toBe(false);
  });
});

describe('what the recorder records', () => {
  const proc = (p: Partial<DesktopProcess>): DesktopProcess =>
    ({ id: 'p', name: 'n', type: 'powershell', command: '', state: 'running', startedAt: '', ...p }) as DesktopProcess;

  it("a shell's live directory and repository; nothing when its session is gone", () => {
    const managers = new Map([['sm1', { cwd: '/w/app/src', repo }]]);
    const get = (id: string) => managers.get(id);
    expect(placesToRecord([proc({ id: 'a', sessionManagerId: 'sm1' })], get)).toEqual([['a', { cwd: '/w/app/src', repo }]]);
    // Recorded already: nothing to send.
    expect(placesToRecord([proc({ id: 'a', sessionManagerId: 'sm1', lastPlace: { cwd: '/w/app/src', repo } })], get)).toEqual([]);
    // Its host is down: the last place stands.
    expect(placesToRecord([proc({ id: 'a', sessionManagerId: 'gone', lastPlace: { cwd: '/w/app/src', repo } })], get)).toEqual([]);
  });

  it("a tile's launch directory and repository; never an agent's or a browser panel's", () => {
    const none = () => undefined;
    expect(placesToRecord([proc({ id: 't', type: 'pty', startCwd: '/w/app', startRepo: repo })], none)).toEqual([['t', { cwd: '/w/app', repo }]]);
    // After a reload the tile knows only its directory: the recorded repository for it is kept.
    expect(placesToRecord([proc({ id: 't', type: 'pty', startCwd: '/w/app', lastPlace: { cwd: '/w/app', repo } })], none)).toEqual([]);
    const managers = () => ({ cwd: '/w' });
    expect(placesToRecord([proc({ id: 'g', type: 'agent', sessionManagerId: 'sm1' }), proc({ id: 'b', type: 'browser', sessionManagerId: 'sm1' })], managers)).toEqual([]);
  });
});
