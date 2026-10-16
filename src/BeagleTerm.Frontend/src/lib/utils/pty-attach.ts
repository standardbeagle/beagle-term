/**
 * What a `process:error` means to a terminal that is ATTACHING to an existing process (a restored
 * or remounted block), as opposed to one that spawned it.
 *
 * The spawn path matched failures on its correlation id; the attach path matched nothing, so a
 * block re-attaching to a process that had died while it was unmounted sat as a live, empty
 * terminal forever. Three answers, kept apart because they mean opposite things:
 *
 * - `gone`    — `not-found` from the host that owns the process: the only proof it no longer
 *               exists. The block ends and its restore record goes. Accepted whoever asked: it
 *               is a fact about the process, not about this window's request.
 * - `failed`  — this attach (matched on its own correlation id) was refused for any other reason:
 *               a transient bridge fault, a busy daemon. Said on the block; nothing is forgotten,
 *               because nothing is proven.
 * - `ignore`  — not this attach's answer, or `held-elsewhere` (another window holds the process,
 *               which the process store reports as an interruption with a takeover).
 */
export type AttachErrorVerdict = 'gone' | 'failed' | 'ignore';

export function classifyAttachError(
  payload: { processId?: string | null; correlationId?: string | null; code?: string | null } | null | undefined,
  attach: { processId: string; correlationId: string | null }
): AttachErrorVerdict {
  if (!payload) return 'ignore';
  if (payload.code === 'held-elsewhere') return 'ignore';
  const mine = !!attach.correlationId && payload.correlationId === attach.correlationId;
  const aboutIt = !!payload.processId && payload.processId === attach.processId;
  if (payload.code === 'not-found' && (mine || aboutIt)) return 'gone';
  return mine ? 'failed' : 'ignore';
}
