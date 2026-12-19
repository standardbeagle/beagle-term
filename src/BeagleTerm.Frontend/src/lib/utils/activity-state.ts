/**
 * The app's shared vocabulary for "what is this thing doing right now", and the one place that
 * decides it.
 *
 * Every long-running surface in the app answers the same five questions about itself — is it
 * connected, is it working, has it gone quiet, is it stuck waiting on me, is it idle — and before
 * this each one answered them differently: /acp, /claude and /copilot had three shells' worth of
 * ad-hoc status strings, and the git widget panels had their own stale/frozen notion again. The
 * states below are deliberately about the USER's decision ("do I need to do something?"), not
 * about protocol internals, which is why one set covers agents, widgets and transports alike.
 *
 * Pure and dependency-free on purpose: it is used by Svelte components, but it is testable
 * without a component tree, and any future widget can adopt it without adopting a chat.
 *
 * Pair with `StateRing.svelte` to render it and `attentionStore` to escalate it.
 */

export type ActivityState =
  /** Gone, or not up yet. Nothing will happen until it reconnects. */
  | 'disconnected'
  /** STOPPED, and cannot continue until the user acts. The one state that demands attention. */
  | 'needs-input'
  /** A request is in flight but nothing has been produced for a while. Slow, or wedged. */
  | 'stalled'
  /** A request is in flight and producing. */
  | 'working'
  /** Connected and idle — nothing is owed in either direction. */
  | 'ready';

export interface ActivityStateInput {
  connected: boolean;
  /** A request/turn is in flight. */
  busy: boolean;
  /** Blocked on the user: a permission prompt, a question, a confirmation. */
  blockedOnUser: boolean;
  /** When the thing last produced anything (epoch ms). Only consulted while busy. */
  lastActivityAt: number;
  /** Clock, passed in so callers control ticking and tests control time. */
  now: number;
}

/**
 * How long a busy-but-silent thing must be quiet before it is called stalled.
 *
 * Deadlines here are on SILENCE, not duration — the same rule the transport layer uses. A
 * request that is merely slow must never be presented as one that is dead, so this measures
 * time since the last output rather than time since the request began.
 */
export const STALL_AFTER_MS = 20_000;

/**
 * Resolve the state. Order is the priority order, and it matters:
 *
 *  - disconnected outranks everything: nothing else is meaningful about a dead connection.
 *  - blocked-on-user outranks busy, because a thing waiting on a human is not working even
 *    though a turn is technically still open. Reporting it as "working" is what let a permission
 *    prompt sit unanswered behind another tab while the UI showed a spinner.
 */
export function resolveActivityState(input: ActivityStateInput): ActivityState {
  if (!input.connected) return 'disconnected';
  if (input.blockedOnUser) return 'needs-input';
  if (!input.busy) return 'ready';
  return input.now - input.lastActivityAt > STALL_AFTER_MS ? 'stalled' : 'working';
}

/**
 * A working thing that has gone quiet, as the daemon decided it (`process:activity {quiet}`, ActivityQuiet.cs): when it
 * last showed a sign of life (output, or a hook of its agent's) and what was checked and found idle ("no tool or
 * subagent is running"). A window never decides this for a terminal from an output timestamp: the one it holds is as
 * of the last frame, frames are sent on change, and a hook-reported tool call or a busy build under the terminal is
 * silent by design. An agent chat, whose session lives in the page, is judged by `resolveActivityState` itself.
 */
export interface Quiet {
  since: number;
  why?: string;
}

/**
 * Short human labels — tooltips, aria-labels, status lines. One vocabulary everywhere (core-state UI, Decision 4):
 * `needs you` is the one phrase for blocked-on-the-user (never "needs input", "Waiting for you", "Action needed").
 */
export const ACTIVITY_STATE_LABEL: Record<ActivityState, string> = {
  disconnected: 'Disconnected',
  'needs-input': 'Needs you',
  stalled: 'Quiet',
  working: 'Working',
  ready: 'Idle'
};

/**
 * Whether a state means nothing more will happen until the user acts.
 *
 * `idleAwaitsUser` is the difference between a conversation and a view. An idle AGENT is waiting
 * for your next prompt — the turn ended and the ball is in your court — so idleness is worth
 * surfacing. An idle widget panel is just a panel showing data; nothing is waiting on anyone.
 * Baking either answer in would make this helper wrong for half its callers.
 */
export function demandsAttention(
  state: ActivityState,
  opts: { idleAwaitsUser?: boolean } = {}
): boolean {
  if (state === 'needs-input') return true;
  return state === 'ready' && opts.idleAwaitsUser === true;
}
