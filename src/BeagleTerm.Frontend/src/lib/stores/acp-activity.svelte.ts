/**
 * What an ACP agent says about itself and its plan, from the raw `acp:update` stream: the plan, its
 * slash commands and modes, and when it last said anything.
 *
 * NOT its tool calls. A turn's calls are reduced by the session daemon into the turn's work fold
 * (`acp:turnFold`, chat-turn-fold.ts, design §4.6) — this store used to reduce them here as well,
 * which no other client (the phone, bctl) could share.
 *
 * A `plan` update REPLACES the plan wholesale. The agent re-sends every entry each time, so merging
 * plans instead of replacing them leaves completed work on screen forever.
 */

export interface PlanEntry {
  content: string;
  priority: 'high' | 'medium' | 'low';
  status: 'pending' | 'in_progress' | 'completed';
}

export interface AgentCommand {
  name: string;
  description?: string;
  input?: { hint?: string } | null;
}

export interface SessionMode {
  id: string;
  name: string;
  description?: string;
}

export function createAcpActivity() {
  let plan = $state<PlanEntry[]>([]);
  let commands = $state<AgentCommand[]>([]);
  let modes = $state<SessionMode[]>([]);
  let currentModeId = $state<string | null>(null);
  /** The conversation's title, as the agent names it (`session_info_update`); null until it does. */
  let title = $state<string | null>(null);

  /**
   * When the agent last said ANYTHING, of any kind — the input for "No output from the agent for
   * 2m", which covers the silence between tool calls that no running call can carry a clock for.
   */
  let lastEventAt = $state<number>(Date.now());

  /**
   * Whether the turn is blocked on the HUMAN — a permission prompt is on screen. Silence is only
   * evidence of a problem when the agent owes output; time spent deciding is the user's.
   */
  let awaitingUser = $state<boolean>(false);

  function str(v: unknown): string | undefined {
    return typeof v === 'string' ? v : undefined;
  }

  /** Applies one raw session/update. Unknown kinds (tool calls among them) are ignored here. */
  function apply(kind: string, update: Record<string, unknown>) {
    lastEventAt = Date.now();
    // The agent spoke, so it is demonstrably not blocked on us any more.
    awaitingUser = false;
    switch (kind) {
      case 'plan':
        // Wholesale replacement — the protocol requires it.
        plan = Array.isArray(update.entries) ? (update.entries as PlanEntry[]) : [];
        break;
      case 'available_commands_update':
        commands = Array.isArray(update.availableCommands)
          ? (update.availableCommands as AgentCommand[])
          : [];
        break;
      case 'current_mode_update':
        currentModeId = str(update.currentModeId) ?? str(update.modeId) ?? currentModeId;
        break;
      case 'session_info_update':
        // Sparse: an absent title leaves it; an explicit null clears it.
        if ('title' in update) title = str(update.title) ?? null;
        break;
    }
  }

  /** Modes are advertised once, in the session/new result. */
  function setModes(available: SessionMode[], current: string | null) {
    modes = available;
    currentModeId = current;
  }

  function reset() {
    plan = [];
    commands = [];
    title = null;
    modes = [];
    currentModeId = null;
    lastEventAt = Date.now();
    awaitingUser = false;
  }

  /** Anything at all from the agent — deltas and reasoning included, not just session updates. */
  function noteActivity() {
    lastEventAt = Date.now();
    awaitingUser = false;
  }

  /** A permission prompt went up: the agent is blocked on the user, so the silence clock stops. */
  function noteAwaitingUser() {
    awaitingUser = true;
  }

  /**
   * The user answered (or cancelled). The agent is unblocked, so the clock restarts FROM NOW —
   * otherwise answering a prompt left up for five minutes would accuse the agent of that silence.
   */
  function noteUserResponded() {
    awaitingUser = false;
    lastEventAt = Date.now();
  }

  return {
    get plan() { return plan; },
    get planDone() { return plan.filter((e) => e.status === 'completed').length; },
    get commands() { return commands; },
    get modes() { return modes; },
    get currentModeId() { return currentModeId; },
    get title() { return title; },
    get lastEventAt() { return lastEventAt; },
    get awaitingUser() { return awaitingUser; },
    noteActivity,
    noteAwaitingUser,
    noteUserResponded,
    apply,
    setModes,
    reset
  };
}

export type AcpActivity = ReturnType<typeof createAcpActivity>;
