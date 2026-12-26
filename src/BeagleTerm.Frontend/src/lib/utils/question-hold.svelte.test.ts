import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createQuestionHold, HOLD_MS, ownActs } from './question-hold.svelte';

const press = () => new Event('keydown');
const q = (id: string) => ({ key: id, as: id });

beforeEach(() => { vi.useFakeTimers(); });
afterEach(() => { vi.useRealTimers(); });

describe('createQuestionHold', () => {
  it('a first question after none is held, and spoken of only when a press was dropped', () => {
    const hold = createQuestionHold();
    hold.shows(null, () => false);
    hold.shows(q('a'), () => false);
    expect(hold.said).toBe(false);
    expect(hold.blocks(press())).toBe(true);
    expect(hold.said).toBe(true);
    vi.advanceTimersByTime(HOLD_MS);
    expect(hold.blocks(press())).toBe(false);
  });

  it('one that went by itself is said at once; one this page answered holds nothing', () => {
    const hold = createQuestionHold();
    hold.shows(q('a'), () => false);
    hold.shows(q('b'), () => false);
    expect(hold.said).toBe(true);
    ownActs.mark('b');
    hold.shows(q('c'), () => false);
    expect(hold.said).toBe(false);
    expect(hold.blocks(press())).toBe(false);
  });

  it('one the user chose is ready at once, though it had just come by itself; the same press never answers it', () => {
    const hold = createQuestionHold();
    hold.replaced(false);
    hold.chosen();
    expect(hold.said).toBe(false);
    expect(hold.blocks(press())).toBe(false);
    expect(hold.blocks(Object.assign(new Event('click'), { detail: 2 }))).toBe(true);
    expect(hold.blocks(Object.assign(new Event('keydown'), { repeat: true }))).toBe(true);
  });

  it('a press on something that stayed does not count for its leaving by itself later', () => {
    const hold = createQuestionHold();
    hold.shows(q('panel'), () => false);
    ownActs.mark('panel');
    vi.advanceTimersByTime(60_000);
    hold.shows(q('next'), () => false);
    expect(hold.blocks(press())).toBe(true);
  });
});
