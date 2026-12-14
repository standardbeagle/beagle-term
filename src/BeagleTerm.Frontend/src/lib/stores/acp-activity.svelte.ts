/**
 * Live view of what an ACP agent is doing, built from the raw `acp:update` stream.
 *
 * The backend forwards every `session/update` verbatim; this turns that stream into the three
 * things a user needs to see at once — the plan, the tool calls, and which one is running now.
 *
 * Two protocol rules drive the shape:
 *
 *  - Tool call updates are SPARSE and keyed by `toolCallId`. Only changed fields are sent, so they
 *    must be merged into the existing entry. Appending each update as a new row is the classic ACP
 *    client bug: one file edit renders as five.
 *  - A `plan` update REPLACES the plan wholesale. The agent re-sends every entry each time, so
 *    merging plans instead of replacing them leaves completed work on screen forever.
 */

/**
 * The protocol's four, plus `interrupted` — ours, never the agent's: a call still open when its
 * turn ended (idle, a local Stop, the agent exiting). It is over, so its clock stops; it did not
 * report an outcome, so it is neither completed nor failed.
 */
export type ToolStatus = 'pending' | 'in_progress' | 'completed' | 'failed' | 'interrupted';
export type ToolKind =
  | 'read' | 'edit' | 'delete' | 'move' | 'search' | 'execute' | 'think' | 'fetch' | 'other';

export interface ToolCallContent {
  type?: string;                 // 'content' | 'diff' | 'terminal'
  text?: string;
  path?: string;
  oldText?: string;
  newText?: string;
  terminalId?: string;
  content?: { type?: string; text?: string };
  /** Set only on the marker {@link capToolCallContent} puts where trimmed output was: how much. */
  trimmed?: number;
}

/**
 * Ceilings for a chat that lives for days. A call's content ACCUMULATES (a long-running subagent
 * reports its output piecemeal), and every call of the chat was kept: the list grew by every tool
 * the agent ever ran, and each update was a scan and a copy of all of it. Kept: the newest output
 * of each call behind a marker, and the newest calls — a running one is never evicted. A batch
 * whose calls have gone renders nothing, the same as one the transcript itself has trimmed.
 */
export const MAX_TOOL_CALL_CONTENT = 200;
export const MAX_TOOL_CALLS = 500;

/** Keeps the newest {@link MAX_TOOL_CALL_CONTENT} items, behind one marker counting the rest. */
export function capToolCallContent(content: ToolCallContent[], cap = MAX_TOOL_CALL_CONTENT): ToolCallContent[] {
  const marker = content[0]?.trimmed !== undefined ? content[0] : undefined;
  const body = marker ? content.slice(1) : content;
  if (body.length <= cap) return content;
  const trimmed = (marker?.trimmed ?? 0) + body.length - cap;
  return [
    { type: 'content', text: `… ${trimmed} earlier update${trimmed === 1 ? '' : 's'} trimmed`, trimmed },
    ...body.slice(body.length - cap)
  ];
}

/** Drops the oldest ENDED calls beyond {@link MAX_TOOL_CALLS}; pending/running ones always stay. */
export function retireToolCalls(calls: ToolCall[], cap = MAX_TOOL_CALLS): ToolCall[] {
  let overflow = calls.length - cap;
  if (overflow <= 0) return calls;
  return calls.filter((c) => {
    if (overflow > 0 && c.status !== 'pending' && c.status !== 'in_progress') {
      overflow--;
      return false;
    }
    return true;
  });
}

export interface ToolCall {
  id: string;
  title: string;
  kind: ToolKind;
  status: ToolStatus;
  content: ToolCallContent[];
  locations: { path?: string; line?: number }[];
  rawInput?: unknown;
  startedAt: number;
  /** Last time ANY update touched this call — the input for "no output for 2m". */
  updatedAt: number;
  /**
   * Which run of tools this call belongs to. A batch opens at the first tool call and closes
   * when the agent next produces text, so batches interleave with the transcript the way the
   * turn actually unfolded: text, tools, text, tools.
   */
  batchId: string;
  endedAt?: number;
}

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

/** Icon per tool kind. Kind is protocol-defined, so this covers the closed set plus a fallback. */
export const KIND_ICON: Record<string, string> = {
  read: '\u{1F4C4}',
  edit: '\u{270E}',
  delete: '\u{1F5D1}',
  move: '\u{27A1}',
  search: '\u{1F50D}',
  execute: '$',
  think: '\u{1F4AD}',
  fetch: '\u{2193}',
  other: '\u{2699}'
};

