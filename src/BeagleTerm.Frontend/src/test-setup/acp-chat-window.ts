/**
 * An `/acp` chat for a window scenario (src/test-setup/statewalk): the real chat session, session link, prompts and stream, wired as
 * AcpChat.svelte wires them, without the component. The scenario plays the session daemon and the agent behind it. It holds no
 * states and no moves of a model: those are each scenario's own.
 */
import { acpChatStateOf, type AcpPermissionOption } from '$lib/stores/acp-chat-state.svelte';
import { createAcpPrompts, type AcpPrompts } from '$lib/stores/acp-prompts.svelte';
import { createAcpSessionLink, type AcpChatContext } from '$lib/stores/acp-session-link.svelte';
import { createAiChatSession } from '$lib/stores/ai-chat.svelte';
import { send } from '$lib/stores/messages';
import type { BackendMessage, ScenarioHost } from './statewalk/scenarios';

export function openAcpChat({ link }: ScenarioHost, command: string, init: Partial<AcpChatContext> = {}) {
  const session = createAiChatSession();
  session.open({ command });
  const kept = acpChatStateOf(session);
  const sessionId = crypto.randomUUID();
  /** What the window sent, in order. */
  const sent: BackendMessage[] = [];
  link.sent = (message) => { sent.push(message); };
  /** The daemon's count of the chat's turns (AgentTurnState): it goes out with every beginning and end. */
  const turns = { stateVersion: 0, turnOrdinal: 0, completedOrdinal: 0, uncertain: false, errorReported: false };

  const chat: AcpChatContext = { session, command, ...init };
  let mounted: { prompts: AcpPrompts; unmount: () => void } | null = null;

  const opened = {
    session,
    kept,
    sessionId,
    sent,
    /** The component is on screen. The first time, it asks the daemon for its agent. */
    mount() {
      const prompts = createAcpPrompts(chat);
      mounted = { prompts, unmount: createAcpSessionLink(chat, prompts).setup(session) };
    },
    /** The component is gone: another desktop is on screen, or, after `session.close()`, the user closed the chat. */
    unmount() {
      mounted?.unmount();
      mounted = null;
    },
    get prompts(): AcpPrompts {
      if (!mounted) throw new Error('the chat is off screen');
      return mounted.prompts;
    },
    /** One message of the daemon about this chat. */
    deliver(type: string, payload: Record<string, unknown> = {}) {
      link.deliver({ type, payload: { sessionId, ...payload } });
    },
    /** The daemon has the agent: the answer to the request the chat sent when it came up. */
    created(payload: Record<string, unknown> = {}) {
      const asked = sent.find((m) => m.type === 'acp:create');
      if (!asked) throw new Error('the chat asked for no agent');
      opened.deliver('acp:created', { correlationId: asked.payload.correlationId, queues: true, permission: 'ask', ...payload });
    },
    /** The daemon handed the agent a prompt. */
    turnBegan() {
      turns.stateVersion++;
      turns.turnOrdinal++;
      opened.deliver('acp:turnBegan', { turnState: { ...turns } });
    },
    /** The agent answered the prompt, or a loaded conversation is all there. */
    idle() {
      turns.stateVersion++;
      turns.completedOrdinal = turns.turnOrdinal;
      opened.deliver('acp:idle', { turnState: { ...turns } });
    },
    asksPermission(requestId: string, title: string, options: AcpPermissionOption[]) {
      opened.deliver('acp:permissionRequest', { request: JSON.stringify({ requestId, options, toolCall: { title } }) });
    },
    /** The composer and AcpChat.svelte's part of sending a prompt, and the daemon's word that the turn began. */
    prompt(content: string) {
      session.beginTurn();
      session.messages = [...session.messages, { id: crypto.randomUUID(), role: 'user', content, timestamp: new Date() }];
      session.isProcessing = true;
      session.updateStatus('Thinking...', session.lastResponse);
      send('acp:input', { sessionId, content });
      opened.turnBegan();
    },
    /** The Stop button. */
    stop() { send('acp:abort', { sessionId, correlationId: crypto.randomUUID() }); }
  };
  return opened;
}

export type OpenAcpChat = ReturnType<typeof openAcpChat>;
