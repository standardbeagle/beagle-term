import { existsSync } from 'node:fs';
import { tmpdir } from 'node:os';

/**
 * Where a spec puts its throwaway files and directories: the E2E run's temp root.
 *
 * scripts/run-e2e.ps1 creates `<temp>/beagle-run-<runId>/` for each run, hands it to playwright as
 * BEAGLE_E2E_TEMP_ROOT, and removes it when the run ends, pass or fail (scripts/run-temp.ps1).
 * Without that every killed or failed spec left its mkdtemp directory in %TEMP% for good.
 *
 * TEMP itself is NOT redirected for the playwright process: a spec's beaglectl (and the daemon
 * discovery behind it) derives the session server's socket directory from TEMP, and would then look
 * for the E2E daemon inside the run root. Outside the runner this is plain `os.tmpdir()`.
 */
export function e2eTmpdir(): string {
  const root = process.env.BEAGLE_E2E_TEMP_ROOT;
  return root && existsSync(root) ? root : tmpdir();
}
