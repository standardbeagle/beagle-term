import { describe, it, expect } from 'vitest';
import { baseName, collapseHome, isCaseInsensitivePlatform } from './path-display';

describe('baseName', () => {
  it('handles both separators', () => {
    expect(baseName('/srv/app/notes.txt')).toBe('notes.txt');
    expect(baseName('C:\\Users\\andy\\notes.txt')).toBe('notes.txt');
  });

  it('fixes the copied idiom that never worked on Windows paths', () => {
    // The old code, in four components:
    //   p.split('/').pop() || p.split('\\').pop()
    // '.split("/")' finds no '/' in a Windows path, so pop() returns the whole string, which is
    // truthy, so the second branch is unreachable. Editor and viewer titles showed the full path.
    const windowsPath = 'C:\\Users\\andy\\notes.txt';
    const oldIdiom = windowsPath.split('/').pop() || windowsPath.split('\\').pop();

    expect(oldIdiom).toBe(windowsPath); // the bug, pinned
    expect(baseName(windowsPath)).toBe('notes.txt');
  });

  it('names the directory when a separator trails', () => {
    expect(baseName('/srv/app/')).toBe('app');
    expect(baseName('C:\\Users\\andy\\')).toBe('andy');
  });

  it('is safe on degenerate input', () => {
    expect(baseName('')).toBe('');
    expect(baseName('notes.txt')).toBe('notes.txt');
    expect(baseName('/')).toBe('/');
  });
});

describe('collapseHome', () => {
  it('collapses the home directory and its children', () => {
    expect(collapseHome('/home/andy', '/home/andy')).toBe('~');
    expect(collapseHome('/home/andy/src', '/home/andy')).toBe('~/src');
    expect(collapseHome('C:\\Users\\andy\\src', 'C:\\Users\\andy')).toBe('~\\src');
  });

  it('only collapses on a segment boundary', () => {
    // /home/andy2 is a different user. The previous prompt logic used a bare startsWith and
    // rendered this as "~2".
    expect(collapseHome('/home/andy2', '/home/andy')).toBe('/home/andy2');
  });

  it('respects the session platform for case, not the browser', () => {
    // A Windows session whose cwd casing differs from its home casing still collapses...
    expect(collapseHome('c:\\users\\andy\\src', 'C:\\Users\\andy', true)).toBe('~\\src');
    // ...while a POSIX session must not treat differing case as the same directory.
    expect(collapseHome('/home/Andy/src', '/home/andy', false)).toBe('/home/Andy/src');
  });

  it('collapses nothing without a reported home rather than guessing one', () => {
    // The old DesktopCard matched /home/x, C:\Users\x and /Users/x by regex, which is wrong for
    // every account living somewhere else — /root, a service account, a redirected profile.
    expect(collapseHome('/root/src', undefined)).toBe('/root/src');
    expect(collapseHome('/var/lib/app', null)).toBe('/var/lib/app');
  });

  it('is safe on degenerate input', () => {
    expect(collapseHome('', '/home/andy')).toBe('');
    expect(collapseHome(undefined, '/home/andy')).toBe('');
    expect(collapseHome('/srv', '/')).toBe('/srv');
  });
});

describe('isCaseInsensitivePlatform', () => {
  it('reads the platform the session reported', () => {
    expect(isCaseInsensitivePlatform('Win32NT')).toBe(true);
    expect(isCaseInsensitivePlatform('Unix')).toBe(false);
    expect(isCaseInsensitivePlatform(undefined)).toBe(false); // unknown → case-sensitive
  });
});
