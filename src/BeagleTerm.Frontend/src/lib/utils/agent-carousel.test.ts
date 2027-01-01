import { describe, it, expect } from 'vitest';
import type { Surface } from '$lib/stores/surfaces.svelte';
import { carouselItems, carouselStripText, nextCurrent, stepIndex } from './agent-carousel';

/** What stands above an agent's terminal, in what order, and which card is current after the list changes. */

const surface = (id: string, extra: Partial<Surface> = {}): Surface => ({
  id, ownerProcessId: 'p-agent', kind: 'markdown', title: `Surface ${id}`, placement: 'pinned', data: { text: id },
  actions: [], state: 'open', seq: 1, sessionManagerId: 'sm1', ...extra
} as Surface);
const at = (time: string) => ({ updatedAt: `2026-12-01T${time}:00Z` });
const ids = (items: { surface: Surface }[]) => items.map((i) => i.surface.id);

describe('carouselItems', () => {
  it("holds only this agent's notes, newest first", () => {
    const notes = [surface('old', at('08:00')), surface('new', at('11:00')), surface('theirs', { ownerProcessId: 'p-other' })];
    expect(ids(carouselItems(notes, ['p-agent']))).toEqual(['new', 'old']);
    expect(carouselItems(notes, [])).toEqual([]);
    expect(carouselItems(notes, [null, undefined])).toEqual([]);
  });

  it('never a panel (its pane\'s tab), an inline or closed one, or one that asks (the window\'s panel has it)', () => {
    const list = [
      surface('pinned'),
      surface('panel', { placement: 'panel' }),
      surface('inline', { placement: 'inline' }),
      surface('closed', { state: 'closed' }),
      surface('asks', { review: { state: 'pending', since: '2026-12-01T09:00:00Z' } }),
      surface('interview', { kind: 'frame', data: { app: 'beagle-interview/1' } })
    ];
    for (const asked of ['post', 'legacy'] as const)
      expect(ids(carouselItems(list, ['p-agent'], (s) => (s.review || s.kind === 'frame' ? asked : 'display')))).toEqual(['pinned']);
  });
});

describe('carouselItems of a chat', () => {
  it('holds its panels too, and still none that is closed or asks', () => {
    const list = [
      surface('pinned', at('08:00')),
      surface('panel', { placement: 'panel', ...at('09:00') }),
      surface('closed', { placement: 'panel', state: 'closed' }),
      surface('asks', { placement: 'panel', review: { state: 'pending', since: '2026-12-01T09:00:00Z' } })
    ];
    const items = carouselItems(list, ['p-agent'], (s) => (s.review ? 'post' : 'display'), true);
    expect(ids(items)).toEqual(['panel', 'pinned']);
    expect(carouselStripText(items)).toBe('2 cards');
  });
});

describe('nextCurrent', () => {
  const [a, b, c] = [surface('a', at('09:00')), surface('b', at('09:10')), surface('c', at('09:20'))];
  const list = (...notes: Surface[]) => carouselItems(notes, ['p-agent']);
  const known = (...notes: Surface[]) => new Set(list(...notes).map((i) => i.key));
  const keyOf = (s: Surface) => list(s)[0].key;

  it('starts on the first card, and is null with nothing to show', () => {
    expect(nextCurrent(list(a, b), null, new Set(), false)).toBe(keyOf(b));
    expect(nextCurrent([], 'x', new Set(['x']), false)).toBeNull();
  });

  it('makes a card that arrived current, not under a user who is working in the carousel', () => {
    expect(nextCurrent(list(a, b, c), keyOf(a), known(a, b), false)).toBe(keyOf(c));
    expect(nextCurrent(list(a, b, c), keyOf(a), known(a, b), true)).toBe(keyOf(a));
  });

  it('gives way to the first card when the current one left', () => {
    expect(nextCurrent(list(b, c), keyOf(a), known(a, b, c), false)).toBe(keyOf(c));
  });
});

describe('stepIndex and the strip', () => {
  it('wraps round both ways', () => {
    expect(stepIndex(0, -1, 3)).toBe(2);
    expect(stepIndex(2, 1, 3)).toBe(0);
    expect(stepIndex(1, 1, 3)).toBe(2);
    expect(stepIndex(0, 1, 0)).toBe(0);
  });

  it('says how many notes', () => {
    const items = carouselItems([surface('a'), surface('b')], ['p-agent']);
    expect(carouselStripText(items)).toBe('2 pinned notes');
    expect(carouselStripText(items.slice(1))).toBe('1 pinned note');
  });
});
