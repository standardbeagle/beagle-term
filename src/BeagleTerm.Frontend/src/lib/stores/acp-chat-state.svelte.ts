/**
 * What an `/acp` chat knows about its agent beyond the shared transcript — the open permission
 * prompt, the tool calls and plan the transcript's tool markers render from, the agent's own
 * settings — kept on the chat's SESSION (`AiChatSession.providerState`) rather than in the
 * component.
 *
 * A desktop switch unmounts the chat while its agent runs on, and everything held in the
 * component went with it: the remount showed tool markers with nothing behind them, lost the
 * agent's settings, and dropped a permission prompt the agent was still blocked on — the card gone
 * and the ring back to "working" (`providerNeedsInput` is written from this prompt). The messages
 * already lived on the session; this is the rest of what a remount must find where it left it.
 * (`.claude/rules/no-dom-state`: what must survive a desktop switch belongs in a store.)
 */
import { createAcpActivity } from './acp-activity.svelte';
import { createChatQueueState } from './chat-queue-state.svelte';
import { createAcpTerminals } from './acp-terminals.svelte';
import type { AiChatSession } from './ai-chat.svelte';
import type { AcpSignIn } from '$lib/utils/acp-sign-in';
import type { AcpElicitation } from '$lib/utils/acp-elicitation';

export interface AcpConfigChoice {
  value: string;
  name?: string;
  description?: string;
  /** The agent's name for the group this value is in, when it grouped its values. */
  group?: string;
}
export interface AcpConfigOption {
  id: string;
  name?: string;
  description?: string;
  category?: string;
  /** `select`, or `boolean` with `currentValue` `"true"` / `"false"`. */
  type?: string;
  currentValue?: string;
  options?: AcpConfigChoice[];
}

/**
 * A select's values in the agent's order, split into runs by group (an ungrouped run has no name),
 * so a `<select>` can render the agent's groups as `<optgroup>`s.
 */
export function groupedChoices(choices: AcpConfigChoice[]): { name?: string; choices: AcpConfigChoice[] }[] {
  const runs: { name?: string; choices: AcpConfigChoice[] }[] = [];
  for (const choice of choices) {
    const last = runs[runs.length - 1];
    if (last && last.name === choice.group) last.choices.push(choice);
    else runs.push({ name: choice.group, choices: [choice] });
  }
  return runs;
}

export interface AcpPermissionOption { optionId: string; name?: string; kind?: string; }
export interface AcpPermissionPrompt {
  requestId: string;
  title: string;
  options: AcpPermissionOption[];
  /**
   * Set when this is the agent ASKING something (ACP `elicitation/create`) rather than asking
   * permission: answered with a form or a link, on the same path (AcpQuestionCard).
   */
  elicitation?: AcpElicitation;
  /** Set when an answer to this prompt was not delivered: shown on the card, with Dismiss. */
  failure?: string;
}

/**
 * Batch ids remembered as already marked. One is added per run of tools for the chat's whole life;
 * only the CURRENT batch is ever looked up again (a batch closes for good when the agent writes),
 * so the oldest can go.
 */
export const MAX_PLACED_BATCHES = 256;

/** A Set that forgets its oldest entries beyond `cap`. */
export class RecentSet<T> extends Set<T> {
  private readonly cap: number;

  constructor(cap: number) {
    super();
    this.cap = cap;
  }

  override add(value: T): this {
    super.add(value);
    if (this.size > this.cap) {
      const oldest = this.values().next();
      if (!oldest.done) this.delete(oldest.value);
    }
    return this;
  }
}

export function createAcpChatState() {
  let pendingPermission = $state<AcpPermissionPrompt | null>(null);
  let configOptions = $state<AcpConfigOption[]>([]);
  let reasoningContent = $state('');
  const queueState = createChatQueueState();
  let signedOut = $state<AcpSignIn | null>(null);

  return {
    /** Live view of the agent's work, built from the raw acp:update stream. */
    activity: createAcpActivity(),
    /** The agent's terminals (ACP client terminals), by id, as the daemon reports them. */
    terminals: createAcpTerminals(),
    /** Tool batches already given a marker in the transcript. */
    placedBatches: new RecentSet<string>(MAX_PLACED_BATCHES) as Set<string>,
    /** The prompt on screen, or null. */
    get pendingPermission() { return pendingPermission; },
    set pendingPermission(v) { pendingPermission = v; },
    /** Settings the agent reports about itself (opencode: model / mode / effort). */
    get configOptions() { return configOptions; },
    set configOptions(v) { configOptions = v; },
    get reasoningContent() { return reasoningContent; },
    set reasoningContent(v) { reasoningContent = v; },
    /** The daemon's prompt queue for this chat (design §6.1): the store both chat adapters share. */
    queueState,
    /** The daemon's prompt queue for this chat, as last sent (design §6.1). */
    get queue() { return queueState.queue; },
    set queue(v) { queueState.queue = v; },
    /** The last queue op the daemon refused, until the next op. */
    get queueError() { return queueState.queueError; },
    set queueError(v) { queueState.queueError = v; },
    /** The host keeps a prompt queue for this chat (`queues` on acp:created, `queue` on acp:attached). */
    get queueSupported() { return queueState.queueSupported; },
    set queueSupported(v) { queueState.queueSupported = v; },
    /** The daemon said the agent is signed out (D9, `acp:signedOut`): the card on screen, or null. */
    get signedOut() { return signedOut; },
    set signedOut(v) { signedOut = v; },
    /** The prompt last answered, until the turn moves on. Plain: handlers only. */
    answeredPermission: null as AcpPermissionPrompt | null,
    /** The last permission request seen in a replay. Plain: handlers only. */
    lastReplayedPermission: null as Omit<AcpPermissionPrompt, 'failure'> | null
  };
}

export type AcpChatState = ReturnType<typeof createAcpChatState>;

/** The ACP state kept on `session`, created on first use; a fresh `open()` starts a fresh one. */
export function acpChatStateOf(session: Pick<AiChatSession, 'providerState'>): AcpChatState {
  return (session.providerState ??= createAcpChatState()) as AcpChatState;
}
