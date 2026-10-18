/**
 * Frontend latency recorder — the GUI-side half of the backend `PerfTrace`.
 *
 * The backend can only see from "message arrived" to "message sent"; the parts a user
 * actually feels — keystroke to painted echo, submit to first rendered output — are only
 * measurable here. Op names are chosen to compose with the backend's: `fe.*` for
 * frontend-only spans, so a merged report reads as one timeline.
 *
 * Enabled by `BEAGLE_TRACE=perf` on the backend (mirrored to us via the `config:trace`
 * handshake) or `localStorage.BEAGLE_PERF = '1'` for a browser-only session. Disabled is
 * the default and costs one boolean check per call site.
 *
 * Exposed as `window.__beaglePerf` so a Playwright/agnt harness can pull results with a
 * single `page.evaluate` and needs no in-page instrumentation of its own.
 */

/** Samples kept per op. Matches the backend ring so merged reports have equal depth. */
const RING_CAPACITY = 4096;

export interface PerfOpStats {
  op: string;
  key?: string;
  count: number;
  meanMs: number;
  p50Ms: number;
  p95Ms: number;
  p99Ms: number;
  maxMs: number;
  totalMs: number;
}

export interface PerfRawSample {
  durationMs: number;
  atMs: number;
  key?: string;
}

interface Sample {
  d: number;
  at: number;
  key?: string;
}

let enabled = false;

/**
 * Buckets are keyed by `op` + optional `key`, matching the backend, so a merged report
 * breaks down by message type / stage rather than averaging everything under one op.
 *
 * Only LOW-CARDINALITY keys may be used as bucket dimensions: message types, session ids,
 * stage names. High-cardinality values (executionId) are recorded on the sample for raw
 * inspection but passed as `undefined` here — one bucket per command would turn the ring
 * map into a memory leak and make every percentile a sample of one.
 */
const rings = new Map<string, Sample[]>();
const cursors = new Map<string, number>();

const KEY_SEPARATOR = ' ';

function bucketId(op: string, key?: string): string {
  return key === undefined ? op : `${op}${KEY_SEPARATOR}${key}`;
}

function splitBucket(bucket: string): { op: string; key?: string } {
  const i = bucket.indexOf(KEY_SEPARATOR);
  return i < 0 ? { op: bucket } : { op: bucket.slice(0, i), key: bucket.slice(i + 1) };
}

/** True when perf recording is on. Callers on hot paths should check this first. */
export function perfEnabled(): boolean {
  return enabled;
}

/**
 * Turns recording on/off. Called from the `config:trace` handler once the backend reports
 * its categories, so the frontend never records when the backend isn't.
 */
export function setPerfEnabled(value: boolean): void {
  enabled = value;
}

/**
 * Records a duration. No-op when disabled.
 *
 * `key` becomes a bucket dimension — see the note on `rings`. `detail` is stored on the
 * sample for raw inspection without affecting bucketing, which is where high-cardinality
 * identifiers such as executionId belong.
 */
export function perfMark(op: string, durationMs: number, key?: string, detail?: string): void {
  if (!enabled) return;
  const bucket = bucketId(op, key);
  let ring = rings.get(bucket);
  if (!ring) {
    ring = [];
    rings.set(bucket, ring);
    cursors.set(bucket, 0);
  }
  const sample: Sample = { d: durationMs, at: performance.now(), key: detail ?? key };
  if (ring.length < RING_CAPACITY) {
    ring.push(sample);
  } else {
    // Overwrite oldest — bounded memory for a long-lived session.
    const c = cursors.get(bucket)! % RING_CAPACITY;
    ring[c] = sample;
    cursors.set(bucket, c + 1);
  }
}

/**
 * Opens a span. Returns a function that records elapsed time when called, or a no-op
 * when disabled — so callers need no branch of their own:
 * `const end = perfSpan('fe.render'); …; end();`
 */
export function perfSpan(op: string, key?: string): () => void {
  if (!enabled) return noop;
  const t0 = performance.now();
  return () => perfMark(op, performance.now() - t0, key);
}

function noop(): void {}

/**
 * Keystroke→echo tracking. A PTY echoes typed characters back over the wire, so the
 * felt "typing lag" is the gap between sending input and painting the response.
 *
 * Keyed by session so multiple terminals don't cross-attribute. Only the FIRST output
 * after an input is scored: subsequent chunks belong to the same echo, and counting them
 * would report an artificially low latency.
 */
const pendingEcho = new Map<string, number>();

/** Call when PTY input leaves the frontend. */
export function perfInputSent(sessionId: string): void {
  if (!enabled) return;
  // Keep the OLDEST unmatched keystroke: during a fast burst the user perceives the lag
  // of the first unechoed key, not the most recent one.
  if (!pendingEcho.has(sessionId)) pendingEcho.set(sessionId, performance.now());
}

/** Call when PTY output for that session arrives. Records echo latency once per input. */
export function perfOutputReceived(sessionId: string): void {
  if (!enabled) return;
  const t0 = pendingEcho.get(sessionId);
  if (t0 === undefined) return;
  pendingEcho.delete(sessionId);
  perfMark('fe.pty.echo', performance.now() - t0, sessionId);
}

/** Call when xterm reports the echoed bytes are painted. */
export function perfEchoPainted(sessionId: string, sentAtMs: number): void {
  if (!enabled) return;
  perfMark('fe.pty.paint', performance.now() - sentAtMs, sessionId);
}

