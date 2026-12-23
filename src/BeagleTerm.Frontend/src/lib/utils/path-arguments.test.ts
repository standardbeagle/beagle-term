import { describe, expect, it } from 'vitest';
import { parsePathArguments, parseSinglePathArgument } from './path-arguments';

const USAGE = 'Usage: /view <filepath>';

describe('parsePathArguments', () => {
  it('keeps the backslashes of a Windows path', () => {
    expect(parsePathArguments('C:\\Users\\me\\a.txt')).toEqual({ ok: true, paths: ['C:\\Users\\me\\a.txt'] });
  });

  it('reads several paths, quoted ones whole', () => {
    expect(parsePathArguments('a.txt "C:\\My Files\\b.txt" /work/my\\ c.txt')).toEqual({
      ok: true,
      paths: ['a.txt', 'C:\\My Files\\b.txt', '/work/my c.txt'],
    });
  });

  it('refuses an unterminated quote rather than guess', () => {
    expect(parsePathArguments('"C:\\My Files').ok).toBe(false);
  });
});

describe('parseSinglePathArgument', () => {
  it('takes unquoted text as typed, spaces and backslashes included', () => {
    expect(parseSinglePathArgument('C:\\My Files\\a.txt', USAGE)).toEqual({ ok: true, path: 'C:\\My Files\\a.txt' });
  });

  it('strips the quotes from a quoted path', () => {
    expect(parseSinglePathArgument('"C:\\My Files\\a.txt"', USAGE)).toEqual({ ok: true, path: 'C:\\My Files\\a.txt' });
    expect(parseSinglePathArgument(`"it's.db"`, USAGE)).toEqual({ ok: true, path: "it's.db" });
  });

  it('reads an escaped space', () => {
    expect(parseSinglePathArgument('/work/my\\ notes.md', USAGE)).toEqual({ ok: true, path: '/work/my notes.md' });
  });

  it('keeps a trailing backslash', () => {
    expect(parseSinglePathArgument('"C:\\data\\"', USAGE)).toEqual({ ok: true, path: 'C:\\data\\' });
  });

  it('refuses two quoted paths, an unterminated quote, and nothing at all', () => {
    expect(parseSinglePathArgument('"a b" c', USAGE)).toEqual({ ok: false, error: `Expected one path. ${USAGE}` });
    expect(parseSinglePathArgument('"a b', USAGE).ok).toBe(false);
    expect(parseSinglePathArgument('  ', USAGE)).toEqual({ ok: false, error: USAGE });
    expect(parseSinglePathArgument('""', USAGE)).toEqual({ ok: false, error: USAGE });
  });
});
