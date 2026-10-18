/**
 * What a Copilot chat must find again after a desktop switch unmounted it: the tool calls its
 * agent is still blocked on. Kept on the chat's SESSION (`AiChatSession.providerState`), as
 * acp-chat-state keeps ACP's prompt — held in the component, the card vanished on remount while
 * the host went on waiting for an answer nobody could now give.
 */
import type { AiChatSession } from './ai-chat.svelte';

export interface CopilotPermissionPrompt {
  requestId: string;
  title: string;
  detail?: string | null;
  intention?: string | null;
  /** Set when an answer to this prompt was not delivered: shown on the card, with Dismiss. */
  failure?: string;
}

export function createCopilotChatState() {
  let pendingPermissions = $state<CopilotPermissionPrompt[]>([]);

  return {
    /**
     * Tool calls the agent is waiting on the user to decide, oldest first; the card shows the head.
     * The SDK can ask more than one at a time (parallel tool calls), and each answer names its own
     * request id, so a click can only ever decide the request it was shown for.
     */
    get pendingPermissions() { return pendingPermissions; },
    set pendingPermissions(v) { pendingPermissions = v; },
    /**
     * The prompt the user last answered, until the host confirms it. When the answer is reported
     * undelivered (a `copilot:error` carrying its `requestId`) this puts the card back. Plain.
     */
    answeredPermission: null as CopilotPermissionPrompt | null
  };
}

export type CopilotChatState = ReturnType<typeof createCopilotChatState>;

/** The Copilot state kept on `session`, created on first use; a fresh `open()` starts a fresh one. */
export function copilotChatStateOf(session: Pick<AiChatSession, 'providerState'>): CopilotChatState {
  return (session.providerState ??= createCopilotChatState()) as CopilotChatState;
}
