import { describe, expect, it } from 'vitest';
import { createHistoryKeys, type ReverseSearchView } from './command-history-keys';
import type { HistoryMatch, HistorySearchStep } from '$lib/stores/history-search';

/**
 * The bar's history keys against a fake host. The fake answers the daemon's search contract with the simplest
 * possible matcher — which entry is "right" is ps-bash's HistorySearch (tested there); what these pin is the key
 * handling: which keys search, which recall, what is kept and restored.
 */
function setup(history: string[], initial = '') {
  let line = initial;
  let plainIndex = history.length;
  const steps: HistorySearchStep[] = [];
  const runs: string[] = [];
  let view: ReverseSearchView | null = null;
  const search = async (step: HistorySearchStep): Promise<HistoryMatch | null> => {
    steps.push(step);
    const from = step.from ?? history.length;
    if (step.mode === 'reverse') {
      if (!step.query) return null;
      for (let i = Math.min(from, history.length) - 1; i >= 0; i--) {
        const at = history[i].indexOf(step.query);
        if (at >= 0 && history[i] !== step.shown) return { index: i, command: history[i], matchStart: at };
      }
      return null;
    }
    if (step.direction === 'forward') {
      for (let i = from + 1; i < history.length; i++)
        if (history[i].startsWith(step.query) && history[i] !== step.shown) return { index: i, command: history[i], matchStart: 0 };
      return null;
    }
    for (let i = Math.min(from, history.length) - 1; i >= 0; i--)
      if (history[i].startsWith(step.query) && history[i] !== step.shown) return { index: i, command: history[i], matchStart: 0 };
    return null;
  };
  const keys = createHistoryKeys({
    getLine: () => line,
    setLine: (v) => { line = v; },
    search,
    plainUp: () => { plainIndex = Math.max(0, plainIndex - 1); line = history[plainIndex] ?? ''; },
    plainDown: () => { plainIndex = Math.min(history.length, plainIndex + 1); line = history[plainIndex] ?? ''; },
    resetPlain: () => { plainIndex = history.length; },
    run: (l) => { runs.push(l); line = ''; },
    onSearchChange: (v) => { view = v; },
  });
  const type = (text: string) => { line = text; keys.noteInput(text); };
  const press = async (key: string, mods: { ctrlKey?: boolean; shiftKey?: boolean } = {}, ctx = {}) => {
    const outcome = keys.handleKey({ key, ...mods }, ctx);
    await keys.settled();
    return outcome;
  };
  return { keys, press, type, steps, runs, line: () => line, view: () => view };
}

const HIST = ['git status', 'ls -la', 'git commit -m wip', 'echo hi', 'git push'];

describe('prefix ↑/↓', () => {
  it('searches for entries starting with the typed text, older on each ↑', async () => {
    const t = setup(HIST);
    t.type('git');
    expect(await t.press('ArrowUp')).toBe('handled');
    expect(t.line()).toBe('git push');
    expect(t.steps[0]).toMatchObject({ mode: 'prefix', query: 'git', direction: 'backward', shown: 'git' });
    await t.press('ArrowUp');
    expect(t.line()).toBe('git commit -m wip');
    expect(t.steps[1]).toMatchObject({ query: 'git', from: 4, shown: 'git push' });
    await t.press('ArrowUp');
    expect(t.line()).toBe('git status');
    await t.press('ArrowUp');
    expect(t.line()).toBe('git status'); // nothing older: the line stays
  });

  it('↓ walks back toward newer matches and then restores what was typed', async () => {
    const t = setup(HIST);
    t.type('git');
    await t.press('ArrowUp');
    await t.press('ArrowUp');
    expect(t.line()).toBe('git commit -m wip');
    await t.press('ArrowDown');
    expect(t.line()).toBe('git push');
    await t.press('ArrowDown');
    expect(t.line()).toBe('git');
  });

  it('an empty line is plain recall, and plain recall continues as plain recall', async () => {
    const t = setup(HIST);
    await t.press('ArrowUp');
    expect(t.line()).toBe('git push');
    await t.press('ArrowUp');
    expect(t.line()).toBe('echo hi');
    expect(t.steps).toHaveLength(0);
  });

  it('editing a match starts a new prefix search for the edited text', async () => {
    const t = setup(HIST);
    t.type('git');
    await t.press('ArrowUp');
    t.type('ls');
    await t.press('ArrowUp');
    expect(t.line()).toBe('ls -la');
    expect(t.steps.at(-1)).toMatchObject({ query: 'ls' });
    expect(t.steps.at(-1)?.from).toBeUndefined();
  });

  it('leaves ↑ to the textarea when the caret is below the first line', async () => {
    const t = setup(HIST);
    t.type('a\nb');
    expect(await t.press('ArrowUp', {}, { caretOnFirstLine: false })).toBe('pass');
  });
});

