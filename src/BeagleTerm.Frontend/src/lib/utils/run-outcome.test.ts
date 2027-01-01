import { describe, it, expect } from 'vitest';
import { causeWords, exitWords, outcomeAlerts, outcomeTone, parseRunOutcome } from './run-outcome';

describe('the daemon\'s run outcome', () => {
  it('is read off the wire, and anything else is no outcome', () => {
    expect(parseRunOutcome({ outcome: 'failed-verdict', cause: 'tests-failed', alerts: false }))
      .toEqual({ outcome: 'failed-verdict', cause: 'tests-failed', cancelledBy: null, alerts: false });
    expect(parseRunOutcome({ outcome: 'exploded' })).toBeUndefined();
    expect(parseRunOutcome(null)).toBeUndefined();
    expect(parseRunOutcome('passed')).toBeUndefined();
  });

  it('alarms only for what the daemon said is the machinery\'s fault', () => {
    expect(outcomeAlerts({ outcome: 'infra-failed', cause: 'tool-missing', alerts: true })).toBe(true);
    expect(outcomeAlerts({ outcome: 'cancelled', cancelledBy: 'system', alerts: true })).toBe(true);
    // Failing tests: the run did its job. Never an alarm.
    expect(outcomeAlerts({ outcome: 'failed-verdict', cause: 'tests-failed', alerts: false })).toBe(false);
    expect(outcomeAlerts({ outcome: 'unknown', alerts: false })).toBe(false);
    // No outcome (an older daemon, history): the window does not invent one from the exit code.
    expect(outcomeAlerts(undefined)).toBe(false);
  });

  it('is drawn as success, a finding, an alarm, or muted', () => {
    expect(outcomeTone({ outcome: 'passed', alerts: false })).toBe('success');
    expect(outcomeTone({ outcome: 'failed-verdict', alerts: false })).toBe('finding');
    expect(outcomeTone({ outcome: 'infra-failed', alerts: true })).toBe('alarm');
    expect(outcomeTone({ outcome: 'cancelled', cancelledBy: 'owner', alerts: false })).toBe('muted');
    expect(outcomeTone({ outcome: 'unknown', alerts: false })).toBe('muted');
    expect(outcomeTone(undefined)).toBe('muted');
  });

  it('says its cause in words', () => {
    expect(causeWords({ outcome: 'failed-verdict', cause: 'tests-failed', alerts: false })).toBe('tests failed');
    expect(causeWords({ outcome: 'infra-failed', cause: 'tool-missing', alerts: true })).toBe('program not found');
    expect(causeWords({ outcome: 'failed-verdict', cause: 'exit-3', alerts: false })).toBe('exit 3');
    expect(causeWords({ outcome: 'unknown', cause: 'signal-1', alerts: false })).toBe('signal 1');
    expect(causeWords({ outcome: 'failed-verdict', cause: 'crashed', alerts: false })).toBe('the program crashed');
    expect(causeWords({ outcome: 'unknown', cause: 'killed-sigkill', alerts: false })).toBe('killed, not known by whom');
    expect(causeWords({ outcome: 'passed', alerts: false })).toBeNull();
  });
});

describe('exitWords', () => {
  it('calls only the machinery\'s own fault a failure; a verdict is said plainly', () => {
    expect(exitWords(0)).toBe('done');
    expect(exitWords(null)).toBe('ended');
    expect(exitWords(-1)).toBe('ended');
    expect(exitWords(1, { outcome: 'failed-verdict', cause: 'tests-failed', alerts: false })).toBe('tests failed');
    expect(exitWords(2)).toBe('exit 2');
    expect(exitWords(127, { outcome: 'infra-failed', cause: 'tool-missing', alerts: true })).toBe('failed · exit 127');
    expect(exitWords(null, { outcome: 'infra-failed', cause: 'lost', alerts: true })).toBe('failed · lost');
    expect(exitWords(null, { outcome: 'infra-failed', cause: 'never-ran', alerts: true })).toBe('did not start');
  });

  it('says of a run the session server took with it that it was cut off, muted, whatever code it left', () => {
    const cut = { outcome: 'unknown', cause: 'cut-off-not-run-again', alerts: false } as const;
    for (const code of [null, undefined, -1, 1]) expect(exitWords(code, cut)).toBe('cut off, not run again');
    expect(causeWords(cut)).toBe('cut off, not run again');
    expect(outcomeTone(cut)).toBe('muted');
    expect(outcomeAlerts(cut)).toBe(false);
  });

  it('says why nobody knows how a run ended, in the daemon\'s words and without a code', () => {
    const reason = "The result isn't known: this system can't report it after an update.";
    const o = parseRunOutcome({ outcome: 'unknown', cause: 'untold-after-update', alerts: false, reason });
    expect(causeWords(o)).toBe(reason);
    expect(exitWords(null, o)).toBe('ended · result not known');
    expect(exitWords(null)).toBe('ended');
  });
});
