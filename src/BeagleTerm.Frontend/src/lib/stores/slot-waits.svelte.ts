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
 */
import { flushSync } from 'svelte';
import { on } from './messages';
import { tryRequest } from './rpc';
import { resolveActivityState, type ActivityState } from '$lib/utils/activity-state';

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
}

interface SlotWaitingPayload {
  correlationId?: string;
  sessionManagerId?: string;
  allocationId?: string;
  host?: string;
  queue?: string;
  position?: number | null;
  program?: string;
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

/** "Waiting for an agent slot · 2nd in line on basebox". */
export function slotWaitText(w: Pick<SlotWait, 'position' | 'host'>): string {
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
      movedAt: held && held.position === position ? held.movedAt : now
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

    /** Test reset. */
    reset() {
      for (const u of unsubs) u();
      unsubs = [];
      waits = new Map();
    }
  };
}

export const slotWaitStore = createSlotWaitStore();
