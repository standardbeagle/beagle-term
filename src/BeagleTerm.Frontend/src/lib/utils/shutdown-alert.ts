/**
 * A pending shutdown of a host's session server, as the window shows it.
 *
 * The daemon owns the plan (`ShutdownPlanner`: reason, deadline, when-idle, which terminals are still
 * working); this is the pure half that reads its wire shape and words it for the host-level alert.
 * Nothing here decides whether a stop proceeds — the three choices go back to the daemon.
 */

/** The activity vocabulary (`activity-state.ts`) as the daemon reports it, for a terminal. */
export type ShutdownTerminalState = 'working' | 'needs-input' | 'idle' | 'unknown';

export interface ShutdownTerminal {
  processId: string;
  paneId: string | null;
  name: string;
  state: ShutdownTerminalState;
  /** Where it runs, the host's home as `~`; null when the daemon did not say. */
  cwd: string | null;
}

export type ShutdownAction = 'stop' | 'replace';

export interface ShutdownPlan {
  id: string;
  action: ShutdownAction;
  reason: string;
  /** `window` or `operator` — who started it. */
  requestedBy: string;
  state: 'pending' | 'proceeding';
  whenIdle: boolean;
  /**
   * No deadline: the daemon proceeds only once no terminal is working or waiting for input ("Replace when idle").
   * `deadlineAt` means nothing then.
   */
  untilIdle: boolean;
  /** How many terminals are waiting on the user. */
  needsInput: number;
  /** When the daemon proceeds, on THIS machine's clock (host clocks are not compared). */
  deadlineAt: number;
  /** How many terminals are still working. */
  working: number;
  terminals: ShutdownTerminal[];
  /**
   * The daemon process that holds the plan (`SessionServer.InstanceId`), or null from a daemon that did not say. A plan
   * lives in that process's memory only: once another instance answers for the host, the plan is gone with it.
   */
  instanceId: string | null;
  /**
   * The daemon will upgrade live (its own answer): `terminals`, `working` and `needsInput` are only what it cuts off,
   * and `moving` more terminals keep running. Nothing here re-derives which.
   */
  live: boolean;
  moving: number;
  /** The shells whose text the daemon could not save: it asks before it ends them. Empty when it asks nothing. */
  unsaved: ShutdownTerminal[];
  /** Going on also ends what still works: the replace does not wait for idle. */
  cutsWork: boolean;
}

const STATES: readonly ShutdownTerminalState[] = ['working', 'needs-input', 'idle', 'unknown'];

function asState(v: unknown): ShutdownTerminalState {
  return STATES.includes(v as ShutdownTerminalState) ? (v as ShutdownTerminalState) : 'unknown';
}

/** The terminals as the daemon sent them, made safe to hold. */
export function parseTerminals(raw: unknown): ShutdownTerminal[] {
  if (!Array.isArray(raw)) return [];
  const out: ShutdownTerminal[] = [];
  for (const t of raw) {
    if (!t || typeof t !== 'object') continue;
    const r = t as Record<string, unknown>;
    if (typeof r.processId !== 'string') continue;
    out.push({
      processId: r.processId,
      paneId: typeof r.paneId === 'string' ? r.paneId : null,
      name: typeof r.name === 'string' && r.name !== '' ? r.name : r.processId,
      state: asState(r.state),
      cwd: typeof r.cwd === 'string' && r.cwd !== '' ? r.cwd : null
    });
  }
  return out;
}

/**
 * A plan from a `sm:shutdown-pending` payload or a status reply, or null when it is not one. `now` is this
 * machine's clock: the deadline is `now + remainingMs`, never the host's own timestamp.
 */
export function parseShutdownPlan(raw: unknown, now: number): ShutdownPlan | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  if (typeof r.id !== 'string' || r.id === '') return null;
  const terminals = parseTerminals(r.terminals);
  const remaining = typeof r.remainingMs === 'number' && Number.isFinite(r.remainingMs) ? Math.max(0, r.remainingMs) : 0;
  return {
    id: r.id,
    action: r.action === 'replace' ? 'replace' : 'stop',
    reason: typeof r.reason === 'string' ? r.reason : '',
    requestedBy: typeof r.requestedBy === 'string' ? r.requestedBy : 'operator',
    state: r.state === 'proceeding' ? 'proceeding' : 'pending',
    whenIdle: r.whenIdle === true,
    untilIdle: r.untilIdle === true,
    needsInput: typeof r.needsInput === 'number' ? r.needsInput : terminals.filter((t) => t.state === 'needs-input').length,
    deadlineAt: now + remaining,
    working: typeof r.working === 'number' ? r.working : terminals.filter((t) => t.state === 'working').length,
    terminals,
    instanceId: typeof r.instanceId === 'string' && r.instanceId !== '' ? r.instanceId : null,
    live: r.liveUpgrade === true,
    moving: typeof r.moving === 'number' && Number.isFinite(r.moving) && r.moving > 0 ? Math.floor(r.moving) : 0,
    unsaved: parseTerminals(r.unsaved),
    cutsWork: r.cutsWork === true
  };
}

