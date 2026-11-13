import { describe, it, expect } from 'vitest';
import { parseOsc7Cwd, parseOsc9Cwd, titleWorthShowing } from './terminal-context';

describe('parseOsc7Cwd', () => {
  it('reads a Linux path, with or without a host', () => {
    expect(parseOsc7Cwd('file://myhost/home/me/src')).toBe('/home/me/src');
    expect(parseOsc7Cwd('file:///home/me')).toBe('/home/me');
  });

  it('decodes percent-encoding', () => {
    expect(parseOsc7Cwd('file://h/home/me/my%20dir')).toBe('/home/me/my dir');
  });

  it('drops the slash in front of a Windows drive', () => {
    expect(parseOsc7Cwd('file:///C:/Users/me')).toBe('C:/Users/me');
  });

  it('refuses what is not a file URL, bad encoding, and control characters smuggled in', () => {
    expect(parseOsc7Cwd('http://x/y')).toBeNull();
    expect(parseOsc7Cwd('file://h/bad%E0%A4%A')).toBeNull();
    expect(parseOsc7Cwd('')).toBeNull();
    expect(parseOsc7Cwd('file://h/a%1B%5B31mb')).toBe('/a[31mb');
  });
});

describe('parseOsc9Cwd', () => {
  it('reads ConEmu 9;9 with and without quotes', () => {
    expect(parseOsc9Cwd('9;"C:\\Users\\me\\src"')).toBe('C:\\Users\\me\\src');
    expect(parseOsc9Cwd('9;/home/me')).toBe('/home/me');
    expect(parseOsc9Cwd('9;\\\\server\\share')).toBe('\\\\server\\share');
  });

  it('ignores other OSC 9 payloads and relative paths', () => {
    expect(parseOsc9Cwd('4;1;50')).toBeNull();
    expect(parseOsc9Cwd('Build finished')).toBeNull();
    expect(parseOsc9Cwd('9;relative/dir')).toBeNull();
    expect(parseOsc9Cwd('9;')).toBeNull();
  });

  it('bounds the path length', () => {
    expect(parseOsc9Cwd(`9;/${'a'.repeat(2000)}`)).toBeNull();
  });
});

describe('titleWorthShowing', () => {
  it('shows a title that says more than the command', () => {
    expect(titleWorthShowing('me@box: ~/src', 'bash')).toBe('me@box: ~/src');
    expect(titleWorthShowing('Fixing the parser', 'claude --resume')).toBe('Fixing the parser');
  });

  it('hides empty titles and ones that only name the program', () => {
    expect(titleWorthShowing('', 'vim')).toBeNull();
    expect(titleWorthShowing('   ', 'vim')).toBeNull();
    expect(titleWorthShowing(undefined, 'vim')).toBeNull();
    expect(titleWorthShowing('C:\\Program Files\\PowerShell\\7\\pwsh.exe', 'pwsh -NoLogo')).toBeNull();
    expect(titleWorthShowing('htop', 'htop -d 10')).toBeNull();
    expect(titleWorthShowing('git log', 'git log')).toBeNull();
  });

  it('strips control characters and caps the length', () => {
    expect(titleWorthShowing('a\u0007b', 'x')).toBe('ab');
    const long = titleWorthShowing('x'.repeat(200), 'y')!;
    expect(long.length).toBe(80);
    expect(long.endsWith('…')).toBe(true);
  });
});
