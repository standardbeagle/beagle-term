import { afterEach } from 'vitest';
import { mkdtempSync, mkdirSync, rmSync } from 'node:fs';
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

/** BEAGLE_TEST_TEMP_ROOT is the run's root when a wrapper made one (scripts/run-tests.ps1); else the temp directory. */
function base(): string {
  return process.env.BEAGLE_TEST_TEMP_ROOT || tmpdir();
}

/** A new private directory; the caller disposes it. Prefer {@link useTestTempDir}. */
export function createTestTempDir(prefix = 't'): TestTempDir {
  const root = join(base(), 'beagle-vitest');
  mkdirSync(root, { recursive: true, mode: 0o700 });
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