/** Whole seconds until the daemon proceeds (never negative). */
export function remainingSeconds(plan: Pick<ShutdownPlan, 'deadlineAt'>, now: number): number {
  return Math.max(0, Math.ceil((plan.deadlineAt - now) / 1000));
}

/** `m:ss`. */
export function formatCountdown(seconds: number): string {
  const s = Math.max(0, Math.floor(seconds));
  return `${Math.floor(s / 60)}:${String(s % 60).padStart(2, '0')}`;
}

export interface TerminalGroup {
  state: ShutdownTerminalState;
  label: string;
  terminals: ShutdownTerminal[];
}

const GROUP_LABEL: Record<ShutdownTerminalState, string> = {
  working: 'Working',
  'needs-input': 'Needs you',
  idle: 'Idle',
  unknown: 'Other'
};

/** The terminals by state, the ones still working first; a state with none is left out. */
export function terminalGroups(terminals: readonly ShutdownTerminal[]): TerminalGroup[] {
  return STATES.map((state) => ({
    state,
    label: GROUP_LABEL[state],
    terminals: terminals.filter((t) => t.state === state)
  })).filter((g) => g.terminals.length > 0);
}

export interface ShutdownLabels {
  /** What the plan's end is called: "Replace" / "Stop". */
  verb: string;
  now: string;
  whenIdle: string;
  cancel: string;
}

/** `live`: the daemon said the replace is a live upgrade, so `terminals` is what it cuts off and the rest keep running. */
export function labelsFor(action: ShutdownAction, terminals = 0, live = false): ShutdownLabels {
  if (live && action === 'replace') {
    return {
      verb: 'Upgrade',
      now: terminals > 0
        ? `Upgrade now — stops ${terminals} ${terminals === 1 ? 'terminal' : 'terminals'} that cannot move`
        : 'Upgrade now — terminals keep running',
      whenIdle: 'Upgrade when idle',
      cancel: 'Keep older server'
    };
  }
  const verb = action === 'replace' ? 'Replace' : 'Stop';
  const stops = terminals > 0 ? ` — stops ${terminals} ${terminals === 1 ? 'terminal' : 'terminals'}` : '';
  return {
    verb,
    now: `${verb} now${stops}`,
    // A replace that waits for idle DRAINS first (new terminals wait, running ones continue), then continues on the new server.
    whenIdle: action === 'replace' ? 'Drain, then replace' : `${verb} when idle`,
    cancel: action === 'replace' ? 'Keep older server' : 'Cancel'
  };
}

/** "claude in ~/work/core/agnt — working": a terminal as a person recognises it. */
export function terminalLine(t: Pick<ShutdownTerminal, 'name' | 'cwd' | 'state'>): string {
  const where = t.cwd ? ` in ${t.cwd}` : '';
  return `${t.name}${where} — ${STATE_WORDS[t.state]}`;
}

const STATE_WORDS: Record<ShutdownTerminalState, string> = {
  working: 'working',
  'needs-input': 'waiting for you',
  idle: 'idle',
  unknown: 'running'
};

/** "2 working, 1 waiting for you": what is busy, or null when nothing is. */
export function busyPhrase(working: number, needsInput: number): string | null {
  const parts: string[] = [];
  if (working > 0) parts.push(`${working} working`);
  if (needsInput > 0) parts.push(`${needsInput} waiting for you`);
  return parts.length ? parts.join(', ') : null;
}

/**
 * Which part of a plan the alert is in, and so which controls it offers — the words and the buttons are decided from this
 * one value, never separately:
 *
 * - `choose`: the daemon is waiting (a deadline, or until-idle with something still busy) — Now / When idle / Cancel;
 * - `ask`: the daemon could not save the text of some shells and asks before it ends them - go on / keep trying / Cancel;
 * - `going`: the wait is over — the daemon is proceeding, or an until-idle plan has nothing left to wait for and proceeds
 *   on its next tick. Progress only: offering "Replace now" or "Keep older server" here is offering a choice that has
 *   already been made, which is what read as "will be replaced now" beside three buttons.
 */
