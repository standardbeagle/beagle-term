import { describe, it, expect } from 'vitest';
import { takeCwdOption } from './agent-cwd-option';

describe('`--cwd <path>` after /acp and /claude (§6.3)', () => {
  it('is absent unless the text starts with it', () => {
    expect(takeCwdOption('')).toEqual({ rest: '' });
    expect(takeCwdOption('  opencode  ')).toEqual({ rest: 'opencode' });
    // Only the leading option: a prompt that mentions --cwd keeps it.
    expect(takeCwdOption('explain --cwd ../x')).toEqual({ rest: 'explain --cwd ../x' });
    expect(takeCwdOption('--cwdish')).toEqual({ rest: '--cwdish' });
  });

  it('reads the path and leaves the rest as typed', () => {
    expect(takeCwdOption('--cwd ../web codex --model x')).toEqual({ cwd: '../web', rest: 'codex --model x' });
    expect(takeCwdOption('--cwd=~/notes summarise this')).toEqual({ cwd: '~/notes', rest: 'summarise this' });
    expect(takeCwdOption('--cwd /srv/app')).toEqual({ cwd: '/srv/app', rest: '' });
  });

  it('takes a quoted path with spaces, and a Windows path as written', () => {
    expect(takeCwdOption('--cwd "C:\\My Work\\api" opencode')).toEqual({ cwd: 'C:\\My Work\\api', rest: 'opencode' });
    expect(takeCwdOption("--cwd='a b' hi")).toEqual({ cwd: 'a b', rest: 'hi' });
    expect(takeCwdOption('--cwd C:\\work\\api')).toEqual({ cwd: 'C:\\work\\api', rest: '' });
  });

  it('says what is wrong with an unusable option', () => {
    expect(takeCwdOption('--cwd').error).toBe('--cwd needs a directory');
    expect(takeCwdOption('--cwd   ').error).toBe('--cwd needs a directory');
    expect(takeCwdOption('--cwd=').error).toBe('--cwd needs a directory');
    expect(takeCwdOption('--cwd "unclosed').error).toMatch(/unclosed/);
    expect(takeCwdOption('--cwd "" x').error).toBe('--cwd needs a directory');
  });
});
