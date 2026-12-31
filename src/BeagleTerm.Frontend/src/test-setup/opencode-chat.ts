/**
 * An `/acp opencode` chat without its component, for the scenarios of the opencode channel models
 * (tests/Statewalk/models/window/opencode-*.kdl): the parts AcpChat.svelte puts together, and what the session server
 * tells the window for each message of opencode 1.19.6 (AcpService, AcpRpcHandler).
 */
import { acpChatStateOf, type AcpConfigOption } from '$lib/stores/acp-chat-state.svelte';
import { createAcpPrompts } from '$lib/stores/acp-prompts.svelte';
import { createAcpSessionLink } from '$lib/stores/acp-session-link.svelte';
import { createAiChatSession } from '$lib/stores/ai-chat.svelte';
import { createChatStop } from '$lib/stores/chat-stop.svelte';
import { send } from '$lib/stores/messages';
import type { BackendMessage, ScenarioHost } from './statewalk/scenarios';

/** Longer than a stop waits for the agent (chat-stop.svelte.ts). */
export const STOP_SILENCE_MS = 5_001;

/** opencode's settings, as the host passes them on. */
export function settings(model: 'one' | 'two', mode: 'build' | 'plan' = 'build'): AcpConfigOption[] {
  const select = (id: string, currentValue: string, values: string[]) =>
    ({ id, name: id, category: id, type: 'select', currentValue, options: values.map((value) => ({ value, name: value })) });
  return [select('model', `stand-in/${model}`, ['stand-in/one', 'stand-in/two']), select('mode', mode, ['build', 'plan'])];
}

/** The daemon's count of the chat's turns (AgentTurnState): every change is a new version. */
export function createTurnCount() {
  const state = { stateVersion: 0, turnOrdinal: 0, completedOrdinal: 0, uncertain: false, errorReported: false };
  return {
    now: () => ({ ...state }),
    begin() { state.stateVersion++; state.turnOrdinal++; return { ...state }; },
    end() { state.stateVersion++; state.completedOrdinal = state.turnOrdinal; return { ...state }; }
  };
}

export interface OpencodeChatStart {
  /** The conversation to take up again (`session/load`). */
  resumeAgentSessionId?: string;
  /** The running chat this window comes back to. */
  attach?: { sessionId: string; turns: ReturnType<typeof createTurnCount> };
}

export function openOpencodeChat({ link }: Pick<ScenarioHost, 'link'>, how: OpencodeChatStart = {}) {
  // Its own: the chat of an earlier scenario still listens, and would answer for this one.
  const sessionId = how.attach?.sessionId ?? crypto.randomUUID();
  const turns = how.attach?.turns ?? createTurnCount();
  const sent: BackendMessage[] = [];
  link.sent = (message) => { sent.push(message); };

  const session = createAiChatSession();
  session.open({ command: 'opencode' });
  const chat = {
    session, command: 'opencode',
    ...(how.resumeAgentSessionId ? { resumeAgentSessionId: how.resumeAgentSessionId } : {}),
    ...(how.attach ? { attachSessionId: how.attach.sessionId } : {})
  };
  const kept = acpChatStateOf(session);
  const prompts = createAcpPrompts(chat);
  const stop = createChatStop(session, {
    onAbortRequest() {
      const correlationId = crypto.randomUUID();
      send('acp:abort', { sessionId, correlationId });
      return correlationId;
    },
    onSettled() {
      kept.pendingPermission = null;
      kept.answeredPermissions = [];
      kept.reasoningContent = '';
      kept.activity.noteUserResponded();
    }
  });
  const leave = createAcpSessionLink(chat, prompts).setup(session);

  /** Hands the window one of the host's messages about this chat. */
  const hear = (type: string, payload: Record<string, unknown> = {}) =>
    link.deliver({ type, payload: { sessionId, ...payload } });
  const sentLast = (type: string) => sent.findLast((m) => m.type === type)?.payload;
  const update = (kind: string, more: Record<string, unknown>) => hear('acp:update', { kind, update: { sessionUpdate: kind, ...more } });

  return {
    sessionId, turns, session, kept, prompts, stop, leave, hear, sentLast, update,
    /** The chat's own notes for the user: refusals, errors, a stop nobody confirmed. */
    says: (text: string) => session.messages.some((m) => m.role === 'system' && m.content.includes(text)),
    created(more: Record<string, unknown> = {}) {
      hear('acp:created', { correlationId: sentLast(how.attach ? 'acp:attach' : 'acp:create')!.correlationId, ...more });
      hear('acp:configOptions', { options: settings('one') });
    },
    /** The user sends a prompt (AiChat.svelte). */
    ask(content: string) {
      session.beginTurn();
      session.messages = [...session.messages, { id: crypto.randomUUID(), role: 'user', content, timestamp: new Date() }];
      session.isProcessing = true;
      send('acp:input', { sessionId, content });
      hear('acp:turnBegan', { turnState: turns.begin() });
    },
    change(optionId: string, value: string) { send('acp:setConfigOption', { sessionId, optionId, value }); },
    writes(text: string) {
      update('agent_message_chunk', { content: { type: 'text', text } });
      hear('acp:delta', { content: text });
    },
    /** `session/request_permission`, with opencode's three answers. */
    asksFor(requestId: string, title: string) {
      hear('acp:permissionRequest', { request: JSON.stringify({
        requestId,
        options: [
          { optionId: 'once', kind: 'allow_once', name: 'Allow once' },
          { optionId: 'always', kind: 'allow_always', name: 'Always allow' },
          { optionId: 'reject', kind: 'reject_once', name: 'Reject' }
        ],
        toolCall: { toolCallId: requestId, title, kind: 'execute', status: 'pending' }
      }) });
    },
    /** The turn is over: its count of the context has come, then this. */
    ends(state: 'completed' | 'stopped' | 'failed') {
      hear('acp:turnFold', { fold: { ordinal: 1, state, hasFold: false, counts: {}, rows: [], segments: [] } });
      hear('acp:idle', { turnState: turns.end() });
    },
    /** What the window answered to a request, or null. */
    answerTo(requestId: string): Record<string, unknown> | null {
      return sent.find((m) => m.type === 'acp:permissionResponse' && m.payload.requestId === requestId)?.payload ?? null;
    }
  };
}

export type OpencodeChat = ReturnType<typeof openOpencodeChat>;
