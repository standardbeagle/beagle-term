/**
 * An /acp chat for the drivers of tests/Statewalk/models/window/copilot-cli-*.kdl: the window's own link, stream, prompts and Stop, as
 * AcpChat.svelte puts them together, and a stand-in for what is behind them. That speaks as GitHub Copilot CLI 1.0.129 does
 * (tests/fixtures/copilot-cli-channel), in the messages the session server makes of it (AcpService, AcpRpcHandler, AcpTurnTracker).
 */
import { createAcpPrompts } from '$lib/stores/acp-prompts.svelte';
import { createAcpSessionLink } from '$lib/stores/acp-session-link.svelte';
import { acpChatStateOf } from '$lib/stores/acp-chat-state.svelte';
import { createAiChatSession } from '$lib/stores/ai-chat.svelte';
import { createChatStop } from '$lib/stores/chat-stop.svelte';
import { send } from '$lib/stores/messages';
import type { BackendMessage, ScenarioHost } from './statewalk/scenarios';

type Update = { sessionUpdate: string } & Record<string, unknown>;
type CallStatus = 'pending' | 'completed' | 'failed' | 'interrupted';

export function openCopilotChat({ link }: Pick<ScenarioHost, 'link'>, resumeAgentSessionId?: string) {
  const sessionId = crypto.randomUUID();
  const sent: BackendMessage[] = [];
  link.sent = (message) => { sent.push(message); };

  const session = createAiChatSession();
  session.open({});
  const chat = { session, command: 'copilot', ...(resumeAgentSessionId ? { resumeAgentSessionId } : {}) };
  const kept = acpChatStateOf(session);
  const prompts = createAcpPrompts(chat);
  const teardown = createAcpSessionLink(chat, prompts).setup(session);
  let stop: ReturnType<typeof createChatStop> | null = null;

  // The session server's side.
  let created = false;
  const held: BackendMessage[] = [];
  let version = 0, ordinal = 0, completed = 0;
  let calls = new Map<string, CallStatus>();
  const correlationId = () => sent.find((m) => m.type === 'acp:create')!.payload.correlationId;
  /** What comes before `acp:created` waits for it. */
  const deliver = (type: string, payload: Record<string, unknown> = {}) => {
    const message = { type, payload: { sessionId, ...payload } };
    if (created) link.deliver(message); else held.push(message);
  };
  const turnState = () => ({ stateVersion: ++version, turnOrdinal: ordinal, completedOrdinal: completed, uncertain: false, errorReported: false });
  const fold = (state: string) => {
    if (calls.size > 0 || state === 'stopped') {
      const rows = [...calls].map(([id, status]) => ({ id, kind: 'execute', title: id, status: status === 'pending' && state === 'stopped' ? 'interrupted' : status }));
      deliver('acp:turnFold', { fold: { ordinal, state, counts: {}, rows, segments: [], hasFold: true } });
    }
  };
  const endTurn = (state: string) => {
    fold(state);
    completed = ordinal;
    deliver('acp:idle', { turnState: turnState() });
  };

  const copilot = {
    sessionId,
    /** A `session/update`: the raw one goes to the chat, and what the session server reads out of it. */
    update(update: Update) {
      deliver('acp:update', { kind: update.sessionUpdate, update });
      const text = (update.content as { text?: string } | undefined)?.text;
      const subagents = !!(update._meta as Record<string, { agentId?: string }> | undefined)?.['github.com/copilot']?.agentId;
      const id = String(update.toolCallId);
      switch (update.sessionUpdate) {
        case 'agent_message_chunk': if (!subagents) deliver('acp:delta', { content: text }); break;
        case 'agent_thought_chunk': if (!subagents) deliver('acp:reasoning', { content: text }); break;
        case 'tool_call':
          calls.set(id, 'pending');
          fold('running');
          deliver('acp:toolStart', { toolCallId: id, toolName: id, args: '{}' });
          break;
        case 'tool_call_update':
          calls.set(id, update.status as CallStatus);
          fold('running');
          deliver('acp:toolComplete', { toolCallId: id, toolName: id, result: update.status });
          break;
      }
    },
    says(text: string, more: object = {}) { this.update({ sessionUpdate: 'agent_message_chunk', content: { type: 'text', text }, ...more }); },
    options(mode: string) {
      deliver('acp:configOptions', { options: [{ id: 'mode', name: 'Mode', category: 'mode', type: 'select', currentValue: mode, options: [] }], skipsQuestions: null });
    },
    opens(more: { contextRestored?: boolean } = {}) {
      created = true;
      deliver('acp:created', { correlationId: correlationId(), ...more });
      for (const message of held.splice(0)) link.deliver(message);
    },
    refusesSignedOut() {
      this.opens();
      deliver('acp:signedOut', { reason: 'auth-required', agentId: 'copilot', agentName: 'GitHub Copilot CLI', command: 'copilot login', methods: [] });
    },
    /** The load is answered: no turn ended, and the session server says that none runs. */
    idle() { deliver('acp:idle', { turnState: turnState() }); },
    begins() {
      ordinal++;
      calls = new Map();
      deliver('acp:turnBegan', { turnState: turnState() });
    },
    ends(outcome: 'completed' | 'stopped' = 'completed') { endTurn(outcome); },
    failsTurn(error: string) {
      deliver('acp:error', { error });
      endTurn('failed');
    },
    error(error: string) { deliver('acp:error', { error }); },
    asks(requestId: string, question: boolean) {
      const request = question
        ? { requestId, kind: 'elicitation', elicitation: { mode: 'form', message: 'Which?', requestedSchema: { type: 'object', properties: { choice: { type: 'string', enum: ['x', 'y'] } }, required: ['choice'] } } }
        : { requestId, toolCall: { toolCallId: requestId, title: requestId, kind: 'execute' }, options: [{ optionId: 'allow_once', name: 'Allow', kind: 'allow_once' }, { optionId: 'reject_once', name: 'Reject', kind: 'reject_once' }] };
      deliver('acp:permissionRequest', { request: JSON.stringify(request) });
    },
    settles(requestId: string) { deliver('acp:permissionResolved', { requestId, cancelled: true }); },
    exits() {
      if (created) deliver('acp:exited');
      else link.deliver({ type: 'acp:exited', payload: { sessionId, correlationId: correlationId() } });
    }
  };

  return {
    session, kept, prompts, copilot, sent,
    /** The user's prompt, as AiChat sends one. The Stop is made anew: it forgets a turn that ended by an effect, and none run here. */
    ask(content: string) {
      stop?.dispose();
      stop = createChatStop(session, {
        onAbortRequest() {
          const id = crypto.randomUUID();
          send('acp:abort', { sessionId, correlationId: id });
          return id;
        },
        onSettled() { kept.pendingPermission = null; kept.answeredPermissions = []; }
      });
      session.beginTurn();
      session.messages = [...session.messages, { id: crypto.randomUUID(), role: 'user', content, timestamp: new Date() }];
      session.isProcessing = true;
      send('acp:input', { sessionId, content });
      copilot.begins();
    },
    stop() { stop!.stop(); },
    pickOption(optionId: string, value: string) { send('acp:setConfigOption', { sessionId, optionId, value }); },
    /** The user closes the chat. */
    close() {
      stop?.dispose();
      session.close();
      teardown();
    }
  };
}

export type CopilotChat = ReturnType<typeof openCopilotChat>;
