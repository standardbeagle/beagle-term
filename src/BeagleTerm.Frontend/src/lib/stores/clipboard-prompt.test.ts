import { describe, it, expect, vi, beforeEach } from 'vitest';

const h = vi.hoisted(() => ({ placement: 'in-place' as 'in-place' | 'dialog', hold: vi.fn(), release: vi.fn() }));
vi.mock('$lib/utils/question-placement', () => ({ placeQuestion: () => h.placement }));
vi.mock('./process-activity.svelte', () => ({ processActivity: { hold: h.hold, release: h.release } }));

import { clipboardPrompt } from './clipboard-prompt.svelte';

const asker = { el: {} as Element, activityId: 'process:p1' };

beforeEach(() => {
  clipboardPrompt.answer(false);
  h.hold.mockClear();
  h.release.mockClear();
});

describe('clipboardPrompt placement', () => {
  it('asks a terminal on screen in place, lighting its ring until the answer', async () => {
    h.placement = 'in-place';
    const answered = clipboardPrompt.ask({ kind: 'read' }, asker);
    expect(clipboardPrompt.current).toMatchObject({ kind: 'read', placement: 'in-place', askerEl: asker.el });
    expect(h.hold).toHaveBeenCalledWith('process:p1', 'Asking to read your clipboard', expect.any(String));
    clipboardPrompt.answer(true);
    await expect(answered).resolves.toBe(true);
    expect(h.release).toHaveBeenCalledWith('process:p1');
    expect(clipboardPrompt.current).toBeNull();
  });

  it('asks a terminal that is not on screen in a dialog, as before, holding nothing', async () => {
    h.placement = 'dialog';
    const answered = clipboardPrompt.ask({ kind: 'write', text: 'x' }, asker);
    expect(clipboardPrompt.current?.placement).toBe('dialog');
    expect(h.hold).not.toHaveBeenCalled();
    clipboardPrompt.answer(false);
    await expect(answered).resolves.toBe(false);
    expect(h.release).not.toHaveBeenCalled();
  });

  it('still refuses a second question while one waits', async () => {
    h.placement = 'in-place';
    void clipboardPrompt.ask({ kind: 'read' }, asker);
    await expect(clipboardPrompt.ask({ kind: 'read' }, asker)).resolves.toBe(false);
    expect(h.hold).toHaveBeenCalledTimes(1);
  });
});
