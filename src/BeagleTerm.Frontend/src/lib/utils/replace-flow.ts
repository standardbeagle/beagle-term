/**
 * Drain → Replace → Continue: replacing a host's session server once its terminals are idle, as one flow the window
 * shows in three phases.
 *
 * - **Drain** — the daemon waits for every terminal on the host to go idle. New terminals are HELD (they start on the
 *   new server); running ones continue normally, agents in them included. The user can still say Replace now.
 * - **Replace** — the old server stops and the new one starts.
 * - **Continue** — held terminals start on the new server, and terminals the replace stopped come back in their place.
 *
 * The flow and its held requests are the backend's (`ReplaceFlows`): they survive a page reload, which reads them whole
 * (`connection:replaceFlows`). This module is the pure half: the wire shapes and the words.
 */

import type { ReturnsBy } from './process-resume';

export type ReplaceFlowPhase = 'drain' | 'replace' | 'continue' | 'cancelled' | 'failed';

export interface ReplaceFlow {
  connectionKey: string;
  planId: string | null;
  phase: ReplaceFlowPhase;
  working: number;
  needsInput: number;
  /** Requests held for the update on this host. */
  held: number;
  /** The daemon is too old to drain itself: the backend holds new work on its behalf. */
  legacy: boolean;
  startedAt: number;
  phaseAt: number;
  detail: string | null;
}

/** One request held for a drain — a terminal waiting to start. */
export interface HeldWork {
  heldId: string;
  connectionKey: string;
  planId: string | null;
  method: string;
  correlationId: string | null;
  sessionManagerId: string | null;
  program: string | null;
  cwd: string | null;
  since: number;
  phase: ReplaceFlowPhase;
  working: number;
  needsInput: number;
}

const PHASES: readonly ReplaceFlowPhase[] = ['drain', 'replace', 'continue', 'cancelled', 'failed'];

function count(v: unknown): number {
  return typeof v === 'number' && Number.isFinite(v) && v >= 0 ? Math.floor(v) : 0;
}

function str(v: unknown): string | null {
  return typeof v === 'string' && v.length > 0 ? v : null;
}

export function parseReplaceFlow(raw: unknown): ReplaceFlow | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const key = str(r.connectionKey);
  const phase = PHASES.find((p) => p === r.phase);
  if (!key || !phase) return null;
  return {
    connectionKey: key,
    planId: str(r.planId),
    phase,
    working: count(r.working),
    needsInput: count(r.needsInput),
    held: count(r.held),
    legacy: r.legacy === true,
    startedAt: count(r.startedAt),
    phaseAt: count(r.phaseAt),
    detail: str(r.detail)
  };
}

export function parseHeldWork(raw: unknown): HeldWork | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const heldId = str(r.heldId);
  const key = str(r.connectionKey);
  if (!heldId || !key) return null;
  return {
    heldId,
    connectionKey: key,
    planId: str(r.planId),
    method: str(r.method) ?? 'process.spawn',
    correlationId: str(r.correlationId),
    sessionManagerId: str(r.sessionManagerId),
    program: str(r.program),
    cwd: str(r.cwd),
    since: count(r.since),
    phase: PHASES.find((p) => p === r.phase) ?? 'drain',
    working: count(r.working),
    needsInput: count(r.needsInput)
  };
}

const plural = (n: number, one: string, many = `${one}s`) => `${n} ${n === 1 ? one : many}`;

/** "2 working terminals finish" / "1 terminal finishes" — what the drain is waiting for. */
export function waitingFor(working: number, needsInput: number): string {
  const busy = working + needsInput;
  if (busy <= 0) return 'its terminals are idle';
  return busy === 1 ? '1 working terminal finishes' : `${busy} working terminals finish`;
}

/**
 * The held tile's words: "Waiting for the server update on hub — starts when 2 working terminals finish". After the
 * replace starts: "Server update on hub — starts on the new server in a moment".
 */
export function heldText(h: Pick<HeldWork, 'working' | 'needsInput'>, hostLabel: string, phase: ReplaceFlowPhase = 'drain'): string {
  if (phase === 'replace') return `Server update on ${hostLabel} — starts on the new server in a moment`;
  if (phase === 'continue') return `Starting on the new server on ${hostLabel}`;
  if (phase === 'cancelled' || phase === 'failed') return `Starting on ${hostLabel}`;
  return `Waiting for the server update on ${hostLabel} — starts when ${waitingFor(h.working, h.needsInput)}`;
}

/** The note on a terminal that waited for the server update and was started, for the first time, once it was done. */
export const HELD_STARTED_NOTE = 'Started after the server update';

/**
 * The note on a terminal in the place of one the server's restart ended: only a conversation goes on where it was. A
 * shell, or a command its starter asked to have run again, is a new process.
 */
export const CAME_BACK_NOTE: Record<ReturnsBy, string> = {
  conversation: 'Conversation continued after the server restarted',
  restart: 'Started again from the beginning after the server restarted'
};

/** The one-line rule the drain follows, said wherever it shows. */
export const DRAIN_RULE = 'New terminals wait; running ones continue.';

/** The phase's name, as a label: Drain / Replace / Continue. */
export function phaseLabel(phase: ReplaceFlowPhase): string {
  switch (phase) {
    case 'drain': return 'Drain';
    case 'replace': return 'Replace';
    case 'continue': return 'Continue';
    case 'cancelled': return 'Kept older server';
    case 'failed': return 'Replace failed';
  }
}

/** The host row's phrase: "draining: 3 held, 2 working" / "replacing server" / "continued on the new server". */
export function hostFlowPhrase(f: Pick<ReplaceFlow, 'phase' | 'held' | 'working' | 'needsInput'>): string | null {
  switch (f.phase) {
    case 'drain': {
      const parts = [`${f.held} held`, `${f.working} working`];
      if (f.needsInput) parts.push(`${f.needsInput} waiting for you`);
      return `draining: ${parts.join(', ')}`;
    }
    case 'replace': return 'replacing server';
    case 'continue': return 'continued on the new server';
    default: return null;
  }
}

/** The Inbox row of a flow: its title (phase first) and phrases. Null for an ended flow that has nothing to say. */
export function inboxFlowWords(
  f: Pick<ReplaceFlow, 'phase' | 'held' | 'working' | 'needsInput'>,
  hostLabel: string
): { title: string; phrases: string[] } | null {
  switch (f.phase) {
    case 'drain': {
      const busy = [
        f.working ? `${f.working} working` : null,
        f.needsInput ? `${f.needsInput} waiting for you` : null
      ].filter((x): x is string => !!x);
      const phrases = [busy.length ? 'waiting on ' + busy.join(', ') : 'waiting for its terminals'];
      if (f.held) phrases.push(`${plural(f.held, 'terminal')} held`);
      phrases.push(DRAIN_RULE.toLowerCase().replace(/\.$/, ''));
      return { title: `Drain: ${hostLabel} replaces its server when idle`, phrases };
    }
    case 'replace':
      return { title: `Replace: ${hostLabel} is switching to the new server`, phrases: f.held ? [`${plural(f.held, 'terminal')} held`] : [] };
    case 'continue':
      return { title: `Continue: ${hostLabel} is on the new server`, phrases: ['terminals that waited start there'] };
    default:
      return null;
  }
}
