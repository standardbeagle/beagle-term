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

export type ToolStatus = 'pending' | 'in_progress' | 'completed' | 'failed';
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

  /**
   * When the agent last said ANYTHING, of any kind.
   *
   * Per-call quiet time only covers a running tool call, and an agent can go silent between
   * tools — thinking, or stuck, with no tool in progress to attach a timer to. That is the case
   * that reads as a bare spinner, so the session needs its own last-heard-from clock.
   */
  let lastEventAt = $state<number>(Date.now());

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

    const now = Date.now();
    const existing = toolCalls.find((c) => c.id === id);

    if (!existing) {
      // A tool_call_update can legitimately arrive for a call we never saw start (reconnect, or an
      // agent that only reports updates). Materialising it beats dropping the only news we have.
      toolCalls = [...toolCalls, {
        id,
        title: str(update.title) ?? str(update.kind) ?? 'tool',
        kind: (str(update.kind) as ToolKind) ?? 'other',
        status: (str(update.status) as ToolStatus) ?? (isNew ? 'pending' : 'in_progress'),
        content: Array.isArray(update.content) ? (update.content as ToolCallContent[]) : [],
        locations: Array.isArray(update.locations) ? (update.locations as ToolCall['locations']) : [],
        rawInput: update.rawInput,
        startedAt: now,
        updatedAt: now
      }];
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
        ? [...existing.content, ...(update.content as ToolCallContent[])]
        : existing.content,
      locations: Array.isArray(update.locations)
        ? (update.locations as ToolCall['locations'])
        : existing.locations,
      rawInput: update.rawInput ?? existing.rawInput,
      updatedAt: now,
      endedAt: status === 'completed' || status === 'failed' ? now : existing.endedAt
    };
    toolCalls = toolCalls.map((c) => (c.id === id ? merged : c));
  }

  /** Applies one raw session/update. Unknown kinds are ignored, not an error. */
  function apply(kind: string, update: Record<string, unknown>) {
    lastEventAt = Date.now();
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
    modes = [];
    currentModeId = null;
    lastEventAt = Date.now();
  }

  /** Anything at all from the agent — deltas and reasoning included, not just session updates. */
  function noteActivity() {
    lastEventAt = Date.now();
  }

  return {
    get toolCalls() { return toolCalls; },
    get plan() { return plan; },
    get planDone() { return plan.filter((e) => e.status === 'completed').length; },
    get commands() { return commands; },
    get modes() { return modes; },
    get currentModeId() { return currentModeId; },
    get activeCall() { return computeActiveCall(); },
    get lastEventAt() { return lastEventAt; },
    noteActivity,
    apply,
    setModes,
    reset
  };
}

export type AcpActivity = ReturnType<typeof createAcpActivity>;
