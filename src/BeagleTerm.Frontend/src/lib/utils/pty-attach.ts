import { LINK_DOWN_CODE } from '$lib/stores/late-delivery';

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
 * - `restarted` — `daemon-restarted`: the backend retired the session manager this attach named
 *               because its daemon was REPLACED. The process died with that daemon — a casualty,
 *               not an exit: a tombstone with Restart, and the record kept (the restore contract).
 * - `ignore`  — not this attach's answer, or `held-elsewhere` (another window holds the process,
 *               which the process store reports as an interruption with a takeover).
 */
export type AttachErrorVerdict = 'gone' | 'failed' | 'restarted' | 'ignore';

/** The backend's code for "the manager this named was retired with its replaced daemon" (BridgeRefusals). */
export const DAEMON_RESTARTED_CODE = 'daemon-restarted';

export function classifyAttachError(
  payload: { processId?: string | null; correlationId?: string | null; code?: string | null } | null | undefined,
  attach: { processId: string; correlationId: string | null }
): AttachErrorVerdict {
  if (!payload) return 'ignore';
  if (payload.code === 'held-elsewhere') return 'ignore';
  const mine = !!attach.correlationId && payload.correlationId === attach.correlationId;
  const aboutIt = !!payload.processId && payload.processId === attach.processId;
  if (payload.code === 'not-found' && (mine || aboutIt)) return 'gone';
  if (payload.code === DAEMON_RESTARTED_CODE && (mine || aboutIt)) return 'restarted';
  return mine ? 'failed' : 'ignore';
}

/**
 * What a refusal of a terminal's own WRITE (`process:input`, matched on the write's correlation id
 * by the caller) means. A refused write must never be silent — a pane that takes focus and drops
 * every key is the worst failure a terminal has:
 *
 * - `gone`        — `not-found` from the named host (ProcessHandler only gives it for a known
 *                   route): the process does not exist. The block ends.
 * - `ended`       — `process-exited`: the program is over and its exit report is on its way. Nothing to recover.
 * - `restarted`   — `daemon-restarted`: its daemon was replaced. Tombstone with Restart.
 * - `ignore`      — `held-elsewhere`: the process store already reports it with a takeover.
 * - `offline`     — `link-down`: this page's own link to the backend is down, so the key was refused
 *                   unsent (late-delivery.ts) and the user told once for all of them. Says nothing
 *                   about the process: no interruption.
 * - `undelivered` — anything else (an unknown or disconnected session manager, a busy daemon):
 *                   nothing is proven, so an `unverified` interruption — retried quietly, then
 *                   Retry / Dismiss on the pane.
 */
export type InputErrorVerdict = 'gone' | 'ended' | 'restarted' | 'ignore' | 'offline' | 'undelivered';

export function classifyInputError(payload: { code?: string | null } | null | undefined): InputErrorVerdict {
  const code = payload?.code;
  if (code === 'held-elsewhere') return 'ignore';
  if (code === 'not-found') return 'gone';
  if (code === 'process-exited') return 'ended';
  if (code === DAEMON_RESTARTED_CODE) return 'restarted';
  if (code === LINK_DOWN_CODE) return 'offline';
  return 'undelivered';
}

/** How long a terminal waits for a box on screen before its program is started without one. */
export const UNSEEN_START_MS = 500;

/**
 * The size of a program started before its terminal has a box: a tile's pane drawn as a strip or as text, a docked
 * tile, a restart on a desktop nobody looks at (desktopStore.spawnInlineNow). The terminal tells the PTY its real size
 * when it is first shown.
 */
export const UNMEASURED_SPAWN = { cols: 120, rows: 32 } as const;
