import { describe, it, expect } from 'vitest';
import { addPromptMark, MAX_PROMPT_MARKS, type DisposableMarker } from './prompt-marks';

function marker(): DisposableMarker & { isDisposed: boolean } {
  const m = { isDisposed: false, dispose: () => { m.isDisposed = true; } };
  return m;
}

describe('addPromptMark', () => {
  it('drops entries whose marker xterm disposed (scrolled out of the scrollback)', () => {
    const prompts: Array<{ marker: ReturnType<typeof marker> }> = [];
    const first = { marker: marker() };
    const second = { marker: marker() };
    addPromptMark(prompts, first);
    addPromptMark(prompts, second);
    first.marker.isDisposed = true;

    const third = { marker: marker() };
    addPromptMark(prompts, third);

    expect(prompts).toEqual([second, third]);
  });

  it('caps the list, disposing the oldest marks it evicts', () => {
    const prompts: Array<{ marker: ReturnType<typeof marker> }> = [];
    const all = Array.from({ length: MAX_PROMPT_MARKS + 25 }, () => ({ marker: marker() }));
    for (const p of all) addPromptMark(prompts, p);

    expect(prompts).toHaveLength(MAX_PROMPT_MARKS);
    expect(prompts[0]).toBe(all[25]);
    expect(all[0].marker.isDisposed).toBe(true);
    expect(all[24].marker.isDisposed).toBe(true);
    expect(all[25].marker.isDisposed).toBe(false);
  });

  it('stays bounded over a long life of commands that scroll away', () => {
    const prompts: Array<{ marker: ReturnType<typeof marker> }> = [];
    for (let i = 0; i < 10_000; i++) {
      addPromptMark(prompts, { marker: marker() }, 50);
      // xterm trims the scrollback: everything but the newest few prompts is gone.
      for (const p of prompts.slice(0, -3)) p.marker.isDisposed = true;
    }
    expect(prompts.length).toBeLessThanOrEqual(4);
  });
});
