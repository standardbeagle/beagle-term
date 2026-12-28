/**
 * A bounded memory of what went wrong in this window, for the problem report — and, for the
 * failures that can break the window, a line in the GUI's debug log.
 *
 * The buffer is read when the user opens the report form. Entries are cut short and the buffer is
 * small, because a report is read by a person, and a console that spammed one line a frame must not
 * push out the error that mattered.
 *
 * Uncaught errors, unhandled rejections and render failures (a `<svelte:boundary>` that caught one,
 * `IsolatedRegion.svelte`) are ALSO handed to the sink `setDiagnosticSink` installs — main.ts sends
 * them as `diag:clientError`, which the GUI backend writes as `[ClientError]` (PerfMessageHandler).
 * They used to stay in this buffer only, and that is why a window that stopped responding after
 * "Replace all" left nothing to read: the debug log showed six session managers answered and five
 * tabs that never asked for their session, and the error that stopped them existed only in the
 * memory of a page the user then restarted. Console output is not forwarded: it is the page talking,
 * not the page failing.
 */

export interface ClientDiagnostic {
  at: string;
  kind: 'error' | 'unhandledrejection' | 'render' | 'console.error' | 'console.warn';
  message: string;
}

/** What the sink receives: one failure, and how many the page held back since the last one sent. */
export interface ForwardedDiagnostic {
  kind: 'error' | 'unhandledrejection' | 'render';
  message: string;
  suppressed: number;
}

/** A forwarded message keeps more of the stack than a buffered one: it is read by a developer. */
export const FORWARD_MAX_CHARS = 2000;
/** At most this many forwarded per window; the rest are counted onto the next one sent. */
export const FORWARD_BURST = 10;
export const FORWARD_WINDOW_MS = 60_000;

export const MAX_ENTRIES = 50;
export const MAX_MESSAGE_CHARS = 500;

const entries: ClientDiagnostic[] = [];

function describe(value: unknown): string {
  if (value instanceof Error) return value.stack ?? `${value.name}: ${value.message}`;
  if (typeof value === 'string') return value;
  try {
    return JSON.stringify(value) ?? String(value);
  } catch {
    return String(value);
  }
}

let sink: ((d: ForwardedDiagnostic) => void) | null = null;
let windowStart = 0;
let sentInWindow = 0;
let suppressed = 0;

/** Where uncaught and render failures go besides the buffer (main.ts: `diag:clientError`). Null stops it. */
export function setDiagnosticSink(next: ((d: ForwardedDiagnostic) => void) | null): void {
  sink = next;
  windowStart = 0;
  sentInWindow = 0;
  suppressed = 0;
}

function isForwarded(kind: ClientDiagnostic['kind']): kind is ForwardedDiagnostic['kind'] {
  return kind === 'error' || kind === 'unhandledrejection' || kind === 'render';
}

function forward(kind: ForwardedDiagnostic['kind'], full: string, now: number): void {
  if (!sink) return;
  if (now - windowStart >= FORWARD_WINDOW_MS) {
    windowStart = now;
    sentInWindow = 0;
  }
  if (sentInWindow >= FORWARD_BURST) {
    suppressed++;
    return;
  }
  sentInWindow++;
  const d: ForwardedDiagnostic = { kind, message: full.slice(0, FORWARD_MAX_CHARS), suppressed };
  suppressed = 0;
  // Reporting a failure must never be a second one.
  try { sink(d); } catch { /* the buffer still has it */ }
}

/** Records one diagnostic. Exported for tests and for code that catches an error it will not rethrow. */
export function recordDiagnostic(kind: ClientDiagnostic['kind'], ...parts: unknown[]): void {
  const full = parts.map(describe).join(' ');
  entries.push({ at: new Date().toISOString(), kind, message: full.slice(0, MAX_MESSAGE_CHARS) });
  if (entries.length > MAX_ENTRIES) entries.splice(0, entries.length - MAX_ENTRIES);
  if (isForwarded(kind)) forward(kind, full, Date.now());
}

/** The recorded diagnostics, oldest first. A copy: callers cannot edit the buffer. */
export function diagnosticsSnapshot(): ClientDiagnostic[] {
  return entries.map((e) => ({ ...e }));
}

export function clearDiagnostics(): void {
  entries.length = 0;
}

/**
 * Not a failure: an observer changed a size in its own report (a terminal that shrinks to its first row before it is
 * painted), and the browser hands the reports that follow from it to the next frame. It says so with an error event.
 */
const LATE_RESIZE_REPORT = /^ResizeObserver loop /;

let installed = false;

/**
 * Starts recording window errors, unhandled rejections and console errors/warnings. Idempotent. It
 * lives for the life of the page, so it has nothing to unsubscribe: the app never unmounts it.
 */
export function installClientDiagnostics(target: Window = window): void {
  if (installed) return;
  installed = true;

  // The Error (its stack says where) when there is one; the message alone said only "boom".
  target.addEventListener('error', (e) => {
    if (!e.error && LATE_RESIZE_REPORT.test(e.message)) return;
    recordDiagnostic('error', e.error ?? e.message);
  });
  target.addEventListener('unhandledrejection', (e) => recordDiagnostic('unhandledrejection', e.reason));

  // The originals still run, so the devtools console is unchanged. Our own failure to record must
  // never break the caller's logging.
  for (const level of ['error', 'warn'] as const) {
    const original = console[level].bind(console);
    console[level] = (...args: unknown[]) => {
      try { recordDiagnostic(level === 'error' ? 'console.error' : 'console.warn', ...args); } catch { /* keep logging */ }
      original(...args);
    };
  }
}
