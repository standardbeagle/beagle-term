import { describe, it, expect, beforeEach } from 'vitest';
import {
  createOutputGate,
  HIDDEN_FLUSH_MS,
  HIDDEN_MAX_DEFER_MS,
  TYPING_FLUSH_MS,
  VISIBLE_FLUSH_MS,
  type OutputGate,
  type OutputGateTimers
} from './output-gate';

/** Manual clock + timers: `advance` runs what falls due, in order. */
function fakeTime() {
  let now = 0;
  let nextId = 1;
  const pending = new Map<number, { at: number; fn: () => void }>();
  const timers: OutputGateTimers = {
    set(fn, ms) {
      const id = nextId++;
      pending.set(id, { at: now + ms, fn });
      return id;
    },
    clear(h) {
      pending.delete(h as number);
    }
  };
  function advance(ms: number) {
    const end = now + ms;
    for (;;) {
      const due = [...pending.entries()].filter(([, t]) => t.at <= end).sort((a, b) => a[1].at - b[1].at)[0];
      if (!due) break;
      pending.delete(due[0]);
      now = due[1].at;
      due[1].fn();
    }
    now = end;
  }
  return { timers, advance, now: () => now, pendingCount: () => pending.size };
}

const bytes = (s: string) => new TextEncoder().encode(s);
const text = (b: Uint8Array) => new TextDecoder().decode(b);

describe('output gate', () => {
  let t: ReturnType<typeof fakeTime>;
  let written: string[];
  let discarded: number;
  let resyncs: number;
  let typing: boolean;
  let gate: OutputGate;

  beforeEach(() => {
    t = fakeTime();
    written = [];
    discarded = 0;
    resyncs = 0;
    typing = false;
    gate = createOutputGate({
      write: (chunks) => written.push(chunks.map((c) => text(c.data)).join('')),
      discard: (n) => { discarded += n; },
      resync: () => { resyncs++; },
      isTyping: () => typing,
      now: t.now,
      timers: t.timers
    }, { holdCapBytes: 10 });
  });

  it('writes at once while live — the focused terminal is never delayed', () => {
    gate.push(bytes('a'));
    gate.push(bytes('b'));
    expect(written).toEqual(['a', 'b']);
    expect(t.pendingCount()).toBe(0);
  });

  it('coalesces a visible, unfocused terminal into one write per frame', () => {
    gate.setMode('visible');
    gate.push(bytes('a'));
    gate.push(bytes('b'));
    gate.push(bytes('c'));
    expect(written).toEqual([]);
    t.advance(VISIBLE_FLUSH_MS);
    expect(written).toEqual(['abc']);
  });

  it('keeps the frames of one batch apart, each with its number', () => {
    const batches: Array<Array<[string, number | undefined]>> = [];
    const g = createOutputGate({
      write: (chunks) => batches.push(chunks.map((c) => [text(c.data), c.seq])),
      discard: () => {}, resync: () => {}, isTyping: () => false, now: t.now, timers: t.timers
    });
    g.setMode('visible');
    g.push(new TextEncoder().encode('a'), 4);
    g.push(new TextEncoder().encode('b'), 6);
    g.flush();
    expect(batches).toEqual([[['a', 4], ['b', 6]]]);
  });

  it('slows a visible terminal while the user types elsewhere', () => {
    gate.setMode('visible');
    typing = true;
    gate.push(bytes('a'));
    t.advance(VISIBLE_FLUSH_MS);
    expect(written).toEqual([]);
    t.advance(TYPING_FLUSH_MS - VISIBLE_FLUSH_MS);
    expect(written).toEqual(['a']);
  });

  it('holds a hidden terminal and batches it about once a second', () => {
    gate.setMode('hidden');
    gate.push(bytes('ab'));
    t.advance(HIDDEN_FLUSH_MS - 1);
    gate.push(bytes('c'));
    expect(written).toEqual([]);
    t.advance(1);
    expect(written).toEqual(['abc']);
  });

  it('defers a hidden flush while typing, but only up to the bound', () => {
    gate.setMode('hidden');
    typing = true;
    gate.push(bytes('x'));
    t.advance(HIDDEN_FLUSH_MS);
    expect(written).toEqual([]);
    t.advance(HIDDEN_MAX_DEFER_MS);
    expect(written).toEqual(['x']);
  });

  it('a hidden terminal that overflows drops and acknowledges, then resyncs when seen', () => {
    gate.setMode('hidden');
    gate.push(bytes('123456'));
    gate.push(bytes('7890AB')); // 12 > cap 10
    expect(gate.lost).toBe(true);
    expect(discarded).toBe(12);
    gate.push(bytes('more'));
    expect(discarded).toBe(16); // everything after is dropped too, never held
    expect(gate.held).toBe(0);
    t.advance(HIDDEN_FLUSH_MS * 10);
    expect(written).toEqual([]); // nothing parsed while hidden

    gate.setMode('visible');
    expect(resyncs).toBe(1);
    expect(gate.lost).toBe(false);
    gate.push(bytes('screen'));
    t.advance(VISIBLE_FLUSH_MS);
    expect(written).toEqual(['screen']);
  });

  it('behind the lock screen it writes once a second, and a burst past the cap is written, never dropped', () => {
    gate.setMode('resting');
    gate.push(bytes('12'));
    t.advance(HIDDEN_FLUSH_MS - 1);
    expect(written).toEqual([]);
    t.advance(1);
    expect(written).toEqual(['12']);
    gate.push(bytes('123456'));
    gate.push(bytes('7890AB')); // 12 > cap 10
    expect(written).toEqual(['12', '1234567890AB']);
    expect(gate.lost).toBe(false);
    expect(discarded).toBe(0);
    expect(t.pendingCount()).toBe(0);
    gate.push(bytes('more'));
    gate.setMode('visible');
    expect(written).toEqual(['12', '1234567890AB', 'more']);
    expect(resyncs).toBe(0);
  });

  it('shows held output at once when the terminal is seen again', () => {
    gate.setMode('hidden');
    gate.push(bytes('held'));
    gate.setMode('live');
    expect(written).toEqual(['held']);
    expect(resyncs).toBe(0);
  });

  it('keeps stream order when focus arrives with output held', () => {
    gate.setMode('visible');
    gate.push(bytes('a'));
    gate.setMode('live');
    gate.push(bytes('b'));
    expect(written).toEqual(['a', 'b']);
  });

  it('reset forgets held output without acknowledging it', () => {
    gate.setMode('hidden');
    gate.push(bytes('old'));
    gate.reset();
    t.advance(HIDDEN_FLUSH_MS);
    expect(written).toEqual([]);
    expect(discarded).toBe(0);
  });

  it('end writes what is held, passes the rest through, and reports a skip', () => {
    gate.setMode('hidden');
    gate.push(bytes('last'));
    expect(gate.end()).toBe(false);
    expect(written).toEqual(['last']);
    gate.push(bytes('tail'));
    expect(written).toEqual(['last', 'tail']);

    const g2 = createOutputGate({
      write: () => {}, discard: () => {}, resync: () => { resyncs++; }, isTyping: () => false,
      now: t.now, timers: t.timers
    }, { holdCapBytes: 2 });
    g2.setMode('hidden');
    g2.push(bytes('overflow'));
    expect(g2.end()).toBe(true);
    expect(resyncs).toBe(0); // no screen to resync from after an exit
  });

  it('dispose cancels pending work', () => {
    gate.setMode('visible');
    gate.push(bytes('a'));
    gate.dispose();
    t.advance(1000);
    expect(written).toEqual([]);
    expect(t.pendingCount()).toBe(0);
  });
});
