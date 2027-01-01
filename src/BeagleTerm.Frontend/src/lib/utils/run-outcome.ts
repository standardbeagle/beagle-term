/**
 * How a finished command, terminal, operation or check ended — the session daemon's `outcome`
 * (RunOutcome.cs): `passed`, `failed-verdict`, `infra-failed`, `cancelled`, `unknown`.
 *
 * A failing test is a success for the terminal: a run that executed and delivered a verdict
 * (failing tests, lint findings, a build error in the user's code) is a FINDING, shown plainly —
 * never a red terminal, a red tab, an alarm or an attention escalation. Only the machinery's own
 * faults alert, and the daemon says which (`alerts`). This module only reads what it sent; it
 * never re-decides from an exit code. Pure, so the rendering rules are tested without a component.
 */

export type RunOutcomeKind = 'passed' | 'failed-verdict' | 'infra-failed' | 'cancelled' | 'unknown';

export interface RunOutcome {
  outcome: RunOutcomeKind;
  /** A short word for why (`tests-failed`, `tool-missing`, `lost`, …), or null. */
  cause?: string | null;
  /** For a cancel: `owner`, `system` or `relocated`. */
  cancelledBy?: string | null;
  /** The daemon's answer to "is this the machinery's fault": an infra failure, or a cancel by the system. */
  alerts: boolean;
  /** The daemon's sentence for why nobody knows how it ended, or null. */
  reason?: string | null;
}

const KINDS: ReadonlySet<string> = new Set(['passed', 'failed-verdict', 'infra-failed', 'cancelled', 'unknown']);

/** The outcome off the wire, or undefined when there is none (still running, or an older daemon). */
export function parseRunOutcome(raw: unknown): RunOutcome | undefined {
  if (!raw || typeof raw !== 'object') return undefined;
  const r = raw as Record<string, unknown>;
  if (typeof r.outcome !== 'string' || !KINDS.has(r.outcome)) return undefined;
  return {
    outcome: r.outcome as RunOutcomeKind,
    cause: typeof r.cause === 'string' ? r.cause : null,
    cancelledBy: typeof r.cancelledBy === 'string' ? r.cancelledBy : null,
    alerts: r.alerts === true,
    ...(typeof r.reason === 'string' ? { reason: r.reason } : {})
  };
}

/** Whether to alarm: only what the daemon said was the machinery's fault. No outcome never alarms. */
export function outcomeAlerts(o: RunOutcome | undefined | null): boolean {
  return o?.alerts === true;
}

/** Ended because its owner asked (a kill, a closed terminal, Ctrl+C): nothing went wrong, whatever its exit code. */
export function stoppedOnRequest(o: RunOutcome | undefined | null): boolean {
  return o?.outcome === 'cancelled' && !o.alerts;
}

/**
 * How a result is drawn: `success` (green tick), `finding` (a verdict to read — neutral, informative),
 * `alarm` (the machinery failed — red), `muted` (cancelled, not known, or no outcome sent).
 */
export type OutcomeTone = 'success' | 'finding' | 'alarm' | 'muted';

export function outcomeTone(o: RunOutcome | undefined | null): OutcomeTone {
  if (!o) return 'muted';
  if (o.alerts) return 'alarm';
  if (o.outcome === 'passed') return 'success';
  if (o.outcome === 'failed-verdict') return 'finding';
  return 'muted';
}

/** What every list, panel and notice says of a run the session server took with it: ended, not a failure, not run again. */
export const CUT_OFF_WORDS = 'cut off, not run again';
const CUT_OFF_CAUSE = 'cut-off-not-run-again';
/** It was started again, and nobody can say whether that worked. */
const CUT_OFF_UNSURE_CAUSE = 'cut-off-restart-unsure';

/** Whether the session server went while it ran, so it has no result. */
function wasCutOff(o: RunOutcome | undefined | null): boolean {
  return o?.cause === CUT_OFF_CAUSE || o?.cause === CUT_OFF_UNSURE_CAUSE;
}

const CAUSE_WORDS: Record<string, string> = {
  [CUT_OFF_CAUSE]: CUT_OFF_WORDS,
  [CUT_OFF_UNSURE_CAUSE]: 'cut off, may be running',
  'tests-failed': 'tests failed',
  vacuous: 'no tests ran',
  errors: 'errors found',
  'harness-unreadable': 'test harness could not read its results',
  'report-unreadable': 'test report unreadable',
  usage: 'invoked wrongly',
  missing: 'a dependency is missing',
  'host-busy': 'host too busy to judge',
  tempfail: 'host busy, nothing ran',
  timeout: 'timed out',
  crashed: 'the program crashed',
  'no-test-seen': 'no test was seen to run',
  'tool-missing': 'program not found',
  'killed-sigkill': 'killed, not known by whom',
  lost: 'lost',
  'never-ran': 'did not start',
  transport: 'connection lost',
  'session-busy': 'session busy',
  sync: 'could not change directory',
  internal: 'internal error',
  'runspace-abandoned': 'session given up',
  'session-stopping': 'session stopping',
  interrupted: 'interrupted',
  cancelled: 'cancelled',
  abandoned: 'did not stop',
  'exit-unknown': 'exit status not known',
  'record-evicted': 'record dropped'
};

/** The cause in words for a tooltip ("tests failed", "program not found"), or null. */
export function causeWords(o: RunOutcome | undefined | null): string | null {
  if (o?.reason) return o.reason;
  const c = o?.cause;
  if (!c) return null;
  if (CAUSE_WORDS[c]) return CAUSE_WORDS[c];
  const exit = /^exit-(-?\d+)$/.exec(c);
  if (exit) return `exit ${exit[1]}`;
  const sig = /^signal-(\d+)$/.exec(c);
  if (sig) return `signal ${sig[1]}`;
  return c.replace(/-/g, ' ');
}

/**
 * How an ended terminal says so in a list. Only the machinery's own fault is a failure; a program that ran and exited
 * non-zero says its verdict plainly ("tests failed", "exit 2"). A negative code is one nobody knows.
 */
export function exitWords(exitCode: number | null | undefined, o?: RunOutcome | null): string {
  if (o?.cause === 'never-ran') return causeWords(o)!;
  if (outcomeAlerts(o)) return typeof exitCode === 'number' ? `failed · exit ${exitCode}` : `failed · ${causeWords(o) ?? 'unknown'}`;
  if (wasCutOff(o)) return causeWords(o) ?? CUT_OFF_WORDS;
  if (exitCode === 0) return 'done';
  if (typeof exitCode !== 'number' || exitCode < 0) return o?.reason ? 'ended · result not known' : 'ended';
  return o?.outcome === 'failed-verdict' ? causeWords(o) ?? `exit ${exitCode}` : `exit ${exitCode}`;
}