/**
 * Command-response tracking for the rich (non-PTY) path.
 *
 * The backend assigns the real executionId only in `terminal:started`, so the submit
 * timestamp can't be keyed by id up front. The pending queue is FIFO and the backend
 * acknowledges in order, so submits are matched to starts by position — the same
 * assumption `pendingCommandQueue` already makes.
 */
const submitQueue: number[] = [];
const commandStarts = new Map<string, number>();
const sawFirstOutput = new Set<string>();

/**
 * Call immediately before the execute message is sent, with the moment the user SUBMITTED the
 * command (the Enter keypress) when that was earlier. Work between the keypress and the send (a
 * slash-command check, an awaited handler) is then part of every `fe.cmd.*` number rather than
 * hidden from it.
 */
export function perfCommandSubmitted(submittedAtMs: number = performance.now()): void {
  if (!enabled) return;
  submitQueue.push(submittedAtMs);
}

/** Call on `terminal:started`. Records submit→ack, the "did it register?" latency. */
export function perfCommandStarted(executionId: string): void {
  if (!enabled) return;
  const t0 = submitQueue.shift();
  if (t0 === undefined) return;
  commandStarts.set(executionId, t0);
  sawFirstOutput.delete(executionId);
  // executionId is per-command, so it goes in `detail`, not the bucket key.
  perfMark('fe.cmd.started', performance.now() - t0, undefined, executionId);
}

/**
 * Call on `sm:exec:routed`: the submit was answered "needs a terminal" and becomes a PTY spawn, so
 * it never starts as an execution. Consumes its submit (or every later start would be matched to
 * the wrong keypress) and records submit→routed, the time a PTY command spent deciding.
 */
export function perfCommandRouted(): void {
  if (!enabled) return;
  const t0 = submitQueue.shift();
  if (t0 === undefined) return;
  perfMark('fe.cmd.routed', performance.now() - t0);
}

/** Call on any output for an execution. Records submit→first byte, scored once. */
export function perfCommandFirstOutput(executionId: string): void {
  if (!enabled) return;
  if (sawFirstOutput.has(executionId)) return;
  const t0 = commandStarts.get(executionId);
  if (t0 === undefined) return;
  sawFirstOutput.add(executionId);
  perfMark('fe.cmd.firstOutput', performance.now() - t0, undefined, executionId);
}

/** Call on `terminal:complete`. Records the full submit→done duration. */
export function perfCommandComplete(executionId: string): void {
  if (!enabled) return;
  const t0 = commandStarts.get(executionId);
  if (t0 === undefined) return;
  commandStarts.delete(executionId);
  sawFirstOutput.delete(executionId);
  perfMark('fe.cmd.complete', performance.now() - t0, undefined, executionId);
}

/** Clears every recorded sample and any in-flight echo/command tracking. */
export function perfReset(): void {
  rings.clear();
  cursors.clear();
  pendingEcho.clear();
  submitQueue.length = 0;
  commandStarts.clear();
  sawFirstOutput.clear();
}

function percentile(sorted: number[], q: number): number {
  if (sorted.length === 1) return sorted[0];
  const rank = Math.ceil(q * sorted.length) - 1;
  return sorted[Math.min(Math.max(rank, 0), sorted.length - 1)];
}

function round(n: number): number {
  return Math.round(n * 1000) / 1000;
}

/** Aggregated stats per (op, key) bucket, ordered by descending p95. */
export function perfSnapshot(): PerfOpStats[] {
  const out: PerfOpStats[] = [];
  for (const [bucket, ring] of rings) {
    if (ring.length === 0) continue;
    const { op, key } = splitBucket(bucket);
    const durations = ring.map((s) => s.d).sort((a, b) => a - b);
    const total = durations.reduce((a, b) => a + b, 0);
    out.push({
      op,
      key,
      count: durations.length,
      meanMs: round(total / durations.length),
      p50Ms: round(percentile(durations, 0.5)),
      p95Ms: round(percentile(durations, 0.95)),
      p99Ms: round(percentile(durations, 0.99)),
      maxMs: round(durations[durations.length - 1]),
      totalMs: round(total),
    });
  }
  out.sort((a, b) => b.p95Ms - a.p95Ms);
  return out;
}

/** Raw samples for one op, oldest-first, merged across all of that op's key buckets. */
export function perfEvents(op: string, limit = 500): PerfRawSample[] {
  const merged: Sample[] = [];
  for (const [bucket, ring] of rings) {
    if (splitBucket(bucket).op !== op) continue;
    merged.push(...ring);
  }
  merged.sort((a, b) => a.at - b.at);
  return merged
    .slice(-limit)
    .map((s) => ({ durationMs: round(s.d), atMs: round(s.at), key: s.key }));
}

/**
 * Installs `window.__beaglePerf`. Called once from the message bridge so any page —
 * dev WebSocket or Photino — exposes the same handle to a driving harness.
 */
export function installPerfGlobal(): void {
  if (typeof window === 'undefined') return;
  (window as any).__beaglePerf = {
    enabled: perfEnabled,
    setEnabled: setPerfEnabled,
    snapshot: perfSnapshot,
    events: perfEvents,
    reset: perfReset,
    mark: perfMark,
  };
}
