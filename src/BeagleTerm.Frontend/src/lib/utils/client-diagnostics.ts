/**
 * A bounded memory of what went wrong in this window, for the problem report.
 *
 * Nothing here leaves the page by itself: the buffer is read when the user opens the report form and
 * is sent to the backend only as part of a report they chose to build. Entries are cut short and the
 * buffer is small, because a report is read by a person, and a console that spammed one line a
 * frame must not push out the error that mattered.
 */

export interface ClientDiagnostic {
  at: string;
  kind: 'error' | 'unhandledrejection' | 'console.error' | 'console.warn';
  message: string;
}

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

/** Records one diagnostic. Exported for tests and for code that catches an error it will not rethrow. */
export function recordDiagnostic(kind: ClientDiagnostic['kind'], ...parts: unknown[]): void {
  const message = parts.map(describe).join(' ').slice(0, MAX_MESSAGE_CHARS);
  entries.push({ at: new Date().toISOString(), kind, message });
  if (entries.length > MAX_ENTRIES) entries.splice(0, entries.length - MAX_ENTRIES);
}

/** The recorded diagnostics, oldest first. A copy: callers cannot edit the buffer. */
export function diagnosticsSnapshot(): ClientDiagnostic[] {
  return entries.map((e) => ({ ...e }));
}

export function clearDiagnostics(): void {
  entries.length = 0;
}

let installed = false;

/**
 * Starts recording window errors, unhandled rejections and console errors/warnings. Idempotent. It
 * lives for the life of the page, so it has nothing to unsubscribe: the app never unmounts it.
 */
export function installClientDiagnostics(target: Window = window): void {
  if (installed) return;
  installed = true;

  target.addEventListener('error', (e) => recordDiagnostic('error', e.message || e.error));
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
