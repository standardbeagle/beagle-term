import { chmodSync, existsSync, lstatSync, mkdirSync, mkdtempSync, rmSync } from 'node:fs';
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

/**
 * The directories a spec's own files may be in: the run's root, and the shared temp directory it falls back
 * to. The agent guard (AgentStandIns) lets a stand-in run from under these, because {@link testTempDir} puts
 * a spec's fake CLIs there. A list of allowed parents, not a place to write.
 */
export function tempRoots(): string[] {
  return [process.env.BEAGLE_E2E_TEMP_ROOT, tmpdir()].filter((root): root is string => !!root);
}

/**
 * The folder the start page's sources read in place of the computer (BEAGLE_E2E_START_FOLDER). A fixed name in the shared
 * temp directory, not the run's root: the backend is told of it when it starts, which may be before this run, and
 * scripts/start-backend-e2e.ps1 spells the same path. Under a temp root, so the agent guard lets fake CLIs in it be found.
 * Whoever writes it takes it through {@link ensureOwnedPrivateDir}.
 */
export function startPageFolder(instance = process.env.BEAGLE_E2E_INSTANCE || 'e2e'): string {
  return join(tmpdir(), `beagleterm-${instance}-start`);
}

/**
 * The directory the app keeps its instances' runtime directories in (LocalServerDiscovery). Read, never written: a file
 * left in another one can name a pid that is someone else's by now.
 */
export function appRuntimeRoot(): string {
  return process.platform === 'win32'
    ? process.env.TEMP ?? process.env.TMP ?? '/tmp'
    : process.env.XDG_RUNTIME_DIR || process.env.TMPDIR || '/tmp';
}

/**
 * The parent's name. Outside the runner it sits in the shared temp directory, so it is the user's own
 * (`beagle-e2e-tmp-<uid>`) and checked before use (see {@link ensureOwnedPrivateDir}).
 */
function parentName(): string {
  const root = process.env.BEAGLE_E2E_TEMP_ROOT;
  if (root && existsSync(root)) return 'beagle-e2e-tmp';
  const uid = typeof process.getuid === 'function' ? process.getuid() : undefined;
  return uid === undefined ? 'beagle-e2e-tmp' : `beagle-e2e-tmp-${uid}`;
}

/**
 * Creates `dir` (mode 0700) or accepts an existing one only if it is a real directory owned by this
 * user; a group/other mode bit on one we own is cleared. `mkdirSync`'s mode does nothing to a directory
 * that already exists, and in the shared temp directory one may: another user's, or a link planted in
 * its place. Anything else throws rather than put a spec's files where another user can reach them.
 */
export function ensureOwnedPrivateDir(dir: string): string {
  mkdirSync(dir, { recursive: true, mode: 0o700 });
  const st = lstatSync(dir);
  if (st.isSymbolicLink() || !st.isDirectory()) {
    throw new Error(`e2e temp: ${dir} is not a directory (a link or a file is in its place); refusing to use it`);
  }
  if (typeof process.getuid === 'function') {
    if (st.uid !== process.getuid()) {
      throw new Error(`e2e temp: ${dir} belongs to uid ${st.uid}, not this user (${process.getuid()}); refusing to use it`);
    }
    if ((st.mode & 0o077) !== 0) chmodSync(dir, 0o700);
  }
  return dir;
}

/**
 * Removes a directory and everything in it, trying again for about 3 seconds while Windows says something is in use: a
 * process that was just ended may hold its working folder a moment longer. `rmSync`'s own `maxRetries` does not do this
 * for a folder below the one named: it threw EBUSY after 11 ms with 5 retries of 200 ms asked for.
 */
function removeTree(path: string): void {
  for (let attempt = 1; ; attempt++) {
    try {
      rmSync(path, { recursive: true, force: true });
      return;
    } catch (error) {
      const code = (error as NodeJS.ErrnoException).code ?? '';
      if (attempt > 5 || !['EBUSY', 'EPERM', 'ENOTEMPTY'].includes(code)) throw error;
      Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, attempt * 200);
    }
  }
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
  const root = ensureOwnedPrivateDir(join(e2eTmpdir(), parentName()));
  // mkdtemp creates the directory with mode 0700.
  const path = mkdtempSync(join(root, `${prefix.replace(/[^A-Za-z0-9_-]/g, '').slice(0, 16)}-`));
  let disposed = false;
  return {
    path,
    file: (...parts: string[]) => join(path, ...parts),
    dispose() {
      if (disposed) return;
      disposed = true;
      removeTree(path);
    },
  };
}
