/**
 * Terminals waiting for an agent slot before their program starts (docs/features/fleet-allocation.md,
 * "Enforcement"). The daemon decides: a spawn of an agent CLI takes a hold in its host's tman
 * `agents` queue first, and while tman has not admitted it the daemon tells the spawning window
 * `process:slotWaiting {correlationId, allocationId, host, queue, position, program}` — again each
 * time its place moves. The spawn's own answer ends the wait: `process:spawned` (admitted, the
 * program is running) or `process:error` (`code: 'slot-cancelled'` when the user cancelled it;
 * nothing started).
 *
 * Kept here by the spawn's correlation id, not in the block: a desktop switch remounts the block,
 * which adopts its pending spawn's correlation id (desktopStore.getPendingInlineSpawn), and the
 * daemon does not repeat a wait whose place has not moved. The store outlives the component
 * (.claude/rules/no-dom-state.md).
 *
 * Cancel is the daemon's own path: `fleet:cancel` of the hold, as the user, sent to the daemon that
 * owns the terminal's session manager (that daemon holds the hold). It ends the wait, and the daemon
 * answers the spawn with `slot-cancelled`.
 *
 * The daemon also re-takes a wait tman is not acting on (a tman that judges a waiter by the budget it
 * started with never admits it when slots are added): it books the hold again under the same id and
 * says so once, `retaken: 'slots-added' | 'room' | 'retry'`, which the strip words in place of the
 * place in line until the place next moves. "Retry now" asks for that re-take at once (`fleet:retry`,
 * to the same daemon); the daemon decides — with no room for it the answer is `no-room` and the place
 * is kept.
 */
import { flushSync } from 'svelte';
import { on } from './messages';
import { tryRequest } from './rpc';
import { resolveActivityState, type ActivityState } from '$lib/utils/activity-state';

/** Why the daemon re-took a wait: slots were added, a slot was free that tman did not hand over, the user's Retry. */
export type SlotRetake = 'slots-added' | 'room' | 'retry';

/** What `fleet:retry` answered: re-taken, or why not (`no-room` keeps the place). */
export interface SlotRetryOutcome {
  retaken: boolean;
  why?: string;
  position?: number;
  /** The daemon's refusal (not-found, not-yours, the link), when there was no answer. */
  error?: string;
}

export interface SlotWait {
  correlationId: string;
  sessionManagerId?: string;
  /** The hold's id on its daemon: what Cancel names. */
  allocationId: string;
  /** The machine the terminal runs on, as the daemon names it. */
  host?: string;
  queue?: string;
  /** Place in tman's queue: 1 is next. Absent while tman has not said. */
  position?: number;
  program?: string;
  /** When this wait was first seen, and when its place last moved (epoch ms). */
  since: number;
  movedAt: number;
  /** Set from the daemon's notice that it re-took the hold, until its place next moves. */
  retaken?: SlotRetake;
}

interface SlotWaitingPayload {
  correlationId?: string;
  sessionManagerId?: string;
  allocationId?: string;
  host?: string;
  queue?: string;
  position?: number | null;
  program?: string;
  retaken?: string | null;
}

function retakeOf(v: unknown): SlotRetake | undefined {
  return v === 'slots-added' || v === 'room' || v === 'retry' ? v : undefined;
}

/** The strip's words for a Retry the daemon did not act on. */
export function slotRetryText(o: SlotRetryOutcome, host?: string): string | null {
  if (o.retaken) return null;
  if (o.error) return o.error;
  const on = host ? ` on ${host}` : '';
  switch (o.why) {
    case 'no-room': {
      const place = typeof o.position === 'number' && o.position > 0 ? ` (${ordinal(o.position)} in line)` : '';
      return `No free slot yet${on} — kept its place${place}`;
    }
    case 'not-waiting': return 'Its slot was already granted';
    case 'unreachable': return `tman${on} did not answer`;
    case 'not-listed': return `tman${on} does not list it yet — try again in a moment`;
    default: return 'Not retried';
  }
}

/** Waits remembered at most; a spawn whose answer never comes must not keep one forever. */
export const MAX_SLOT_WAITS = 64;

/** "1st", "2nd", "3rd", "11th", "22nd". */
export function ordinal(n: number): string {
  const v = n % 100;
  if (v >= 11 && v <= 13) return `${n}th`;
  switch (n % 10) {
    case 1: return `${n}st`;
    case 2: return `${n}nd`;
    case 3: return `${n}rd`;
    default: return `${n}th`;
  }
}

/**
 * "Waiting for an agent slot · 2nd in line on basebox"; after a re-take, what happened instead:
 * "Slots were added on basebox — starting".
 */
