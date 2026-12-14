import { beforeEach, describe, expect, it } from 'vitest';
import { computerNameOf, hostIdentity, knownComputers, MAX_KNOWN_COMPUTERS, rememberedLabelOf } from './host-identity.svelte';

const DAY = 24 * 60 * 60 * 1000;

beforeEach(() => hostIdentity.reset());

function wired(stored: string | null) {
  const saved: string[] = [];
  hostIdentity.init({ load: (apply) => apply(stored), save: (v) => saved.push(v) });
  return saved;
}

describe('hostIdentity — the backend\'s computer names, remembered per key', () => {
  it('remembers the name a connect reported, and ignores blanks and non-strings', () => {
    hostIdentity.learn('beagle@100.64.0.12:22', 'basehub');
    hostIdentity.learn('x@y:22', '   ');
    hostIdentity.learn('x@y:22', 42);
    hostIdentity.learn('', 'nameless');
    expect(computerNameOf('beagle@100.64.0.12:22')).toBe('basehub');
    expect(computerNameOf('x@y:22')).toBeUndefined();
    expect(knownComputers()).toEqual([['beagle@100.64.0.12:22', 'basehub']]);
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

describe("hostIdentity — the backend's label, remembered per key", () => {
  it('keeps a label beside the name, saves both, and loads both back', () => {
    const saved = wired(null);
    hostIdentity.learn('k', 'box', 1_000);
    hostIdentity.learnLabel('k', 'alias', 2_000);
    hostIdentity.learnLabel('local', 'local', 2_000);
    expect(rememberedLabelOf('k')).toBe('alias');
    expect(computerNameOf('k')).toBe('box');
    expect(rememberedLabelOf('local')).toBeUndefined();
    hostIdentity.reset();
    hostIdentity.load(saved.at(-1)!);
    expect([computerNameOf('k'), rememberedLabelOf('k')]).toEqual(['box', 'alias']);
  });

  it('a key known only by its label is not a computer', () => {
    hostIdentity.learnLabel('dev@192.0.2.7:22', 'buildbox');
    expect(knownComputers()).toEqual([]);
  });

  it('a label learned before the stored names land keeps the stored name', () => {
    const saved: string[] = [];
    let apply: (v: string | null) => void = () => {};
    hostIdentity.init({ load: (a) => { apply = a; }, save: (v) => saved.push(v) });
    hostIdentity.learnLabel('k', 'alias');
    apply(JSON.stringify({ k: { name: 'box', at: 1 } }));
    expect([computerNameOf('k'), rememberedLabelOf('k')]).toEqual(['box', 'alias']);
  });
});

