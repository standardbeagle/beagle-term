import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  FORWARD_BURST,
  FORWARD_MAX_CHARS,
  FORWARD_WINDOW_MS,
  type ForwardedDiagnostic,
  setDiagnosticSink,
  MAX_ENTRIES,
  MAX_MESSAGE_CHARS,
  clearDiagnostics,
  diagnosticsSnapshot,
  recordDiagnostic,
  installClientDiagnostics
} from './client-diagnostics';

describe('client diagnostics buffer', () => {
  beforeEach(() => clearDiagnostics());

  it('keeps only the newest entries', () => {
    for (let i = 0; i < MAX_ENTRIES + 7; i++) recordDiagnostic('console.error', `e${i}`);
    const snap = diagnosticsSnapshot();
    expect(snap).toHaveLength(MAX_ENTRIES);
    expect(snap[0].message).toBe('e7');
    expect(snap.at(-1)!.message).toBe(`e${MAX_ENTRIES + 6}`);
  });

  it('cuts a long message and joins several parts', () => {
    recordDiagnostic('console.warn', 'x'.repeat(MAX_MESSAGE_CHARS * 2));
    expect(diagnosticsSnapshot()[0].message).toHaveLength(MAX_MESSAGE_CHARS);
    clearDiagnostics();
    recordDiagnostic('error', 'a', { b: 1 }, 3);
    expect(diagnosticsSnapshot()[0].message).toBe('a {"b":1} 3');
  });

  it('describes an Error by its stack and survives an unserialisable value', () => {
    recordDiagnostic('error', new Error('boom'));
    expect(diagnosticsSnapshot()[0].message).toContain('boom');
    const cyclic: Record<string, unknown> = {};
    cyclic.self = cyclic;
    expect(() => recordDiagnostic('error', cyclic)).not.toThrow();
  });

  it('hands out a copy, so a caller cannot edit the buffer', () => {
    recordDiagnostic('error', 'one');
    diagnosticsSnapshot()[0].message = 'changed';
    expect(diagnosticsSnapshot()[0].message).toBe('one');
  });
});

describe('forwarding failures to the GUI log', () => {
  beforeEach(() => clearDiagnostics());
  afterEach(() => setDiagnosticSink(null));

  it('forwards uncaught and render failures with more of the text, never console output', () => {
    const got: ForwardedDiagnostic[] = [];
    setDiagnosticSink((d) => got.push(d));
    recordDiagnostic('render', '[rail]', new Error('boom'));
    recordDiagnostic('unhandledrejection', 'x'.repeat(MAX_MESSAGE_CHARS + 100));
    recordDiagnostic('console.error', 'chatter');
    recordDiagnostic('console.warn', 'chatter');

    expect(got.map((d) => d.kind)).toEqual(['render', 'unhandledrejection']);
    expect(got[0].message).toContain('[rail]');
    expect(got[0].message).toContain('boom');
    // The buffer cuts for a person; the log keeps more for a developer.
    expect(got[1].message.length).toBe(MAX_MESSAGE_CHARS + 100);
    expect(got[1].message.length).toBeLessThanOrEqual(FORWARD_MAX_CHARS);
  });

  it('forwards a burst, then counts the rest onto the next one sent', () => {
    vi.useFakeTimers();
    try {
      const got: ForwardedDiagnostic[] = [];
      setDiagnosticSink((d) => got.push(d));
      for (let i = 0; i < FORWARD_BURST + 5; i++) recordDiagnostic('error', `e${i}`);
      expect(got).toHaveLength(FORWARD_BURST);

      vi.advanceTimersByTime(FORWARD_WINDOW_MS);
      recordDiagnostic('error', 'later');
      expect(got).toHaveLength(FORWARD_BURST + 1);
      expect(got.at(-1)).toMatchObject({ message: 'later', suppressed: 5 });
    } finally {
      vi.useRealTimers();
    }
  });

  it('survives a sink that throws, and keeps the entry in the buffer', () => {
    setDiagnosticSink(() => { throw new Error('transport gone'); });
    expect(() => recordDiagnostic('error', 'kept')).not.toThrow();
    expect(diagnosticsSnapshot().at(-1)!.message).toBe('kept');
  });
});

it('keeps a window error, and not the browser\'s note that resize reports go to the next frame', () => {
  const target = new EventTarget();
  const { error, warn } = console;
  try {
    installClientDiagnostics(target as unknown as Window);
    clearDiagnostics();
    const raise = (message: string) => target.dispatchEvent(Object.assign(new Event('error'), { message, error: null }));
    raise('ResizeObserver loop completed with undelivered notifications.');
    raise('Script error.');
    expect(diagnosticsSnapshot().map((d) => d.message)).toEqual(['Script error.']);
  } finally {
    Object.assign(console, { error, warn });
  }
});
