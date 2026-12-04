/**
 * The one bound a unit test puts on a wait for an outcome (the TS twin of
 * tests/BeagleTerm.Tests/Helpers/TestTimeouts.cs). It exists so a missed outcome FAILS the test
 * instead of hanging the run. It is not a speed limit: it is far above anything a healthy run takes
 * on the slowest, most loaded runner, so reaching it means the outcome is never coming, never that
 * the machine was slow.
 *
 * A test that is ABOUT time uses fake timers (vi.useFakeTimers / advanceTimersByTimeAsync). A test
 * that wants to know whether something got slower reports a budget (perfBudget in ./perf-budget)
 * and does not fail on it. Never a tight number that decides pass or fail (test-hygiene R8).
 *
 * vi.waitFor / vi.waitUntil default to this (src/test-setup/hang-bound-waits.ts), and the test and
 * hook timeouts sit above it (vite.config.ts) so the wait inside names the failure first.
 */
export const HANG_MS = 120_000;

/** Test/hook timeout: above HANG_MS, so a wait that gives up reports its own message first. */
export const TEST_TIMEOUT_MS = HANG_MS + 30_000;
