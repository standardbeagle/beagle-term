import { describe, expect, it, vi } from 'vitest';
import type { RpcError } from './rpc';
import { createHeldElsewhereWatch, heldVerdict, HELD_RECHECK_MS, type HolderFact, type StandingHeld } from './held-elsewhere-watch';

function rig(initial: StandingHeld[], list?: (smId: string) => { processes?: HolderFact[] } | null) {
  let standing = [...initial];
  const cleared: string[] = [];
  const released: string[] = [];
  const retargeted: Array<[string, string]> = [];
  const listed: string[] = [];
  let listener: ((p: HolderFact) => void) | null = null;
  let tick: (() => void) | null = null;
  const drop = (id: string) => { standing = standing.filter((s) => s.sessionId !== id); };
  const watch = createHeldElsewhereWatch({
    standing: () => standing,
    clear: (id) => { cleared.push(id); drop(id); },
    released: (id) => { released.push(id); drop(id); },
    retarget: (id, h) => {
      retargeted.push([id, h]);
      standing = standing.map((s) => (s.sessionId === id ? { ...s, holderClientId: h } : s));
    },
    listActivity: async (smId) => {
      listed.push(smId);
      const value = list?.(smId);
      return value ? { ok: true as const, value } : { ok: false as const, error: new Error('no') as RpcError };
    },
    on: (_type, fn) => { listener = fn; return () => { listener = null; }; },
    setInterval: (fn, ms) => { expect(ms).toBe(HELD_RECHECK_MS); tick = fn; return 1; },
    clearInterval: () => { tick = null; }
  });
  const offs = watch.subscribe();
  return {
    watch, cleared, released, retargeted, listed,
    frame: (p: HolderFact) => listener?.(p),
    tick: () => tick?.(),
    off: () => offs.forEach((o) => o()),
    standing: () => standing
  };
}

const card = (over: Partial<StandingHeld> = {}): StandingHeld =>
  ({ sessionId: 'p1', sessionManagerId: 'sm-1', holderClientId: 'other-window', ...over });

describe('heldVerdict', () => {
  it('ends on held here, on a release and on the terminal ending; follows a new holder; keeps on silence', () => {
    expect(heldVerdict({ held: 'you' }, 'h')).toEqual({ kind: 'clear', why: 'held-here' });
    expect(heldVerdict({ held: 'none' }, 'h')).toEqual({ kind: 'released' });
    expect(heldVerdict({ gone: true, held: 'none' }, 'h')).toEqual({ kind: 'clear', why: 'gone' });
    expect(heldVerdict({ held: 'other', holderClientId: 'h2' }, 'h')).toEqual({ kind: 'holder', holderClientId: 'h2' });
    expect(heldVerdict({ held: 'other', holderClientId: 'h' }, 'h')).toEqual({ kind: 'keep' });
    // An older daemon says nothing about holders: nothing is proven, the card stays.
    expect(heldVerdict({ processId: 'p1' }, 'h')).toEqual({ kind: 'keep' });
  });
});

describe('the held-elsewhere watch: process:activity', () => {
  it('the other window closing (held: none) clears the card and reattaches', () => {
    const r = rig([card()]);
    r.frame({ processId: 'p1', held: 'none' });
    expect(r.released).toEqual(['p1']);
    expect(r.standing()).toEqual([]);
  });

  it('this window holding it now (held: you) clears the card without another attach', () => {
    const r = rig([card()]);
    r.frame({ processId: 'p1', held: 'you' });
    expect(r.cleared).toEqual(['p1']);
    expect(r.released).toEqual([]);
  });

  it('the terminal ending (gone) clears the card', () => {
    const r = rig([card()]);
    r.frame({ processId: 'p1', gone: true, held: 'none' });
    expect(r.cleared).toEqual(['p1']);
  });

  it('a different holder keeps the card and points its Take over at the new holder', () => {
    const r = rig([card()]);
    r.frame({ processId: 'p1', held: 'other', holderClientId: 'phone' });
    expect(r.retargeted).toEqual([['p1', 'phone']]);
    expect(r.cleared).toEqual([]);
    r.frame({ processId: 'p1', held: 'other', holderClientId: 'phone' });
    expect(r.retargeted).toHaveLength(1);
  });

  it('ignores frames for terminals no card stands for, and stops listening when disposed', () => {
    const r = rig([card()]);
    r.frame({ processId: 'p2', held: 'none' });
    expect(r.released).toEqual([]);
    r.off();
    r.frame({ processId: 'p1', held: 'none' });
    expect(r.released).toEqual([]);
  });
});

describe('the held-elsewhere watch: the periodic re-check', () => {
  it('a missed release is found by the listing', async () => {
    const r = rig([card()], () => ({ processes: [{ processId: 'p1', held: 'none' }] }));
    r.tick();
    await vi.waitFor(() => expect(r.released).toEqual(['p1']));
    expect(r.listed).toEqual(['sm-1']);
  });

  it('a terminal missing from its own host\'s listing has ended', async () => {
    const r = rig([card()], () => ({ processes: [{ processId: 'other', held: 'none' }] }));
    await r.watch.recheck();
    expect(r.cleared).toEqual(['p1']);
  });

  it('proves nothing from an older daemon, a failed listing, or a listing of an unnamed host', async () => {
    const old = rig([card()], () => ({ processes: [{ processId: 'other' }] }));
    await old.watch.recheck();
    expect(old.cleared).toEqual([]);

    const failed = rig([card()], () => null);
    await failed.watch.recheck();
    expect(failed.cleared).toEqual([]);

    const unnamed = rig([card({ sessionManagerId: '' })], () => ({ processes: [{ processId: 'other', held: 'none' }] }));
    await unnamed.watch.recheck();
    expect(unnamed.cleared).toEqual([]);
  });

  it('asks nothing while no card stands', async () => {
    const r = rig([], () => ({ processes: [] }));
    await r.watch.recheck();
    expect(r.listed).toEqual([]);
  });

  it('a card still held elsewhere stays', async () => {
    const r = rig([card()], () => ({ processes: [{ processId: 'p1', held: 'other', holderClientId: 'other-window' }] }));
    await r.watch.recheck();
    expect(r.cleared).toEqual([]);
    expect(r.released).toEqual([]);
    expect(r.standing()).toHaveLength(1);
  });
});
