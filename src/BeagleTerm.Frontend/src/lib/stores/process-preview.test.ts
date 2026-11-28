import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';

const tryRequest = vi.fn();
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => tryRequest(...a) }));

import { processPreview, PREVIEW_INTERVAL_MS, PREVIEW_MAX_TYPING_DEFER_MS } from './process-preview.svelte';
import { noteUserInput, resetUserInput } from '$lib/terminal/input-activity';
import { pageVisibility } from './page-visibility.svelte';

const reply = (previews: Record<string, { lines: string[] }>) => ({ ok: true, value: { result: { previews } } });

describe('processPreview', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    tryRequest.mockReset();
    processPreview.reset();
  });
  afterEach(() => {
    resetUserInput();
    pageVisibility.setMinimized(false);
    processPreview.reset();
    vi.useRealTimers();
  });

  it('asks once for exactly the watched processes, grouped by session manager', async () => {
    tryRequest.mockResolvedValue(reply({ d1: { lines: ['a', 'b'] } }));
    const release1 = processPreview.watch('d1', 'sm-a');
    const release2 = processPreview.watch('d2', 'sm-b');
    await vi.advanceTimersByTimeAsync(0);

    const calls = tryRequest.mock.calls.map((c) => c[1]);
    expect(calls).toContainEqual({ processIds: ['d1'], sessionManagerId: 'sm-a' });
    expect(calls).toContainEqual({ processIds: ['d2'], sessionManagerId: 'sm-b' });
    release1();
    release2();
  });

  it('exposes the answer, and keeps the last one when a poll misses', async () => {
    tryRequest.mockResolvedValueOnce(reply({ d1: { lines: ['hello'] } }));
    const release = processPreview.watch('d1', 'sm');
    await vi.advanceTimersByTimeAsync(0);
    expect(processPreview.get('d1')?.lines).toEqual(['hello']);

    tryRequest.mockResolvedValueOnce({ ok: false, error: new Error('old daemon') });
    await vi.advanceTimersByTimeAsync(PREVIEW_INTERVAL_MS);
    expect(processPreview.get('d1')?.lines).toEqual(['hello']); // a transient miss must not blank the card
    release();
  });

  it('skips interval ticks while the user is typing, but never for longer than the bound', async () => {
    tryRequest.mockResolvedValue(reply({}));
    const release = processPreview.watch('d1');
    await vi.advanceTimersByTimeAsync(0);
    const afterFirst = tryRequest.mock.calls.length;

    // Typing through three ticks: none of them polls.
    for (let i = 0; i < 3; i++) {
      await vi.advanceTimersByTimeAsync(PREVIEW_INTERVAL_MS - 100);
      noteUserInput(); // a key just before the tick
      await vi.advanceTimersByTimeAsync(100);
    }
    expect(tryRequest.mock.calls.length).toBe(afterFirst);

    // Still typing, past the bound: the card is refreshed anyway.
    const ticks = Math.ceil(PREVIEW_MAX_TYPING_DEFER_MS / PREVIEW_INTERVAL_MS) + 1;
    for (let i = 0; i < ticks; i++) {
      await vi.advanceTimersByTimeAsync(PREVIEW_INTERVAL_MS - 100);
      noteUserInput(); // a key just before the tick
      await vi.advanceTimersByTimeAsync(100);
    }
    expect(tryRequest.mock.calls.length).toBeGreaterThan(afterFirst);
    release();
  });

  it('polls on an interval only while something is watched', async () => {
    tryRequest.mockResolvedValue(reply({}));
    const release = processPreview.watch('d1');
    await vi.advanceTimersByTimeAsync(0);
    const afterFirst = tryRequest.mock.calls.length;

    await vi.advanceTimersByTimeAsync(PREVIEW_INTERVAL_MS * 3);
    expect(tryRequest.mock.calls.length).toBeGreaterThan(afterFirst);

    release();
    const afterRelease = tryRequest.mock.calls.length;
    await vi.advanceTimersByTimeAsync(PREVIEW_INTERVAL_MS * 3);
    expect(tryRequest.mock.calls.length).toBe(afterRelease);
  });

  it('does not poll while the window is minimized, and polls at once on restore', async () => {
    tryRequest.mockResolvedValue(reply({ d1: { lines: ['x'] } }));
    const release = processPreview.watch('d1');
    await vi.advanceTimersByTimeAsync(0);

    pageVisibility.setMinimized(true);
    const whileMinimized = tryRequest.mock.calls.length;
    await vi.advanceTimersByTimeAsync(PREVIEW_INTERVAL_MS * 5);
    expect(tryRequest.mock.calls.length).toBe(whileMinimized);

    pageVisibility.setMinimized(false);
    await vi.advanceTimersByTimeAsync(0);
    expect(tryRequest.mock.calls.length).toBe(whileMinimized + 1);
    release();
  });

  it('keeps the same object for a screen that did not change, so its card does not re-render', async () => {
    // A fresh object per reply, as the wire gives: equal content, different identity.
    tryRequest.mockImplementation(async () => reply({ d1: { lines: ['same'] } }));
    const release = processPreview.watch('d1');
    await vi.advanceTimersByTimeAsync(0);
    const first = processPreview.get('d1');
    await vi.advanceTimersByTimeAsync(PREVIEW_INTERVAL_MS);
    expect(processPreview.get('d1')).toBe(first);

    tryRequest.mockImplementation(async () => reply({ d1: { lines: ['changed'] } }));
    await vi.advanceTimersByTimeAsync(PREVIEW_INTERVAL_MS);
    expect(processPreview.get('d1')?.lines).toEqual(['changed']);
    release();
  });

  it('a released watch is not released twice (a second card for the same process keeps polling)', async () => {
    tryRequest.mockResolvedValue(reply({}));
    const a = processPreview.watch('d1');
    const b = processPreview.watch('d1');
    a();
    a();
    const before = tryRequest.mock.calls.length;
    await vi.advanceTimersByTimeAsync(PREVIEW_INTERVAL_MS * 2);
    expect(tryRequest.mock.calls.length).toBeGreaterThan(before);
    b();
  });
});
