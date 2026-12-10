import { describe, it, expect } from 'vitest';
import { reportedExitCode } from './exit-status';

describe('reportedExitCode', () => {
  it('reads a placeholder code (exitCodeKnown: false) as no code', () => {
    expect(reportedExitCode({ exitCode: -1, exitCodeKnown: false })).toBeNull();
  });

  it('keeps a real -1, and every code from a daemon that predates the flag', () => {
    expect(reportedExitCode({ exitCode: -1, exitCodeKnown: true })).toBe(-1);
    expect(reportedExitCode({ exitCode: -1 })).toBe(-1);
    expect(reportedExitCode({ exitCode: 0 })).toBe(0);
  });

  it('is null when no code was sent', () => {
    expect(reportedExitCode({})).toBeNull();
    expect(reportedExitCode({ exitCode: null })).toBeNull();
  });
});