export function createAcpActivity() {
  let toolCalls = $state<ToolCall[]>([]);
  let plan = $state<PlanEntry[]>([]);
  let commands = $state<AgentCommand[]>([]);
  let modes = $state<SessionMode[]>([]);
  let currentModeId = $state<string | null>(null);
  /** The conversation's title, as the agent names it (`session_info_update`); null until it does. */
  let title = $state<string | null>(null);

  /**
   * When the agent last said ANYTHING, of any kind.
   *
   * Per-call quiet time only covers a running tool call, and an agent can go silent between
   * tools — thinking, or stuck, with no tool in progress to attach a timer to. That is the case
   * that reads as a bare spinner, so the session needs its own last-heard-from clock.
   */
  let lastEventAt = $state<number>(Date.now());

  /**
   * Whether the turn is blocked on the HUMAN — a permission prompt is on screen and the agent
   * cannot proceed until it is answered.
   *
   * Silence is only evidence of a problem when the agent owes output. Time spent reading a
   * permission request, thinking about it, and typing an answer is the user's time, and charging
   * it to the agent produced the exact claim this component exists to avoid: "No output from the
   * agent for 4m" while the agent was sitting on a question the user had not answered yet.
   *
   * The same reasoning as deadlines-on-silence elsewhere in the app: slow is not dead, and
   * blocked-on-someone-else is not silent at all.
   */
  let awaitingUser = $state<boolean>(false);

  /**
   * The batch currently accepting tool calls, or null when the next one should start a new batch.
   *
   * Ordering here is APPROXIMATE by nature and deliberately so: an agent runs tools concurrently,
   * a backgrounded command finishes whenever it finishes, and a read issued early can shape text
   * written much later. Pinning each call to an exact position in the prose would be inventing a
   * causality the protocol does not report. Grouping by "which run of tools happened between
   * these two pieces of text" is the honest granularity — a general timeline, not a claim.
   */
  let currentBatchId = $state<string | null>(null);

  function newBatchId(): string {
    return typeof crypto !== 'undefined' && crypto.randomUUID
      ? crypto.randomUUID()
      : 'batch-' + (batchCounter++);
  }
  let batchCounter = 0;

  /**
   * The call the agent is working on right now — what a status line should name.
   *
   * Computed in the getter rather than with $derived: this store is also constructed outside a
   * component (tests, and any non-component caller), where $derived has no reactive root to track
   * in and silently returns its initial value. Reading $state inside a getter is reactive for
   * component callers and correct for everyone else.
   */
  function computeActiveCall(): ToolCall | null {
    return toolCalls.find((c) => c.status === 'in_progress')
      ?? toolCalls.find((c) => c.status === 'pending')
      ?? null;
  }

  function str(v: unknown): string | undefined {
    return typeof v === 'string' ? v : undefined;
  }

  function upsertToolCall(update: Record<string, unknown>, isNew: boolean) {
    const id = str(update.toolCallId);
    if (!id) return;

    // A tool call with no open batch starts one. The caller notices the new id and places a
    // marker in the transcript at the point the run began.
    if (currentBatchId === null) currentBatchId = newBatchId();

    const now = Date.now();
    const existing = toolCalls.find((c) => c.id === id);

    if (!existing) {
      // A tool_call_update can legitimately arrive for a call we never saw start (reconnect, or an
      // agent that only reports updates). Materialising it beats dropping the only news we have.
      toolCalls = retireToolCalls([...toolCalls, {
        id,
        title: str(update.title) ?? str(update.kind) ?? 'tool',
        kind: (str(update.kind) as ToolKind) ?? 'other',
        status: (str(update.status) as ToolStatus) ?? (isNew ? 'pending' : 'in_progress'),
        content: Array.isArray(update.content) ? capToolCallContent(update.content as ToolCallContent[]) : [],
        locations: Array.isArray(update.locations) ? (update.locations as ToolCall['locations']) : [],
        rawInput: update.rawInput,
        startedAt: now,
        updatedAt: now,
        batchId: currentBatchId
      }]);
      return;
    }

    // Merge: absent fields mean "unchanged", not "cleared".
    const status = (str(update.status) as ToolStatus) ?? existing.status;
    const merged: ToolCall = {
      ...existing,
      title: str(update.title) ?? existing.title,
      kind: (str(update.kind) as ToolKind) ?? existing.kind,
      status,
      // Content accumulates: successive updates carry the newly produced output, which is what
      // makes a long-running subagent legible while it runs.
      content: Array.isArray(update.content)
        ? capToolCallContent([...existing.content, ...(update.content as ToolCallContent[])])
        : existing.content,
      locations: Array.isArray(update.locations)
        ? (update.locations as ToolCall['locations'])
        : existing.locations,
      rawInput: update.rawInput ?? existing.rawInput,
      updatedAt: now,
      endedAt: status === 'completed' || status === 'failed' ? now
        // Running again after we marked it interrupted: its clock runs again too.
        : status === 'in_progress' || status === 'pending' ? undefined
        : existing.endedAt
    };
    toolCalls = toolCalls.map((c) => (c.id === id ? merged : c));
  }

  /** Applies one raw session/update. Unknown kinds are ignored, not an error. */
  function apply(kind: string, update: Record<string, unknown>) {
    lastEventAt = Date.now();
    // The agent spoke, so it is demonstrably not blocked on us any more. Clearing here as well
    // as on the answer keeps the flag self-healing: a permission response that is lost, an
    // aborted turn, or an agent that proceeds without waiting cannot strand the clock.
    awaitingUser = false;
    switch (kind) {
      case 'tool_call':
        upsertToolCall(update, true);
        break;
      case 'tool_call_update':
        upsertToolCall(update, false);
        break;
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
        currentModeId = str(update.modeId) ?? currentModeId;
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
    toolCalls = [];
    plan = [];
    commands = [];
    title = null;
    modes = [];
    currentModeId = null;
    lastEventAt = Date.now();
    awaitingUser = false;
    currentBatchId = null;
  }

  /** Anything at all from the agent — deltas and reasoning included, not just session updates. */
  function noteActivity() {
    lastEventAt = Date.now();
    awaitingUser = false;
    // The agent is writing again, so the run of tools before this text is finished. The next
    // tool call belongs after this passage, not with the ones that preceded it.
    currentBatchId = null;
  }

  /** A permission prompt went up: the agent is blocked on the user, so the silence clock stops. */
  function noteAwaitingUser() {
    awaitingUser = true;
  }

  /**
   * The user answered (or cancelled). The agent is unblocked, so the clock restarts FROM NOW.
   *
   * Restarting matters as much as stopping. Without it, answering a prompt you had left up for
   * five minutes would immediately accuse the agent of five minutes of silence — the stopwatch
   * would simply reveal the wait it had been accumulating all along. In-progress tool calls get
   * the same treatment for the same reason: their per-row quiet time is measured from when the
   * agent could actually work again, not from before the question was asked.
   */
  function noteUserResponded() {
    awaitingUser = false;
    const now = Date.now();
    lastEventAt = now;
    toolCalls = toolCalls.map((c) => (c.status === 'in_progress' ? { ...c, updatedAt: now } : c));
  }

  /**
   * The turn is over — the agent went idle, the user's Stop was settled, or the agent exited. A
   * call it left `pending`/`in_progress` will never report again, and left open it kept its
   * elapsed clock (and the component's 1s tick) running forever. A later update for the same id
   * still merges over this, so an agent that does finish the call afterwards is believed.
   */
  function noteTurnEnded() {
    if (!toolCalls.some((c) => c.status === 'in_progress' || c.status === 'pending')) return;
    const now = Date.now();
    toolCalls = toolCalls.map((c) => (c.status === 'in_progress' || c.status === 'pending'
      ? { ...c, status: 'interrupted' as const, endedAt: now, updatedAt: now }
      : c));
  }

  return {
    get toolCalls() { return toolCalls; },
    get plan() { return plan; },
    get planDone() { return plan.filter((e) => e.status === 'completed').length; },
    get commands() { return commands; },
    get modes() { return modes; },
    get currentModeId() { return currentModeId; },
    get title() { return title; },
    get activeCall() { return computeActiveCall(); },
    get lastEventAt() { return lastEventAt; },
    get awaitingUser() { return awaitingUser; },
    get currentBatchId() { return currentBatchId; },
    /** The calls belonging to one batch, in the order they were first seen. */
    callsInBatch: (batchId: string) => toolCalls.filter((c) => c.batchId === batchId),
    noteActivity,
    noteAwaitingUser,
    noteUserResponded,
    noteTurnEnded,
    apply,
    setModes,
    reset
  };
}

export type AcpActivity = ReturnType<typeof createAcpActivity>;
