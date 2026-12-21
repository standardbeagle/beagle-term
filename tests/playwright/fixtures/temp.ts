import { existsSync, mkdirSync, mkdtempSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import { tmpdir } from 'node:os';

/**
 * Where a spec puts its throwaway files and directories: the E2E run's temp root.
 *
 * scripts/run-e2e.ps1 creates `<temp>/beagle-run-<runId>/` for each run, hands it to playwright as
 * BEAGLE_E2E_TEMP_ROOT, and removes it when the run ends, pass or fail (scripts/run-temp.ps1).
 * Without that every killed or failed spec left its mkdtemp directory in %TEMP% for good.
 *
 * TEMP itself is NOT redirected for the playwright process: a spec's bctl (and the daemon
 * discovery behind it) derives the session server's socket directory from TEMP, and would then look
 * for the E2E daemon inside the run root. Outside the runner this is plain `os.tmpdir()`.
 */
export function e2eTmpdir(): string {
  const root = process.env.BEAGLE_E2E_TEMP_ROOT;
  return root && existsSync(root) ? root : tmpdir();
}

/** A spec's own directory: see {@link testTempDir}. */
export interface TestTempDir {
  /** The directory's full path. */
  readonly path: string;
  /** A path inside the directory (not created). */
  file(...parts: string[]): string;
  /** Removes the directory and everything in it. Safe to call twice. */
  dispose(): void;
}

/**
 * A test's own directory (the twin of TestTempDir in tests/BeagleTerm.Tests/Helpers/TestTemp.cs): a random
 * name under the run's root ({@link e2eTmpdir}), mode 0700, removed by {@link TestTempDir.dispose}. Take it
 * through the `tempDir` fixture (fixtures/shared.ts), which disposes it when the test ends however it ends,
 * or call this and dispose it in `afterEach` / `afterAll`. Every file, directory and socket a spec makes on
 * this machine goes inside it: no spec computes a path into the shared temp directory, and no fixed name
 * (test-hygiene R9; this file is the one place allowed to). A path on a REMOTE host (a WSL distro, an SSH
 * container) is that host's business; a spec that needs one makes it there with `mktemp -d` and removes it.
 */
export function testTempDir(prefix = 't'): TestTempDir {
  const root = join(e2eTmpdir(), 'beagle-e2e-tmp');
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
      rmSync(path, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 });
    },
  };
}
