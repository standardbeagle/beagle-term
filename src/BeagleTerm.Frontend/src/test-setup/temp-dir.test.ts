import { describe, it, expect } from 'vitest';
import { chmodSync, existsSync, mkdirSync, statSync, symlinkSync, writeFileSync } from 'node:fs';
import { createTestTempDir, ensureOwnedPrivateDir, useTestTempDir } from './temp-dir';

describe('test temp directories', () => {
  it('are private, distinct, and gone after dispose', () => {
    const a = createTestTempDir('a');
    const b = createTestTempDir('a');
    try {
      expect(a.path).not.toBe(b.path);
      writeFileSync(a.file('x.txt'), 'x');
      expect(existsSync(a.file('x.txt'))).toBe(true);
      if (process.platform !== 'win32') expect(statSync(a.path).mode & 0o777).toBe(0o700);
    } finally {
      a.dispose();
      b.dispose();
    }
    expect(existsSync(a.path)).toBe(false);
    expect(existsSync(b.path)).toBe(false);
    a.dispose(); // twice is fine
  });

  describe('per test', () => {
    const dir = useTestTempDir('per-test');
    let first = '';

    it('gives the test a directory', () => {
      first = dir.path;
      writeFileSync(dir.file('y.txt'), 'y');
      expect(existsSync(first)).toBe(true);
    });

    it('removed the previous test’s and gives a new one', () => {
      expect(existsSync(first)).toBe(false);
      expect(dir.path).not.toBe(first);
    });
  });

  describe.skipIf(process.platform === 'win32')('the parent directory', () => {
    const dir = useTestTempDir('parent');

    it('narrows an existing directory of ours that others could read', () => {
      const p = dir.file('wide');
      mkdirSync(p);
      chmodSync(p, 0o755);
      ensureOwnedPrivateDir(p);
      expect(statSync(p).mode & 0o777).toBe(0o700);
    });

    it('refuses a link in the directory’s place', () => {
      const target = dir.file('elsewhere');
      mkdirSync(target);
      const link = dir.file('link');
      symlinkSync(target, link);
      expect(() => ensureOwnedPrivateDir(link)).toThrow(/not a directory/);
    });
  });
});
