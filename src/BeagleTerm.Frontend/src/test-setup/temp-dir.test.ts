import { describe, it, expect } from 'vitest';
import { existsSync, statSync, writeFileSync } from 'node:fs';
import { createTestTempDir, useTestTempDir } from './temp-dir';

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
});
