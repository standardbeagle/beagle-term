import { describe, expect, it } from 'vitest';
import { cornerEdge, cornerFaded, cornerVisible } from './pane-corner';

describe('the pane corner', () => {
  it('shows only when it carries something: never an empty box', () => {
    expect(cornerVisible({ needsYou: 0, undo: false, listOpen: false })).toBe(false);
    expect(cornerVisible({ needsYou: 1, undo: false, listOpen: false })).toBe(true);
    expect(cornerVisible({ needsYou: 0, undo: true, listOpen: false })).toBe(true);
    expect(cornerVisible({ needsYou: 0, undo: false, listOpen: true })).toBe(true);
  });

  it('sits away from the newest output: the top corner with the entry at the bottom, the bottom one with it at the top', () => {
    expect(cornerEdge(false)).toBe('top');
    expect(cornerEdge(true)).toBe('bottom');
  });

  it('fades while the output under it scrolls, unless the user is on it or something in it needs them', () => {
    const base = { scrolling: true, hovered: false, focused: false, needsYou: 0 };
    expect(cornerFaded(base)).toBe(true);
    expect(cornerFaded({ ...base, scrolling: false })).toBe(false);
    expect(cornerFaded({ ...base, hovered: true })).toBe(false);
    expect(cornerFaded({ ...base, focused: true })).toBe(false);
    expect(cornerFaded({ ...base, needsYou: 1 })).toBe(false);
  });
});
