import { appendFileSync, existsSync, mkdirSync } from 'node:fs';
import { cpus, hostname, loadavg } from 'node:os';
import { basename, dirname, join, resolve } from 'node:path';
import { expect } from 'vitest';

/**
 * A time limit that REPORTS when it is exceeded and never fails the test: the vitest twin of
 * tests/BeagleTerm.Tests/Helpers/PerfBudget.cs. A test passes on its outcome alone; a measurement
 * over its budget is a lead for optimization, not a verdict, since one overrun on one run is
 * usually a loaded machine. Overruns are appended to <repo>/test-results/perf-budgets.jsonl
 * (gitignored) beside the .NET ones, and scripts/perf-budgets.ps1 ranks them and annotates CI.
 *
 * BEAGLE_PERF_BUDGET_FILE names another file, or `off`. Never throws.
 *
 * @returns whether the measurement was within budget (informational: never assert on it).
 */
export function perfBudget(name: string, measuredMs: number, budgetMs: number): boolean {
  if (measuredMs <= budgetMs) return true;
  try {
    const state = expect.getState();
    const file = state.testPath ? basename(state.testPath) : 'unknown';
    const load = loadavg()[0];
    const line = JSON.stringify({
      at: new Date().toISOString(),
      runner: 'vitest',
      test: `${file} > ${state.currentTestName ?? '?'}`,
      budget: name,
      budgetMs: Math.round(budgetMs * 10) / 10,
      measuredMs: Math.round(measuredMs * 10) / 10,
      ratio: budgetMs > 0 ? Math.round((measuredMs / budgetMs) * 100) / 100 : null,
      commit: process.env.GITHUB_SHA || null,
      runId: process.env.BEAGLE_TEST_RUN_ID || null,
      machine: hostname(),
      cpus: cpus().length,
      // Windows has no load average (always 0): say unknown rather than idle.
      load1: process.platform === 'win32' ? null : load,
      ci: process.env.GITHUB_ACTIONS === 'true',
    });
    const path = recordPath();
    if (!path) return false;
    mkdirSync(dirname(path), { recursive: true });
    appendFileSync(path, line + '\n');
  } catch {
    // Never fail a test over its budget record.
  }
  return false;
}

function recordPath(): string | null {
  const configured = process.env.BEAGLE_PERF_BUDGET_FILE;
  if (configured && configured.toLowerCase() === 'off') return null;
  if (configured) return configured;
  let dir = resolve(process.cwd());
  for (;;) {
    if (existsSync(join(dir, 'BeagleTerm.sln'))) return join(dir, 'test-results', 'perf-budgets.jsonl');
    const parent = dirname(dir);
    if (parent === dir) return null;
    dir = parent;
  }
}
