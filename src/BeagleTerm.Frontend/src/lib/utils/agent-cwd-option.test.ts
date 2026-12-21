import { describe, it, expect } from 'vitest';
import { isFolderWord, takeCwdOption } from './agent-cwd-option';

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

describe('a leading folder after /claude, without --cwd', () => {
  const fc = (text: string) => takeCwdOption(text, { folderFirst: true });

  it('is read only when asked (/acp keeps a path-shaped agent CLI)', () => {
    expect(takeCwdOption('./bin/my-agent --stdio')).toEqual({ rest: './bin/my-agent --stdio' });
  });

  it('reads a word that can only be a folder, and leaves the rest as the prompt or agent', () => {
    expect(fc('../agnt')).toEqual({ cwd: '../agnt', rest: '' });
    expect(fc('~/work/core/agnt fix the tests')).toEqual({ cwd: '~/work/core/agnt', rest: 'fix the tests' });
    expect(fc('./web codex --model x')).toEqual({ cwd: './web', rest: 'codex --model x' });
    expect(fc('~')).toEqual({ cwd: '~', rest: '' });
    expect(fc('.')).toEqual({ cwd: '.', rest: '' });
    expect(fc('/home/dev/work summarise')).toEqual({ cwd: '/home/dev/work', rest: 'summarise' });
    expect(fc('agnt/ go')).toEqual({ cwd: 'agnt/', rest: 'go' });
    expect(fc('C:\\work\\api')).toEqual({ cwd: 'C:\\work\\api', rest: '' });
    expect(fc('"~/My Work" hi')).toEqual({ cwd: '~/My Work', rest: 'hi' });
  });

  it('never takes a prompt or an agent name for a folder', () => {
    expect(fc('fix src/app.ts')).toEqual({ rest: 'fix src/app.ts' });
    expect(fc('codex')).toEqual({ rest: 'codex' });
    expect(fc('agnt')).toEqual({ rest: 'agnt' });
    expect(fc('.hidden-idea please')).toEqual({ rest: '.hidden-idea please' });
    // A bare `/word` is an agent slash command as a first prompt, not a folder.
    expect(fc('/review the diff')).toEqual({ rest: '/review the diff' });
  });

  it('isFolderWord: the shapes that can only be folders', () => {
    for (const w of ['~', '~/x', '.', '..', './x', '../x', '/', '/srv/app', '/work/', 'C:\\x', 'C:/x', 'x/', 'x\\'])
      expect(isFolderWord(w), w).toBe(true);
    for (const w of ['', 'x', 'src/app.ts', '/review', '.env', '~user', '-v'])
      expect(isFolderWord(w), w).toBe(false);
  });
});
