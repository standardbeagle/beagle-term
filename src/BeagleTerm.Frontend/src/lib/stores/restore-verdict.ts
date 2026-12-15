/**
 * The backend's answer to "did this recorded session survive?", one per record.
 *
 * A recorded session the live list does not show running means one of three things — it exited
 * while the GUI was away, the daemon that owned it restarted and took it, or nobody can tell —
 * and only the first may end anything (AGENTS.md: "A restart is not an exit", "Never make a failed
 * reattach delete state"). The backend's `SessionReconciler.ForRecords` is the one owner of that
 * rule: restore sends the records it is verifying (`verify`) with the list request, and the reply
 * carries a verdict for each (`verdicts`). The frontend used to decide it itself from the raw list
 * (`daemonRestartedSince`), beside the backend deciding the same question for reconnects — and the
 * two disagreed on "unknown": the frontend forgot the record, the backend kept it.
 */
export type RestoreVerdict =
  | { verdict: 'alive' }
  | { verdict: 'exited'; exitCode?: number | null }
  | { verdict: 'daemon-restarted'; daemonInstanceId?: string | null }
  | { verdict: 'unverified'; reason?: string | null };

export type RestoreVerdicts = Record<string, RestoreVerdict> | null | undefined;

/** What restore asks about: each record's id and the daemon it was recorded under. */
export function verifyRecords(
  records: ReadonlyArray<{ id: string; daemonInstanceId?: string | null }>
): Array<{ id: string; daemonInstanceId?: string }> {
  return records.map((r) => (r.daemonInstanceId ? { id: r.id, daemonInstanceId: r.daemonInstanceId } : { id: r.id }));
}

const KNOWN = new Set(['alive', 'exited', 'daemon-restarted', 'unverified']);

/**
 * The verdict for `id`. A reply that carries none for it — a host or backend that predates the
 * field, or a malformed entry — is UNVERIFIED: the absence of an answer is never an exit.
 */
export function verdictFor(verdicts: RestoreVerdicts, id: string): RestoreVerdict {
  const v = verdicts?.[id];
  if (v && typeof v === 'object' && typeof v.verdict === 'string' && KNOWN.has(v.verdict)) return v;
  return { verdict: 'unverified', reason: 'the host gave no verdict for it' };
}

/** Why these could not be verified, when the host gave one reason for all of them; mixed reasons say nothing. */
export function unverifiedReason(verdicts: RestoreVerdicts, ids: readonly string[]): string | undefined {
  const reasons = new Set(ids.map((id) => {
    const v = verdictFor(verdicts, id);
    return v.verdict === 'unverified' ? v.reason ?? undefined : undefined;
  }));
  return reasons.size === 1 ? [...reasons][0] : undefined;
}
