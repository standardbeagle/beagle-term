import { describe, it, expect } from 'vitest';
import { tileArgv, tileLabel } from './desktop-pty-tile';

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
