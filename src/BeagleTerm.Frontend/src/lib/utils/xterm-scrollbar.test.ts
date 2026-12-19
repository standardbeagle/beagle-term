import { describe, expect, it, vi } from 'vitest';
import { keepScrollbarVisible, SCROLLBAR_VISIBLE } from './xterm-scrollbar';

describe('keepScrollbarVisible', () => {
  it("sets the viewport's vertical scrollbar to Visible", () => {
    const updateOptions = vi.fn();
    const terminal = { _core: { _viewport: { _scrollableElement: { updateOptions } } } };

    expect(keepScrollbarVisible(terminal)).toBe(true);
    expect(updateOptions).toHaveBeenCalledWith({ vertical: SCROLLBAR_VISIBLE });
    // VS Code's ScrollbarVisibility: Auto = 1, Hidden = 2, Visible = 3.
    expect(SCROLLBAR_VISIBLE).toBe(3);
  });

  it('does nothing, and says so, when xterm has no such viewport (unopened, or a later xterm)', () => {
    expect(keepScrollbarVisible({})).toBe(false);
    expect(keepScrollbarVisible({ _core: {} })).toBe(false);
    expect(keepScrollbarVisible({ _core: { _viewport: {} } })).toBe(false);
    expect(keepScrollbarVisible(null)).toBe(false);
  });

  it('never throws into terminal setup', () => {
    const terminal = {
      _core: { _viewport: { _scrollableElement: { updateOptions: () => { throw new Error('moved'); } } } },
    };
    expect(keepScrollbarVisible(terminal)).toBe(false);
  });
});
