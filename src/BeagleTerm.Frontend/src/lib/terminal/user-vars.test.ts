import { describe, it, expect } from 'vitest';
import {
  readUserVars,
  sameUserVars,
  formatUserVars,
  sanitizeTerminalText,
  MAX_USER_VARS,
  MAX_USER_VAR_VALUE
} from './user-vars';

// The daemon parses SetUserVar and sends the map; the page only reads and shows it.
describe('user variables from the daemon (display only)', () => {
  it('reads a well-formed map', () => {
    expect(readUserVars({ WEZTERM_PROG: 'nvim ü', git_branch: 'main' })).toEqual({
      WEZTERM_PROG: 'nvim ü',
      git_branch: 'main'
    });
  });

  it('is undefined for nothing, or for something that is not a map', () => {
    expect(readUserVars(undefined)).toBeUndefined();
    expect(readUserVars(null)).toBeUndefined();
    expect(readUserVars([])).toBeUndefined();
    expect(readUserVars('x')).toBeUndefined();
    expect(readUserVars({})).toBeUndefined();
  });

  it('drops bad names and non-string values, and re-sanitizes values', () => {
    expect(
      readUserVars({
        'bad name': 'x',
        ['n'.repeat(65)]: 'x',
        num: 3,
        ok: 'a\u0007b‮c\u001b[31m',
        empty: '‎'
      })
    ).toEqual({ ok: 'abc[31m' });
  });

  it('bounds the count and the value length', () => {
    const many: Record<string, string> = {};
    for (let i = 0; i < MAX_USER_VARS + 10; i++) many[`v${i}`] = 'x'.repeat(MAX_USER_VAR_VALUE * 2);
    const read = readUserVars(many)!;
    expect(Object.keys(read)).toHaveLength(MAX_USER_VARS);
    expect(read.v0).toHaveLength(MAX_USER_VAR_VALUE);
  });

  it('compares by content', () => {
    expect(sameUserVars(undefined, undefined)).toBe(true);
    expect(sameUserVars({ a: '1' }, { a: '1' })).toBe(true);
    expect(sameUserVars({ a: '1' }, { a: '2' })).toBe(false);
    expect(sameUserVars({ a: '1' }, undefined)).toBe(false);
    expect(sameUserVars({ a: '1' }, { a: '1', b: '2' })).toBe(false);
  });

  it('formats sorted tooltip lines, bounded', () => {
    expect(formatUserVars({ z: '1', a: '2' })).toEqual(['a: 2', 'z: 1']);
    expect(formatUserVars(undefined)).toEqual([]);
    expect(formatUserVars({ a: '1', b: '2', c: '3' }, 2)).toEqual(['a: 1', 'b: 2', '… 1 more']);
  });

  it('sanitizeTerminalText strips controls and bidi overrides and clamps', () => {
    expect(sanitizeTerminalText('  a‮b\u0000c  ', 10)).toBe('abc');
    expect(sanitizeTerminalText('abcdef', 3)).toBe('abc');
  });
});
