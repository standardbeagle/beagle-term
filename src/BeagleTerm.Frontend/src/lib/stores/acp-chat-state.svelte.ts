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
import { createAcpActivity } from './acp-activity.svelte';
import { EMPTY_QUEUE, type ChatQueueState } from './chat-queue';
import type { AiChatSession } from './ai-chat.svelte';

export interface AcpConfigChoice { value: string; name?: string }
export interface AcpConfigOption {
  id: string;
  name?: string;
  category?: string;
  type?: string;
  currentValue?: string;
  options?: AcpConfigChoice[];
}

export interface AcpPermissionOption { optionId: string; name?: string; kind?: string; }
export interface AcpPermissionPrompt {
  requestId: string;
  title: string;
  options: AcpPermissionOption[];
  /** Set when an answer to this prompt was not delivered: shown on the card, with Dismiss. */
  failure?: string;
}

export function createAcpChatState() {
  let pendingPermission = $state<AcpPermissionPrompt | null>(null);
  let configOptions = $state<AcpConfigOption[]>([]);
  let reasoningContent = $state('');
  let queue = $state<ChatQueueState>(EMPTY_QUEUE);
  let queueError = $state<string | null>(null);
  let queueSupported = $state(false);

  return {
    /** The agent's plan, commands and modes, from the raw acp:update stream (its tool calls are the daemon's fold). */
    activity: createAcpActivity(),
    /** The prompt on screen, or null. */
    get pendingPermission() { return pendingPermission; },
    set pendingPermission(v) { pendingPermission = v; },
    /** Settings the agent reports about itself (opencode: model / mode / effort). */
    get configOptions() { return configOptions; },
    set configOptions(v) { configOptions = v; },
    get reasoningContent() { return reasoningContent; },
    set reasoningContent(v) { reasoningContent = v; },
    /** The daemon's prompt queue for this chat, as last sent (design §6.1). */
    get queue() { return queue; },
    set queue(v) { queue = v; },
    /** The last queue op the daemon refused, until the next op. */
    get queueError() { return queueError; },
    set queueError(v) { queueError = v; },
    /** The host keeps a prompt queue for this chat (`queues` on acp:created, `queue` on acp:attached). */
    get queueSupported() { return queueSupported; },
    set queueSupported(v) { queueSupported = v; },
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