describe('Ctrl+R', () => {
  it('opens an inline search, filters as you type, and Ctrl+R again goes older', async () => {
    const t = setup(HIST, 'draft');
    expect(await t.press('r', { ctrlKey: true })).toBe('handled');
    expect(t.view()).toEqual({ query: '', match: null, failed: false });
    await t.press('g');
    await t.press('i');
    await t.press('t');
    expect(t.view()?.query).toBe('git');
    expect(t.line()).toBe('git push');
    await t.press('r', { ctrlKey: true });
    expect(t.line()).toBe('git commit -m wip');
    await t.press('r', { ctrlKey: true });
    expect(t.line()).toBe('git status');
  });

  it('Enter runs the match and closes the search', async () => {
    const t = setup(HIST);
    await t.press('r', { ctrlKey: true });
    await t.press('e');
    await t.press('c');
    expect(t.line()).toBe('echo hi');
    await t.press('Enter');
    expect(t.runs).toEqual(['echo hi']);
    expect(t.view()).toBeNull();
  });

  it('Esc and Ctrl+G cancel back to the line as it was', async () => {
    for (const cancel of [{ key: 'Escape' }, { key: 'g', ctrlKey: true }]) {
      const t = setup(HIST, 'my draft');
      await t.press('r', { ctrlKey: true });
      await t.press('l');
      expect(t.line()).toBe('ls -la');
      await t.press(cancel.key, { ctrlKey: cancel.ctrlKey });
      expect(t.line()).toBe('my draft');
      expect(t.view()).toBeNull();
      expect(t.runs).toEqual([]);
    }
  });

  it('→ and Tab put the match on the line to edit', async () => {
    for (const key of ['ArrowRight', 'Tab']) {
      const t = setup(HIST);
      await t.press('r', { ctrlKey: true });
      await t.press('p');
      await t.press('u');
      expect(await t.press(key)).toBe('handled');
      expect(t.line()).toBe('git push');
      expect(t.view()).toBeNull();
      expect(t.runs).toEqual([]);
    }
  });

  it('a query with no match says so and keeps the last match on the line', async () => {
    const t = setup(HIST);
    await t.press('r', { ctrlKey: true });
    await t.press('e');
    await t.press('c');
    await t.press('z');
    expect(t.view()?.failed).toBe(true);
    expect(t.line()).toBe('echo hi');
    await t.press('Backspace');
    expect(t.view()?.failed).toBe(false);
  });

  it('another movement key accepts the match and passes the key on', async () => {
    const t = setup(HIST);
    await t.press('r', { ctrlKey: true });
    await t.press('-');
    await t.press('l');
    expect(await t.press('ArrowLeft')).toBe('pass');
    expect(t.view()).toBeNull();
    expect(t.line()).toBe('ls -la');
  });
});

describe('Ctrl+C and Esc on a typed line', () => {
  it('clears it, and the next ↑ brings it back before the history', async () => {
    const t = setup(HIST);
    t.type('half typed');
    expect(await t.press('c', { ctrlKey: true })).toBe('handled');
    expect(t.line()).toBe('');
    await t.press('ArrowUp');
    expect(t.line()).toBe('half typed');
    await t.press('ArrowUp');
    expect(t.line()).toBe('git push');
  });

  it('Esc clears too', async () => {
    const t = setup(HIST);
    t.type('oops');
    expect(await t.press('Escape')).toBe('handled');
    expect(t.line()).toBe('');
  });

  it('leaves Ctrl+C to copy a selection, and to an empty line', async () => {
    const t = setup(HIST);
    t.type('copy me');
    expect(await t.press('c', { ctrlKey: true }, { hasSelection: true })).toBe('pass');
    expect(t.line()).toBe('copy me');
    const e = setup(HIST);
    expect(await e.press('c', { ctrlKey: true })).toBe('pass');
    expect(await e.press('Escape')).toBe('pass');
  });

  it('a submitted line forgets the line in progress', async () => {
    const t = setup(HIST);
    t.type('draft');
    await t.press('Escape');
    t.keys.reset();
    await t.press('ArrowUp');
    expect(t.line()).toBe('git push');
  });
});
