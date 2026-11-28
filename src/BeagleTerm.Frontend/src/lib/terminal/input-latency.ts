/**
 * Keystroke → echo latency, always on, reported only when it is bad.
 *
 * `perf.ts` measures the same journey in detail, but only when a harness arms it — and a user on a
 * tablet who says "typing is lagging" has armed nothing. This keeps a small ring of recent
 * samples (input sent for a terminal → the next output for that terminal parsed by xterm) and,
 * at most once per {@link REPORT_EVERY_MS}, hands a summary to `report` when the p95 is over
 * {@link SLOW_P95_MS}. The reporter puts it in the GUI's debug log next to `[UiProbe]`, so the
 * next lag report comes with a number and with what the window was doing (`context`).
 *
 * Only the first output after an input is scored (later chunks are the same echo), an input
 * that gets no output within {@link ECHO_MAX_AGE_MS} is not an echo (a password, a key the
 * program ignores) and is dropped, and nothing is allocated per keystroke beyond a map entry.
 *
 * Pure: clock and report are injected.
 */

export const SLOW_P95_MS = 120;
export const REPORT_EVERY_MS = 60_000;
export const ECHO_MAX_AGE_MS = 3_000;
export const RING_SIZE = 128;
export const MIN_SAMPLES = 16;

export interface InputLatencySummary {
  count: number;
  p50Ms: number;
  p95Ms: number;
  maxMs: number;
}

export interface InputLatencyProbeDeps {
  now(): number;
  report(summary: InputLatencySummary): void;
}

export interface InputLatencyProbe {
  /** Input left for this terminal. Stamps only when no earlier input is still waiting for its echo. */
  inputSent(processId: string): void;
  /** Output for this terminal was parsed. Scores the waiting input, if any. */
  outputParsed(processId: string): void;
  /** Summary of the ring now; null when it is empty. */
  summary(): InputLatencySummary | null;
  /** Reports when due and slow. Called after each sample; cheap when not due. */
  maybeReport(): void;
}

function percentile(sorted: number[], p: number): number {
  if (sorted.length === 0) return 0;
  const i = Math.min(sorted.length - 1, Math.ceil((p / 100) * sorted.length) - 1);
  return sorted[Math.max(0, i)];
}

export function createInputLatencyProbe(deps: InputLatencyProbeDeps, opts: {
  slowP95Ms?: number;
  reportEveryMs?: number;
  minSamples?: number;
} = {}): InputLatencyProbe {
  const slowP95 = opts.slowP95Ms ?? SLOW_P95_MS;
  const every = opts.reportEveryMs ?? REPORT_EVERY_MS;
  const minSamples = opts.minSamples ?? MIN_SAMPLES;
  const pending = new Map<string, number>();
  const ring: number[] = [];
  let cursor = 0;
  let sinceReport = 0;
  let lastReportAt = Number.NEGATIVE_INFINITY;

  function summary(): InputLatencySummary | null {
    if (ring.length === 0) return null;
    const sorted = [...ring].sort((a, b) => a - b);
    return {
      count: sorted.length,
      p50Ms: Math.round(percentile(sorted, 50)),
      p95Ms: Math.round(percentile(sorted, 95)),
      maxMs: Math.round(sorted[sorted.length - 1])
    };
  }

  function maybeReport() {
    const t = deps.now();
    if (sinceReport < minSamples || t - lastReportAt < every) return;
    const s = summary();
    if (!s || s.p95Ms < slowP95) return;
    lastReportAt = t;
    sinceReport = 0;
    deps.report(s);
  }

  return {
    inputSent(processId) {
      const t = deps.now();
      const waiting = pending.get(processId);
      if (waiting !== undefined && t - waiting < ECHO_MAX_AGE_MS) return;
      pending.set(processId, t);
    },
    outputParsed(processId) {
      const sent = pending.get(processId);
      if (sent === undefined) return;
      pending.delete(processId);
      const d = deps.now() - sent;
      if (d >= ECHO_MAX_AGE_MS) return;
      if (ring.length < RING_SIZE) ring.push(d);
      else ring[cursor++ % RING_SIZE] = d;
      sinceReport++;
      maybeReport();
    },
    summary,
    maybeReport
  };
}
