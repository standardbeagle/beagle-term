import { describe, it, expect } from 'vitest';
import { execFileSync } from 'node:child_process';
import { resolve } from 'node:path';
import { BUILD_TARGET } from '../../../vite.config';
import { HANG_MS, TEST_TIMEOUT_MS } from '../../test-setup/test-timeouts';
import { perfBudget } from '../../test-setup/perf-budget';

/**
 * The production bundle's xterm must answer a DECRQM query (`ESC[?Pm$p`) and keep parsing. Under
 * Vite's default es2020-era target, esbuild's minifier turned xterm 6.0.0's `requestMode` into an
 * assignment to an undeclared name: every query threw inside the parse and wedged that terminal for
 * good (agy's sign-in menu sat at "Waiting for agy to draw…"). The dev server does not minify, so
 * only a check of the minified code can see it. See BUILD_TARGET in vite.config.ts.
 *
 * The minify-and-run happens in a child `node`: vitest must never load xterm (AGENTS.md).
 */
interface CheckResult {
  target: string;
  parsed: boolean[];
  replies: string[];
  errors: string[];
}

function check(target: string): CheckResult {
  const script = resolve(__dirname, '../../../scripts/xterm-minified-check.mjs');
  // The child minifies xterm and runs it: seconds normally, longer on a loaded runner. The kill is
  // only the hang bound; 60s is the budget it used to be held to, now reported rather than failed.
  const started = performance.now();
  const out = execFileSync(process.execPath, [script, target], { encoding: 'utf8', timeout: HANG_MS });
  perfBudget(`minify-and-run xterm (${target})`, performance.now() - started, 60_000);
  return JSON.parse(out.trim().split('\n').pop()!) as CheckResult;
}

describe('the minified xterm in the production bundle', () => {
  it('answers DECRQM and keeps parsing what follows', () => {
    const result = check(BUILD_TARGET);
    expect(result.errors).toEqual([]);
    expect(result.parsed).toEqual([true, true, true, true, true]);
    expect(result.replies).toContain('\x1b[?2026;2$y');
    expect(result.replies).toContain('\x1b[?2027;0$y');
    expect(result.replies).toContain('\x1b[2026;0$y');
  }, TEST_TIMEOUT_MS);

  it('is what breaks under the es2020 target this replaced', () => {
    // Pins the cause: if esbuild ever stops mis-lowering this, the comment on BUILD_TARGET is stale.
    const result = check('es2020');
    expect(result.errors.join(' ')).toMatch(/is not defined/);
    expect(result.parsed.at(-1)).toBe(false);
  }, TEST_TIMEOUT_MS);
});
