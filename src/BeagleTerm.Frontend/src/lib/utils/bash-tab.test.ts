import { describe, it, expect } from 'vitest';
import { bashTabAction, commonPrefix } from './bash-tab';

const span = (replacementIndex: number, replacementLength: number, ...texts: string[]) => ({
  replacementIndex,
  replacementLength,
  completions: texts.map((completionText) => ({ completionText })),
});

describe('commonPrefix', () => {
  it('is the text every entry starts with', () => {
    expect(commonPrefix(['/usr/lib/', '/usr/lib32/', '/usr/libexec/'])).toBe('/usr/lib');
    expect(commonPrefix(['a', 'b'])).toBe('');
    expect(commonPrefix([])).toBe('');
  });
});

describe('bashTabAction', () => {
  it('takes a single match at once', () => {
    expect(bashTabAction('ls /us', span(3, 3, '/usr/'), -1, false)).toEqual({ kind: 'apply', index: 0 });
  });

  it('inserts what several matches share and keeps them listed', () => {
    expect(bashTabAction('ls /usr/l', span(3, 6, '/usr/lib/', '/usr/lib32/', '/usr/libexec/'), -1, false)).toEqual({
      kind: 'insert',
      line: 'ls /usr/lib',
      caret: 11,
      replacementLength: 8,
    });
    // Nothing more to share (lib vs local): the list opens instead.
    expect(bashTabAction('ls /usr/l', span(3, 6, '/usr/lib/', '/usr/local/'), -1, false)).toEqual({ kind: 'list' });
  });

  it('inserts the shared part in the middle of a line', () => {
    const action = bashTabAction('cat al | wc', span(4, 2, 'alpha.txt ', 'alps.txt '), -1, false);
    expect(action).toEqual({ kind: 'insert', line: 'cat alp | wc', caret: 7, replacementLength: 3 });
  });

  it('lists when there is nothing more to share, then takes the first on the next Tab', () => {
    const result = span(3, 1, 'alpha.txt ', 'beta.txt ');
    expect(bashTabAction('ls ', { ...result, replacementLength: 0 }, -1, false)).toEqual({ kind: 'list' });
    expect(bashTabAction('ls ', { ...result, replacementLength: 0 }, -1, true)).toEqual({ kind: 'apply', index: 0 });
  });

  it('takes the chosen row', () => {
    expect(bashTabAction('ls a', span(3, 1, 'a1 ', 'a2 '), 1, true)).toEqual({ kind: 'apply', index: 1 });
  });

  it('does nothing without matches or with a stale span', () => {
    expect(bashTabAction('ls x', null, -1, false)).toEqual({ kind: 'none' });
    expect(bashTabAction('ls x', span(3, 1), -1, false)).toEqual({ kind: 'none' });
    expect(bashTabAction('ls', span(3, 4, '/usr/'), -1, false)).toEqual({ kind: 'none' });
  });

  it('never inserts a shared part that rewrites what was typed', () => {
    // A case-insensitive match (/US -> /usr/) is offered, but readline-style insertion only extends the text.
    expect(bashTabAction('ls /U', span(3, 2, '/usr/', '/Users/'), -1, false)).toEqual({ kind: 'list' });
  });
});
