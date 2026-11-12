import { describe, it, expect } from 'vitest';
import { tileArgv, tileLabel, parseTileCommand } from './desktop-pty-tile';
import { getAllSlashCommandNames, classifyUnknownSlashCommand, getSlashCommandCompletions } from './ai-commands';

describe('tileArgv', () => {
  it('uses recorded args verbatim, including ones with spaces', () => {
    expect(tileArgv({ command: 'pwsh', args: ['-Command', "Write-Output 'a b'"] }))
      .toEqual({ command: 'pwsh', args: ['-Command', "Write-Output 'a b'"] });
  });

  it('treats recorded empty args as "no args", not as a line to split', () => {
    expect(tileArgv({ command: 'htop -d 5', args: [] })).toEqual({ command: 'htop -d 5', args: [] });
  });

  it('falls back to splitting a legacy command line when no args were recorded', () => {
    expect(tileArgv({ command: '/x htop -d 5' })).toEqual({ command: 'htop', args: ['-d', '5'] });
    expect(tileArgv({ command: 'htop', args: null })).toEqual({ command: 'htop', args: [] });
  });

  it('splits a legacy line with the tokenizer /x uses, so a quoted argument stays whole', () => {
    expect(tileArgv({ command: "/x claude --append-system-prompt 'be terse'" }))
      .toEqual({ command: 'claude', args: ['--append-system-prompt', 'be terse'] });
  });

  it('leaves the command undefined (the host default shell) when there is none', () => {
    expect(tileArgv({ command: '', args: [] })).toEqual({ command: undefined, args: [] });
    expect(tileArgv({ command: '/x' })).toEqual({ command: undefined, args: [] });
  });
});

describe('tileLabel', () => {
  it('joins command and args, or names the default shell', () => {
    expect(tileLabel({ command: 'pwsh', args: ['-NoLogo'] })).toBe('pwsh -NoLogo');
    expect(tileLabel({ command: undefined, args: [] })).toBe('(shell)');
  });
});

describe('/tile', () => {
  it('parses command and args exactly like /x, quotes included', () => {
    expect(parseTileCommand('/tile pwsh -NoLogo -Command "Write-Output \'a b\'"')).toEqual({
      command: 'pwsh', args: ['-NoLogo', '-Command', "Write-Output 'a b'"]
    });
    expect(parseTileCommand('  /tile htop  ')).toEqual({ command: 'htop', args: [] });
  });

  it('bare /tile is the host default shell (no command), as bare /x', () => {
    expect(parseTileCommand('/tile')).toEqual({ command: undefined, args: [] });
  });

  it('claims only /tile', () => {
    expect(parseTileCommand('/tiles')).toBeNull();
    expect(parseTileCommand('/x htop')).toBeNull();
    expect(parseTileCommand('tile htop')).toBeNull();
  });

  it('is a registered slash command, so it completes and is never "unknown"', () => {
    expect(getAllSlashCommandNames()).toContain('/tile');
    expect(classifyUnknownSlashCommand('/tile htop')).toBeNull();
    expect(getSlashCommandCompletions('/ti').map((c) => c.name)).toContain('/tile');
  });
});
