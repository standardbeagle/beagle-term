/**
 * What an `/acp` chat knows about its agent beyond the shared transcript — the open permission
 * prompt, the agent's plan, the agent's own settings — kept on the chat's SESSION (`AiChatSession.providerState`) rather than in the
 * component.
 *
 * A desktop switch unmounts the chat while its agent runs on, and everything held in the
 * component went with it: the remount lost the agent's settings, and dropped a permission prompt the agent was still blocked on — the card gone
 * and the ring back to "working" (`providerNeedsInput` is written from this prompt). The messages
 * already lived on the session; this is the rest of what a remount must find where it left it.
 * (`.claude/rules/no-dom-state`: what must survive a desktop switch belongs in a store.)
 */
import { createOpenAsks } from './open-asks.svelte';
import type { AcpPermissionLevel } from '$lib/stores/acp-permission.svelte';
import { createAcpCallResults } from './acp-call-results.svelte';
import { createAcpPlan } from './acp-plan.svelte';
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
/** A change as ACP tells it (a tool call's `diff` content). `before`: null for a new file. */
export interface AcpFileChange { path: string; before: string | null; after: string; }
export interface AcpPermissionPrompt {
  requestId: string;
  /** The call it is about, as the turn's fold names it. */
  callId?: string;
  title: string;
  options: AcpPermissionOption[];
  /** The changes to files the agent sent with its question; empty when it wants to change one and did not say how. */
  changes?: AcpFileChange[];
  /**
   * Set when this is the agent ASKING something (ACP `elicitation/create`) rather than asking
   * permission: answered with a form or a link, on the same path (AcpQuestionCard).
   */
  elicitation?: AcpElicitation;
  /** Set when an answer to this prompt was not delivered: shown on the card, with Dismiss. */
  failure?: string;
  /** What the user had filled in then, so that it is still there (this page's memory only). */
  draft?: Record<string, unknown>;
  /**
   * What BeagleTerm read in the request: whether a standing answer can be made from it, and for what exactly (`subject`).
   * `reason`: at "BeagleTerm reviews", why this is asked.
   */
  review?: { reason: string | null; risky: boolean; canRemember: boolean; subject: string | null };
}

export function createAcpChatState() {
  const asks = createOpenAsks<AcpPermissionPrompt>();
  let permission = $state<AcpPermissionLevel | null>(null);
  let lastAllowed = $state<{ requestId: string; reason: string; subject: string | null } | null>(null);
  let skipsQuestions = $state<string | null>(null);
  let configOptions = $state<AcpConfigOption[]>([]);
  let reasoningContent = $state('');
  const queueState = createChatQueueState();
  let signedOut = $state<AcpSignIn | null>(null);

  return {
    /** The list `/acp --resume` asks for was opened: once, also over a desktop switch. */
    resumeAsked: false,
    /** The agent's plan, commands and modes, from the raw acp:update stream (its tool calls are the daemon's fold). */
    activity: createAcpActivity(),
    /** The agent's terminals (ACP client terminals), by id, as the daemon reports them. */
    terminals: createAcpTerminals(),
    /** What its calls printed and changed, by the call's id. */
    results: createAcpCallResults(),
    /** The plan it waits for a word on. */
    plan: createAcpPlan(),
    /**
     * The prompt on screen, or null. Set, a new one waits behind what was asked before it (open-asks.svelte.ts), and one
     * that is open is changed; null drops every one there is, and settleAsk only the one that was answered.
     */
    get pendingPermission(): AcpPermissionPrompt | null { return asks.shown; },
    set pendingPermission(v: AcpPermissionPrompt | null) { if (v) asks.add(v); else asks.clear(); },
    settleAsk: asks.settle,
    /** How many wait for an answer, the one on screen counted. */
    get openAsks(): number { return asks.ids.length; },
    /**
     * The chat's permission level as the host last reported it (`acp:created`, `acp:attached`, `acp:permissionLevel`);
     * null until bound, or for a host that reports none.
     */
    get permission() { return permission; },
    /** The latest request BeagleTerm's review allowed, live: where "always ask" is offered. */
    get lastAllowed() { return lastAllowed; },
    set lastAllowed(v) { lastAllowed = v; },
    /** The agent's own mode, by name, when the host says it skips questions the level promises. */
    get skipsQuestions() { return skipsQuestions; },
    set skipsQuestions(v) { skipsQuestions = v; },
    set permission(v) { permission = v; },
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
    /** The prompts answered, until the turn moves on. Plain: handlers only. */
    answeredPermissions: [] as AcpPermissionPrompt[],
    /** The questions asked and not answered yet, by request: what an answer in the record is an answer to. Plain: handlers only. */
    questions: new Map<string, AcpElicitation>(),
    /** The permission requests seen in a replay and not settled in it, the oldest first. Plain: handlers only. */
    replayedPermissions: [] as Omit<AcpPermissionPrompt, 'failure'>[]
  };
}

export type AcpChatState = ReturnType<typeof createAcpChatState>;

/** The ACP state kept on `session`, created on first use; a fresh `open()` starts a fresh one. */
export function acpChatStateOf(session: Pick<AiChatSession, 'providerState'>): AcpChatState {
  return (session.providerState ??= createAcpChatState()) as AcpChatState;
}
