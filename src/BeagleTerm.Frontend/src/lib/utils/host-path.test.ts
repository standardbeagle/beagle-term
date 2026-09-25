import { describe, expect, it } from 'vitest';
import { isAbsoluteHostPath, resolveHostPath } from './host-path';

describe('resolveHostPath', () => {
  it('keeps absolute Windows, UNC and POSIX paths as typed', () => {
    expect(resolveHostPath('C:\\data\\app.db', '/home/u')).toBe('C:\\data\\app.db');
    expect(resolveHostPath('\\\\server\\share\\app.db', null)).toBe('\\\\server\\share\\app.db');
    expect(resolveHostPath('/var/lib/app.sqlite', 'C:\\Users\\u')).toBe('/var/lib/app.sqlite');
  });

  it('joins a relative path onto a POSIX cwd with /', () => {
    expect(resolveHostPath('app.sqlite', '/home/u/proj')).toBe('/home/u/proj/app.sqlite');
    expect(resolveHostPath('./data/app.sqlite', '/home/u/')).toBe('/home/u/data/app.sqlite');
  });

  it('joins a relative path onto a Windows cwd with \\', () => {
    expect(resolveHostPath('data/app.db', 'C:\\Users\\u')).toBe('C:\\Users\\u\\data\\app.db');
  });

  it('strips one pair of surrounding quotes', () => {
    expect(resolveHostPath('"C:\\my data\\app.db"', null)).toBe('C:\\my data\\app.db');
    expect(resolveHostPath("'my app.sqlite'", '/tmp')).toBe('/tmp/my app.sqlite');
  });

  it('returns null for a relative path with no cwd, or nothing at all', () => {
    expect(resolveHostPath('app.sqlite', undefined)).toBeNull();
    expect(resolveHostPath('   ', '/tmp')).toBeNull();
  });

  it('agrees with DbConnectRequest on what is absolute', () => {
    expect(isAbsoluteHostPath('/')).toBe(false);
    expect(isAbsoluteHostPath('C:app.db')).toBe(false);
    expect(isAbsoluteHostPath('relative.db')).toBe(false);
  });
});
