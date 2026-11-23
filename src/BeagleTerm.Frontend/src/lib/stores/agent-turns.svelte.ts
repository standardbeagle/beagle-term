/**
 * Agent turn state, as the session daemon reports it (B11). One reader on the page, one rule.
 *
 * The daemon owns each agent's turn counters (`AgentTurnState`): ACP and Copilot count a turn per
 * prompt, a `/claude` pipes process per `turnStart` write, ended by the CLI's own result line.
 * Every message that carries the state carries ALL of it, with a `stateVersion` that rises on
 * every change, so the page never merges: a message is applied when its version is newer than
 * what is held, and is otherwise older, whatever its kind and whenever it arrived.
 *
 * Kept per agent attachment id (ACP / Copilot session id, `/claude` process id). In memory only:
 * a reload re-learns everything from the daemon's attach and list replies.
 *
 * Not here yet: the thread's working mark and the reconcile that files a return (SPEC §3.7 steps
 * 3–4) belong to the Inbox, which is a later item. `apply` already reports what it did, which is
 * the seam they hang off.
 */
import { SvelteMap } from 'svelte/reactivity';

/** What a message says about the state it carries. */
export type TurnKind = 'snapshot' | 'began' | 'ended';

export interface TurnLastOutcome {
  ordinal: number;
  /** `done` | `failed` | `cancelled` | `exited`; absent when the agent's last word was not recognised. */
  outcome?: string;
  /** Present (true) only when that turn could not be told apart from another. */
  uncertain?: boolean;
}

/** The daemon's whole turn state, as it travels (`AgentTurnSnapshot.ToWire()`). */
export interface TurnStateWire {
  stateVersion: number;
  turnOrdinal: number;
  completedOrdinal: number;
  uncertain: boolean;
  errorReported: boolean;
  lastOutcome?: TurnLastOutcome | null;
}

/** What the page reads. `running`: a turn has begun that has not ended. */
export interface TurnView {
  turnOrdinal: number;
  completedOrdinal: number;
  running: boolean;
  uncertain: boolean;
  errorReported: boolean;
  lastOutcome?: TurnLastOutcome;
}

/** What one `apply` did — for the caller (and, later, the marks) to act on. */
export type ApplyResult =
  /** Replaced the held state. `advanced`: an ordinal moved, or it was the first state after a baseline. */
  | { applied: true; advanced: boolean; state: TurnView | undefined }
  /** No baseline yet: kept as the key's pending record (or dropped as older than it). */
  | { applied: false; reason: 'pending' }
  /** Not newer than what is held. */
  | { applied: false; reason: 'stale' };

/** How many keys may hold a pending (pre-baseline) record at once; the oldest is evicted. */
export const MAX_PENDING_TURN_KEYS = 32;

function num(v: unknown): number | null {
  return typeof v === 'number' && Number.isFinite(v) ? v : null;
}

function parseState(o: Record<string, unknown>): TurnStateWire | null {
  const stateVersion = num(o.stateVersion);
  const turnOrdinal = num(o.turnOrdinal);
  const completedOrdinal = num(o.completedOrdinal);
  if (stateVersion === null || turnOrdinal === null || completedOrdinal === null) return null;
  let lastOutcome: TurnLastOutcome | null = null;
  const lo = o.lastOutcome;
  if (lo && typeof lo === 'object') {
    const r = lo as Record<string, unknown>;
    const ordinal = num(r.ordinal);
    if (ordinal !== null) {
      lastOutcome = { ordinal };
      if (typeof r.outcome === 'string') lastOutcome.outcome = r.outcome;
      if (r.uncertain === true) lastOutcome.uncertain = true;
    }
  }
  return {
    stateVersion,
    turnOrdinal,
    completedOrdinal,
    uncertain: o.uncertain === true,
    errorReported: o.errorReported === true,
    lastOutcome
  };
}

/**
 * Reads the turn state a message carries. ACP / Copilot messages and every snapshot nest it as
 * `turnState`; `process:turn` carries it flattened beside `processId`. Returns `null` when the
 * message says explicitly there is none (`turnState: null`: a recovered or untracked session),
 * and `undefined` when the message does not speak to it at all (an older daemon).
 */
export function readTurnState(payload: unknown): TurnStateWire | null | undefined {
  if (!payload || typeof payload !== 'object') return undefined;
  const p = payload as Record<string, unknown>;
  if ('turnState' in p) {
    const ts = p.turnState;
    return ts && typeof ts === 'object' ? parseState(ts as Record<string, unknown>) : null;
  }
  if ('stateVersion' in p) return parseState(p) ?? undefined;
  return undefined;
}

