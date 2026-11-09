import { beforeEach, describe, expect, it } from 'vitest';
import {
  MAX_ENTRIES,
  MAX_MESSAGE_CHARS,
  clearDiagnostics,
  diagnosticsSnapshot,
  recordDiagnostic,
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