export type AlertPhase = 'choose' | 'ask' | 'going';

export function alertPhase(
  plan: Pick<ShutdownPlan, 'state' | 'untilIdle' | 'working' | 'needsInput'> & Partial<Pick<ShutdownPlan, 'unsaved'>>
): AlertPhase {
  if (plan.state === 'proceeding') return 'going';
  if (plan.unsaved?.length) return 'ask';
  if (plan.untilIdle && plan.working === 0 && plan.needsInput === 0) return 'going';
  return 'choose';
}

/** The question about shells whose text is not saved, or, once the user chose to wait, what goes on. */
export function unsavedSummary(plan: Pick<ShutdownPlan, 'unsaved' | 'live' | 'working' | 'cutsWork'>, hostLabel: string, waits: boolean): string {
  const n = plan.unsaved.length;
  const what = `earlier output from ${n} ${n === 1 ? 'terminal' : 'terminals'} on ${hostLabel}`;
  const verb = plan.live ? 'Upgrade' : 'Replace';
  // The list below names only the unsaved ones, so the work that ends is said here.
  const cuts = plan.cutsWork && plan.working > 0 ? ` ${plan.live ? 'Upgrading' : 'Replacing'} the server stops ${plan.working} running ${plan.working === 1 ? 'program' : 'programs'}.` : '';
  return waits
    ? `Still trying to save ${what}. ${plan.live ? 'Upgrades' : 'Replaces'} the server once it is saved.${cuts}`
    : `Could not save ${what}.${cuts} The server will be ${verb.toLowerCase()}d once saving succeeds. ${verb} now?`;
}

/** The daemon's default reason for a replace: the summary already says it, so the alert does not repeat it. */
export const REPLACE_REASON = 'replaced by a newer build';

/** The reason to show beside the summary, or null when there is none worth showing. */
export function shownReason(plan: Pick<ShutdownPlan, 'action' | 'reason'>): string | null {
  const reason = plan.reason.trim();
  if (!reason) return null;
  if (plan.action === 'replace' && reason.toLowerCase() === REPLACE_REASON) return null;
  return reason;
}

/** The one line the alert leads with. */
export function alertSummary(plan: ShutdownPlan, hostLabel: string, now: number): string {
  if (plan.live && plan.action === 'replace') {
    // A live upgrade: the terminals keep running, so the summary never says they stop; it names what it waits on.
    const keeps = plan.moving > 0 ? ` - ${plan.moving} ${plan.moving === 1 ? 'terminal keeps' : 'terminals keep'} running` : '';
    if (alertPhase(plan) === 'going') return `Upgrading the session server on ${hostLabel} now${keeps}`;
    const busy = busyPhrase(plan.working, plan.needsInput) ?? 'what cannot move';
    return `The session server on ${hostLabel} will be upgraded when what cannot move is idle - waiting on ${busy}${keeps}`;
  }
  const what = plan.action === 'replace' ? 'be replaced' : 'stop';
  if (alertPhase(plan) === 'going') {
    const idle = plan.state === 'pending' ? ' - every terminal is idle' : '';
    return plan.action === 'replace'
      ? `Replacing the session server on ${hostLabel} now${idle}`
      : `The session server on ${hostLabel} is stopping now${idle}`;
  }
  if (plan.untilIdle) {
    const busy = busyPhrase(plan.working, plan.needsInput) ?? 'its terminals';
    // A replace that waits for idle is the Drain phase: it says so, and what draining means for the user's terminals.
    const drain = plan.action === 'replace' ? 'Drain: ' : '';
    const rule = plan.action === 'replace' ? '. New terminals wait; running ones continue' : '';
    return `${drain}the session server on ${hostLabel} will ${what} when its terminals are idle - waiting on ${busy}${rule}`;
  }
  const wait = plan.whenIdle ? 'when every terminal is idle, or in ' : 'in ';
  const left = formatCountdown(remainingSeconds(plan, now));
  const still = plan.working > 0 ? ` - ${plan.working} still working` : ' - nothing is working';
  return `The session server on ${hostLabel} will ${what} ${wait}${left}${still}`;
}