export function slotWaitText(w: Pick<SlotWait, 'position' | 'host' | 'retaken'>): string {
  if (w.retaken) {
    const on = w.host ? ` on ${w.host}` : '';
    switch (w.retaken) {
      case 'slots-added': return `Slots were added${on} — starting`;
      case 'room': return `A slot is free${on} — starting`;
      case 'retry': return `Retried${on} — starting`;
    }
  }
  const parts = ['Waiting for an agent slot'];
  const place = typeof w.position === 'number' && w.position > 0 ? `${ordinal(w.position)} in line` : '';
  const where = w.host ? `on ${w.host}` : '';
  const tail = [place, where].filter(Boolean).join(' ');
  if (tail) parts.push(tail);
  return parts.join(' · ');
}

/**
 * The wait in the app's activity vocabulary. A queued spawn is a request in flight (`busy`) that
 * nobody but tman can move — never `needs-input`. Movement in the line is its progress, so it reads
 * `working` while its place moves and `stalled` once it has sat still past the usual quiet limit.
 */
export function slotWaitActivity(w: Pick<SlotWait, 'movedAt'>, now: number): ActivityState {
  return resolveActivityState({ connected: true, busy: true, blockedOnUser: false, lastActivityAt: w.movedAt, now });
}

function createSlotWaitStore() {
  let waits = $state<Map<string, SlotWait>>(new Map());
  let unsubs: Array<() => void> = [];

  function forget(correlationId: string | undefined) {
    if (!correlationId || !waits.has(correlationId)) return;
    const next = new Map(waits);
    next.delete(correlationId);
    waits = next;
    flushSync();
  }

  function note(p: SlotWaitingPayload) {
    if (!p?.correlationId || !p.allocationId) return;
    const now = Date.now();
    const held = waits.get(p.correlationId);
    const position = typeof p.position === 'number' ? p.position : undefined;
    const fresh = retakeOf(p.retaken);
    // A re-take is said once; it stands until the place next moves.
    const retaken = fresh ?? (held && held.position === position ? held.retaken : undefined);
    const next = new Map(waits);
    while (!held && next.size >= MAX_SLOT_WAITS) {
      const oldest = next.keys().next().value;
      if (oldest === undefined) break;
      next.delete(oldest);
    }
    next.set(p.correlationId, {
      correlationId: p.correlationId,
      sessionManagerId: p.sessionManagerId,
      allocationId: p.allocationId,
      host: p.host,
      queue: p.queue,
      position,
      program: p.program,
      since: held?.since ?? now,
      movedAt: held && held.position === position && !fresh ? held.movedAt : now,
      retaken
    });
    waits = next;
    flushSync();
  }

  return {
    initialize(): () => void {
      for (const u of unsubs) u();
      unsubs = [
        on<SlotWaitingPayload>('process:slotWaiting', note),
        // The spawn's answer, either way, ends the wait.
        on<{ correlationId?: string }>('process:spawned', (p) => forget(p?.correlationId)),
        on<{ correlationId?: string }>('process:error', (p) => forget(p?.correlationId))
      ];
      return () => {
        for (const u of unsubs) u();
        unsubs = [];
      };
    },

    /** The wait of the spawn with this correlation id, if it is waiting. */
    get(correlationId: string | null | undefined): SlotWait | undefined {
      return correlationId ? waits.get(correlationId) : undefined;
    },

    /**
     * Ends the wait as the user. Nothing starts: the daemon answers the spawn `slot-cancelled`,
     * which clears it here. Returns the daemon's refusal, or null.
     */
    async cancel(correlationId: string): Promise<string | null> {
      const w = waits.get(correlationId);
      if (!w) return null;
      const outcome = await tryRequest('fleet:cancel', {
        allocationId: w.allocationId,
        machine: w.host,
        sessionManagerId: w.sessionManagerId,
        force: 'user'
      });
      return outcome.ok ? null : outcome.error.message;
    },

    /**
     * "Retry now": asks the daemon that holds the wait to re-take it at once. The daemon decides — it
     * re-takes only when tman's queue has room for it and everyone ahead of it, else answers why and
     * the place is kept. A re-take is then told here as any is (`process:slotWaiting {retaken}`).
     */
    async retry(correlationId: string): Promise<SlotRetryOutcome | null> {
      const w = waits.get(correlationId);
      if (!w) return null;
      const outcome = await tryRequest<{ retaken?: boolean; why?: string; position?: number | null }>('fleet:retry', {
        allocationId: w.allocationId,
        sessionManagerId: w.sessionManagerId
      });
      if (!outcome.ok) return { retaken: false, error: outcome.error.message };
      const v = outcome.value ?? {};
      return {
        retaken: v.retaken === true,
        why: typeof v.why === 'string' ? v.why : undefined,
        position: typeof v.position === 'number' ? v.position : undefined
      };
    },

    /** Test reset. */
    reset() {
      for (const u of unsubs) u();
      unsubs = [];
      waits = new Map();
    }
  };
}

export const slotWaitStore = createSlotWaitStore();
