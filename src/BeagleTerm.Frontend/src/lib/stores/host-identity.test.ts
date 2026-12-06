import { beforeEach, describe, expect, it } from 'vitest';
import { computerNameOf, hostIdentity, knownComputers, MAX_KNOWN_COMPUTERS } from './host-identity.svelte';

const DAY = 24 * 60 * 60 * 1000;

beforeEach(() => hostIdentity.reset());

function wired(stored: string | null) {
  const saved: string[] = [];
  hostIdentity.init({ load: (apply) => apply(stored), save: (v) => saved.push(v) });
  return saved;
}

describe('hostIdentity — the backend\'s computer names, remembered per key', () => {
  it('remembers the name a connect reported, and ignores blanks and non-strings', () => {
    hostIdentity.learn('beagle@100.69.135.95:22', 'beagle-inspiron');
    hostIdentity.learn('x@y:22', '   ');
    hostIdentity.learn('x@y:22', 42);
    hostIdentity.learn('', 'nameless');
    expect(computerNameOf('beagle@100.69.135.95:22')).toBe('beagle-inspiron');
    expect(computerNameOf('x@y:22')).toBeUndefined();
    expect(knownComputers()).toEqual([['beagle@100.69.135.95:22', 'beagle-inspiron']]);
  });

  it('saves a new name, but not the same name seen again within a day', () => {
    const saved = wired(null);
    hostIdentity.learn('k', 'box', 1_000);
    hostIdentity.learn('k', 'box', 2_000);
    expect(saved).toHaveLength(1);
    hostIdentity.learn('k', 'box', 1_000 + DAY + 1);
    hostIdentity.learn('k', 'renamed-box', 1_000 + DAY + 2);
    expect(saved).toHaveLength(3);
    expect(JSON.parse(saved[2])).toEqual({ k: { name: 'renamed-box', at: 1_000 + DAY + 2 } });
  });

  it('never saves before the stored names have loaded', () => {
    const saved: string[] = [];
    let apply: ((v: string | null) => void) | undefined;
    hostIdentity.init({ load: (a) => { apply = a; }, save: (v) => saved.push(v) });
    hostIdentity.learn('early', 'box', 5);
    expect(saved).toEqual([]);
    apply!(JSON.stringify({ old: { name: 'old-box', at: 1 } }));
    // The early name is kept beside the stored ones, and that change is saved once.
    expect(computerNameOf('old')).toBe('old-box');
    expect(computerNameOf('early')).toBe('box');
    expect(saved).toHaveLength(1);
  });

  it('reads a corrupt or malformed preference as nothing', () => {
    wired('{not json');
    expect(knownComputers()).toEqual([]);
    hostIdentity.reset();
    wired(JSON.stringify({ a: { name: 7 }, b: null, c: { name: 'ok' } }));
    expect(knownComputers()).toEqual([['c', 'ok']]);
  });

  it('is bounded, dropping the least recently seen', () => {
    for (let i = 0; i <= MAX_KNOWN_COMPUTERS; i++) hostIdentity.learn(`k${i}`, `box${i}`, i + 1);
    expect(knownComputers()).toHaveLength(MAX_KNOWN_COMPUTERS);
    expect(computerNameOf('k0')).toBeUndefined();
    expect(computerNameOf(`k${MAX_KNOWN_COMPUTERS}`)).toBe(`box${MAX_KNOWN_COMPUTERS}`);
  });
});
