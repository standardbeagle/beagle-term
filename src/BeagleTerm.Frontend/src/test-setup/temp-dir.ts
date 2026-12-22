import { afterEach } from 'vitest';
import { chmodSync, lstatSync, mkdtempSync, mkdirSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

/**
 * A unit test's own directory on disk (the TS twin of tests/BeagleTerm.Tests/Helpers/TestTemp.cs
 * `TestTempDir`): a random name, mode 0700, removed with everything in it when the test ends, passed
 * or failed. Every test that needs disk takes one and keeps every file it makes inside it. No test
 * computes a path into the shared temp directory itself: no `tmpdir()`, no `'/tmp/...'`, no fixed
 * name there (test-hygiene R9; this file is the one place allowed to). A path that is only a string
 * and is never opened is a neutral one (`'/work/x'`), not `/tmp`.
 *
 * ```ts
 * const dir = useTestTempDir();          // at the top of a describe / file: fresh per test
 * writeFileSync(dir.file('a.json'), '{}');
 * ```
 */
export interface TestTempDir {
  /** The directory's full path. */
  readonly path: string;
  /** A path inside the directory (not created). */
  file(...parts: string[]): string;
  /** Removes the directory and everything in it. Safe to call twice. */
  dispose(): void;
}

/**
 * The parent of every test's directory. Under a wrapper (scripts/run-tests.ps1) it is inside the run's
 * own root, BEAGLE_TEST_TEMP_ROOT. Outside one it sits in the shared temp directory, so it is named for
 * the user (`beagle-vitest-<uid>`) and checked before use: a directory there may already exist, made by
 * another user or left with a wider mode, and `mkdirSync`'s mode does nothing to one that exists.
 */
function parent(): string {
  const wrapped = process.env.BEAGLE_TEST_TEMP_ROOT;
  const uid = typeof process.getuid === 'function' ? process.getuid() : undefined;
  const dir = wrapped
    ? join(wrapped, 'beagle-vitest')
    : join(tmpdir(), uid === undefined ? 'beagle-vitest' : `beagle-vitest-${uid}`);
  return ensureOwnedPrivateDir(dir);
}

/**
 * Creates `dir` (mode 0700) or accepts an existing one only if it is a real directory owned by this
 * user; a group/other mode bit on one we own is cleared. Anything else throws, loudly, rather than put
 * test files where another user can read or replace them.
 */
export function ensureOwnedPrivateDir(dir: string): string {
  mkdirSync(dir, { recursive: true, mode: 0o700 });
  const st = lstatSync(dir);
  if (st.isSymbolicLink() || !st.isDirectory()) {
    throw new Error(`test temp: ${dir} is not a directory (a link or a file is in its place); refusing to use it`);
  }
  if (typeof process.getuid === 'function') {
    if (st.uid !== process.getuid()) {
      throw new Error(`test temp: ${dir} belongs to uid ${st.uid}, not this user (${process.getuid()}); refusing to use it`);
    }
    if ((st.mode & 0o077) !== 0) chmodSync(dir, 0o700);
  }
  return dir;
}

/** A new private directory; the caller disposes it. Prefer {@link useTestTempDir}. */
export function createTestTempDir(prefix = 't'): TestTempDir {
  const root = parent();
  // mkdtemp creates the directory with mode 0700.
  const path = mkdtempSync(join(root, `${prefix.replace(/[^A-Za-z0-9_-]/g, '').slice(0, 16)}-`));
  let disposed = false;
  return {
    path,
    file: (...parts: string[]) => join(path, ...parts),
    dispose() {
      if (disposed) return;
      disposed = true;
      rmSync(path, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    },
  };
}

/**
 * A fresh private directory for each test of the enclosing suite, removed after it. Read `.path` inside
 * the test (or a beforeEach), never at collection time.
 */
export function useTestTempDir(prefix = 't'): TestTempDir {
  let current: TestTempDir | null = null;
  const get = (): TestTempDir => (current ??= createTestTempDir(prefix));
  afterEach(() => {
    current?.dispose();
    current = null;
  });
  return {
    get path() {
      return get().path;
    },
    file: (...parts: string[]) => get().file(...parts),
    dispose: () => {
      current?.dispose();
      current = null;
    },
  };
}
