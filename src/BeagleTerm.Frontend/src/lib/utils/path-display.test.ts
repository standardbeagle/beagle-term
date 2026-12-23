import { describe, it, expect } from 'vitest';
import { baseName, collapseHome, formatPlacePath, isCaseInsensitivePlatform, middleElide, splitPlacePath } from './path-display';

describe('baseName', () => {
  it('handles both separators', () => {
    expect(baseName('/srv/app/notes.txt')).toBe('notes.txt');
    expect(baseName('C:\\Users\\jdoe\\notes.txt')).toBe('notes.txt');
  });

  it('fixes the copied idiom that never worked on Windows paths', () => {
    // The old code, in four components:
    //   p.split('/').pop() || p.split('\\').pop()
    // '.split("/")' finds no '/' in a Windows path, so pop() returns the whole string, which is
    // truthy, so the second branch is unreachable. Editor and viewer titles showed the full path.
    const windowsPath = 'C:\\Users\\jdoe\\notes.txt';
    const oldIdiom = windowsPath.split('/').pop() || windowsPath.split('\\').pop();

    expect(oldIdiom).toBe(windowsPath); // the bug, pinned
    expect(baseName(windowsPath)).toBe('notes.txt');
  });

  it('names the directory when a separator trails', () => {
    expect(baseName('/srv/app/')).toBe('app');
    expect(baseName('C:\\Users\\jdoe\\')).toBe('jdoe');
  });

  it('is safe on degenerate input', () => {
    expect(baseName('')).toBe('');
    expect(baseName('notes.txt')).toBe('notes.txt');
    expect(baseName('/')).toBe('/');
  });
});

describe('collapseHome', () => {
  it('collapses the home directory and its children', () => {
    expect(collapseHome('/home/jdoe', '/home/jdoe')).toBe('~');
    expect(collapseHome('/home/jdoe/src', '/home/jdoe')).toBe('~/src');
    expect(collapseHome('C:\\Users\\jdoe\\src', 'C:\\Users\\jdoe')).toBe('~\\src');
    expect(collapseHome('/home/CORP\\jdoe/src/web', '/home/CORP\\jdoe')).toBe('~/src/web');
  });

  it('only collapses on a segment boundary', () => {
    // /home/jdoe2 is a different user. The previous prompt logic used a bare startsWith and
    // rendered this as "~2".
    expect(collapseHome('/home/jdoe2', '/home/jdoe')).toBe('/home/jdoe2');
    expect(collapseHome('/home/jdoe\\old/src', '/home/jdoe')).toBe('/home/jdoe\\old/src');
  });

  it('respects the session platform for case, not the browser', () => {
    // A Windows session whose cwd casing differs from its home casing still collapses...
    expect(collapseHome('c:\\users\\jdoe\\src', 'C:\\Users\\jdoe', true)).toBe('~\\src');
    // ...while a POSIX session must not treat differing case as the same directory.
    expect(collapseHome('/home/Jdoe/src', '/home/jdoe', false)).toBe('/home/Jdoe/src');
  });

  it('collapses nothing without a reported home rather than guessing one', () => {
    // The old DesktopCard matched /home/x, C:\Users\x and /Users/x by regex, which is wrong for
    // every account living somewhere else — /root, a service account, a redirected profile.
    expect(collapseHome('/root/src', undefined)).toBe('/root/src');
    expect(collapseHome('/var/lib/app', null)).toBe('/var/lib/app');
  });

  it('is safe on degenerate input', () => {
    expect(collapseHome('', '/home/jdoe')).toBe('');
    expect(collapseHome(undefined, '/home/jdoe')).toBe('');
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

describe('formatPlacePath — keep the head and the end', () => {
  it.each([
    ['/home/dev/work/core/beagle-term', '/home/dev', 'linux', 40, '~/work/core/beagle-term'],
    ['/home/dev/.beagle-term/agent-plugin/beagleterm/skills', '/home/dev', 'linux', 30, '~/…/beagleterm/skills'],
    ['C:\\Users\\dev\\source\\repos\\client-site', null, 'windows', 24, 'C:\\…\\repos\\client-site'],
    ['~/work/a-very-long-experimental-component-name', null, 'linux', 22, '~/…/a-very…ent-name'],
    ['/srv/data/client-site', null, 'linux', 17, '/…/client-site'],
    ['/srv/data/a-very-long-experimental-component-name', null, 'linux', 12, '…ent-name'],
    ['/srv/data/x/client\\api', null, 'linux', 14, '/…/client\\api'],
    ['~/data/x/client\\api', null, undefined, 15, '~/…/client\\api'],
    ['~/data\\x\\client\\api', null, 'windows', 14, '~/…/client/api'],
  ])('%s at %s ch', (path, home, platform, max, shown) => {
    expect(formatPlacePath(path, home, platform, max)).toBe(shown);
  });

  it('never cuts the end, and collapses the home by the host platform', () => {
    expect(formatPlacePath('C:\\USERS\\Dev\\repo', 'C:\\Users\\dev', 'Windows')).toBe('~\\repo');
    expect(formatPlacePath('/home/dev/x', '/home/dev', 'linux')).toBe('~/x');
    expect(formatPlacePath('', '/home/dev', 'linux')).toBe('');
  });

  it('keeps as many whole trailing segments as fit', () => {
    expect(formatPlacePath('/a/b/c/dd/ee', null, 'linux', 10)).toBe('/…/c/dd/ee');
    expect(formatPlacePath('/a/b/c/dd/ee', null, 'linux', 8)).toBe('/…/dd/ee');
  });
});

describe('splitPlacePath', () => {
  it.each([
    ['~/work/web', '~/work', '/web'],
    ['~/web', '~', '/web'],
    ['~', '', '~'],
    ['/', '', '/'],
    ['/srv', '', '/srv'],
    ['/srv/app/', '/srv', '/app/'],
    ['C:\\', '', 'C:\\'],
    ['C:\\repo', 'C:', '\\repo'],
    ['~\\work\\web', '~\\work', '\\web'],
    ['/srv/client\\api', '/srv', '/client\\api'],
    ['', '', ''],
  ])('%s', (shown, lead, name) => {
    expect(splitPlacePath(shown)).toEqual({ lead, name });
  });
});

describe('middleElide', () => {
  it('keeps the distinguishing end of a branch', () => {
    expect(middleElide('fix/inbox-reconnect', 13)).toBe('fix/in…onnect');
    expect(middleElide('main', 13)).toBe('main');
  });
});