function view(s: TurnStateWire): TurnView {
  const v: TurnView = {
    turnOrdinal: s.turnOrdinal,
    completedOrdinal: s.completedOrdinal,
    running: s.turnOrdinal > s.completedOrdinal,
    uncertain: s.uncertain,
    errorReported: s.errorReported
  };
  if (s.lastOutcome) v.lastOutcome = { ...s.lastOutcome };
  return v;
}

interface Held {
  /** null: the daemon gave no state (a null snapshot) — the thread is unresolved. */
  state: TurnStateWire | null;
}

function createAgentTurnsStore() {
  // Reactive: stateOf() is read by the chats' spinners and, later, the rail.
  const held = new SvelteMap<string, Held>();
  // Live messages that arrived before the key's baseline. Plain: nothing renders them.
  const pending = new Map<string, { kind: Exclude<TurnKind, 'snapshot'>; state: TurnStateWire }>();

  function holdPending(key: string, kind: Exclude<TurnKind, 'snapshot'>, state: TurnStateWire): void {
    const existing = pending.get(key);
    if (existing && existing.state.stateVersion >= state.stateVersion) return;
    if (!existing && pending.size >= MAX_PENDING_TURN_KEYS) {
      const oldest = pending.keys().next().value;
      if (oldest !== undefined) pending.delete(oldest);
    }
    // Re-inserted, so the Map's order stays oldest-first for eviction.
    pending.delete(key);
    pending.set(key, { kind, state });
  }

  function replace(key: string, next: TurnStateWire | null, firstAfterBaseline: boolean): ApplyResult {
    const prev = held.get(key)?.state ?? null;
    held.set(key, { state: next });
    const advanced = firstAfterBaseline || !prev || !next
      || next.turnOrdinal !== prev.turnOrdinal || next.completedOrdinal !== prev.completedOrdinal;
    return { applied: true, advanced, state: next ? view(next) : undefined };
  }

  /**
   * Every message that carries turn state goes through here. `state` null is a snapshot in which
   * the daemon reported none. Returns what it did.
   */
  function apply(key: string, kind: TurnKind, state: TurnStateWire | null): ApplyResult {
    const current = held.get(key);

    if (kind === 'snapshot') {
      // Step 1: a snapshot is a baseline. A null one makes the thread unresolved.
      if (state === null) {
        pending.delete(key);
        return replace(key, null, true);
      }
      if (current?.state && state.stateVersion <= current.state.stateVersion) {
        return { applied: false, reason: 'stale' };
      }
      const result = replace(key, state, !current);
      // The record held for want of a baseline is applied after it — nearly always as older.
      const waiting = pending.get(key);
      if (waiting) {
        pending.delete(key);
        const after = apply(key, waiting.kind, waiting.state);
        if (after.applied) return after;
      }
      return result;
    }

    if (state === null) return { applied: false, reason: 'stale' };
    if (!current) {
      holdPending(key, kind, state);
      return { applied: false, reason: 'pending' };
    }
    // Step 2: newer replaces, whole; everything else is older. A held null (unresolved) has no
    // version, so the next live state is newer by definition.
    if (current.state && state.stateVersion <= current.state.stateVersion) {
      return { applied: false, reason: 'stale' };
    }
    return replace(key, state, current.state === null);
  }

  /** This page created the session or process: it has begun no turns. Never for an attach. */
  function created(key: string): void {
    if (held.has(key)) return;
    apply(key, 'snapshot', {
      stateVersion: 0, turnOrdinal: 0, completedOrdinal: 0, uncertain: false, errorReported: false
    });
  }

  /** The connection dropped: nothing held is the daemon's answer any more, and there is no baseline. */
  function invalidate(key: string): void {
    held.delete(key);
    pending.delete(key);
  }

  /** The chat was closed, or its attachment forgotten or re-keyed. */
  function forget(key: string): void {
    held.delete(key);
    pending.delete(key);
  }

  function stateOf(key: string): TurnView | undefined {
    const h = held.get(key);
    return h?.state ? view(h.state) : undefined;
  }

  /** Test/diagnostic: sizes of what is held. */
  function retainedCounts() {
    return { held: held.size, pending: pending.size };
  }

  function reset(): void {
    held.clear();
    pending.clear();
  }

  return { apply, created, invalidate, forget, stateOf, retainedCounts, reset };
}

export const agentTurns = createAgentTurnsStore();
