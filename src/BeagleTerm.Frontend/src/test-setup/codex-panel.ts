/**
 * An `/acp codex` chat for the scenarios of the Codex models (statewalk/codex-*.ts): the window's own session, link, prompts and Stop,
 * put together as AcpChat.svelte and AiChat.svelte do, and the daemon played over them. What codex-acp says goes in as codex-acp says
 * it (docs/design/codex-channel/spec.md); `update`, `asks` and `endsTurn` do to it what AcpService and AcpRpcHandler do.
 */
import { acpChatStateOf } from '$lib/stores/acp-chat-state.svelte';
import { createAcpPrompts } from '$lib/stores/acp-prompts.svelte';
import { createAcpSessionLink } from '$lib/stores/acp-session-link.svelte';
import { createAiChatSession } from '$lib/stores/ai-chat.svelte';
import { createChatStop } from '$lib/stores/chat-stop.svelte';
import { send } from '$lib/stores/messages';
import { createTurnCount } from './opencode-chat';
import type { BackendMessage, ScenarioHost } from './statewalk/scenarios';

type Update = { sessionUpdate: string } & Record<string, unknown>;
type Ending = 'completed' | 'stopped' | 'failed';

type Approval = 'agent' | 'read-only';

/** codex-acp's settings for what it may do and for plan mode, as far as the window reads them. */
const settings = (approval: Approval, mode: 'default' | 'plan') => [{
  id: 'mode', name: 'Mode', category: 'mode', type: 'select', currentValue: approval,
  options: [{ value: 'read-only', name: 'Read-only' }, { value: 'agent', name: 'Auto review' }]
}, {
  id: 'collaboration_mode', name: 'Collaboration mode', type: 'select', currentValue: mode,
  options: [{ value: 'default', name: 'Default' }, { value: 'plan', name: 'Plan' }]
}];

export const text = (sessionUpdate: string, words: string): Update => ({ sessionUpdate, content: { type: 'text', text: words } });

export function openCodexPanel({ link }: ScenarioHost, resumeAgentSessionId?: string) {
  // Its own: the turns of an earlier scenario's chat are still counted under its id.
  const chatId = crypto.randomUUID();
  const turns = createTurnCount();
  const sent: BackendMessage[] = [];
  link.sent = (message) => { sent.push(message); };

  const session = createAiChatSession();
  session.open({ command: 'codex' });
  const chat = { session, command: 'codex', cwd: '/project', resumeAgentSessionId };
  const kept = acpChatStateOf(session);
  const prompts = createAcpPrompts(chat);
  createAcpSessionLink(chat, prompts).setup(session);
  const stop = createChatStop(session, {
    onAbortRequest() {
      const correlationId = crypto.randomUUID();
      send('acp:abort', { sessionId: session.sessionId, correlationId });
      return correlationId;
    },
    onSettled() {
      kept.pendingPermission = null;
      kept.answeredPermissions = [];
      kept.reasoningContent = '';
    }
  });

  const tell = (type: string, payload: Record<string, unknown> = {}) => link.deliver({ type, payload: { sessionId: chatId, ...payload } });

  let approval: Approval = 'agent';
  let planning: 'default' | 'plan' = 'default';
  /** The settings as the daemon passes them on, with its word on whether Codex may act without asking. */
  const tellSettings = () =>
    tell('acp:configOptions', { options: settings(approval, planning), skipsQuestions: approval === 'agent' ? 'Auto review' : null });

  /** The turn's calls, as ChatTurnFold keeps them. */
  let rows: { id: string; kind: string; title: string; status: string }[] = [];
  let ordinal = 0;
  let segment = 0;
  const fold = (state: 'running' | Ending) =>
    tell('acp:turnFold', { fold: { ordinal, state, rows, hasFold: rows.length > 0, anchorSegment: 0, segments: [], counts: { tools: rows.length } } });

  return {
    session,
    kept,
    prompts,
    stop,

    /** `session/new` or `session/load` was answered. `restored` says of a resume whether Codex has the conversation. */
    created(restored?: boolean) {
      tell('acp:created', { correlationId: session.correlationId, ...(restored === undefined ? {} : { contextRestored: restored }) });
    },
    /** The start failed: there is no chat on the host. */
    refused(error: string) { link.deliver({ type: 'acp:error', payload: { correlationId: session.correlationId, error } }); },
    /** codex-acp ended. */
    exited() { tell('acp:exited', { correlationId: session.correlationId }); },
    signedOut() { tell('acp:signedOut', { reason: 'auth-required', agentId: 'codex', agentName: 'Codex', message: 'Codex is signed out.' }); },
    /** `session/load` replayed the conversation: no turn ran. */
    idle() { tell('acp:idle', { turnState: turns.now() }); },

    /** The mode in the settings Codex sent with its session, or with a change of them. */
    mode(value: 'default' | 'plan') {
      planning = value;
      tellSettings();
    },
    /** The same for the mode that says what Codex asks about: it starts in `agent`. */
    approval(value: Approval) {
      approval = value;
      tellSettings();
    },
    get shownApproval() { return kept.configOptions.find((o) => o.id === 'mode')?.currentValue; },
    get shownMode() { return kept.configOptions.find((o) => o.id === 'collaboration_mode')?.currentValue; },

    /** As ChatComposer.svelte sends a prompt. */
    send(words: string) {
      session.beginTurn();
      session.messages = [...session.messages, { id: crypto.randomUUID(), role: 'user', content: words, timestamp: new Date() }];
      session.isProcessing = true;
      send('acp:input', { sessionId: session.sessionId, content: words });
      tell('acp:turnBegan', { turnState: turns.begin() });
      ordinal++;
      rows = [];
      segment++;
    },

    /** One `session/update` of codex-acp. */
    update(update: Update) {
      const { sessionUpdate: kind } = update;
      tell('acp:update', { kind, update });
      const words = (update.content as { text?: string } | undefined)?.text;
      if (kind === 'agent_message_chunk') tell('acp:delta', { content: words, segKey: `${ordinal}:${segment}` });
      if (kind === 'agent_thought_chunk') tell('acp:reasoning', { content: words });
      if (kind === 'tool_call') {
        rows = [...rows, { id: String(update.toolCallId), kind: String(update.kind), title: String(update.title), status: 'in_progress' }];
        segment++;
        tell('acp:toolStart', { toolCallId: update.toolCallId, toolName: update.title, args: '{}' });
        fold('running');
      }
      if (kind === 'tool_call_update' && (update.status === 'completed' || update.status === 'failed')) {
        rows = rows.map((row) => (row.id === update.toolCallId ? { ...row, status: String(update.status) } : row));
        tell('acp:toolComplete', { toolCallId: update.toolCallId, toolName: 'tool', result: update.status });
        fold('running');
      }
    },

    /** `session/request_permission` or `elicitation/create`, under the id the daemon gives it. */
    asks(requestId: string, request: Record<string, unknown>) { tell('acp:permissionRequest', { request: JSON.stringify({ requestId, ...request }) }); },
    /** What the window answered to it, or undefined. */
    answerTo(requestId: string) {
      return sent.find((m) => m.type === 'acp:permissionResponse' && m.payload.requestId === requestId)?.payload as
        { optionId?: string; answer?: { action: string } } | undefined;
    },

    /** `session/prompt` was answered; `error` is what it was answered with when that was an error. */
    endsTurn(ending: Ending, error?: string) {
      rows = rows.map((row) => (row.status === 'in_progress' ? { ...row, status: 'interrupted' } : row));
      fold(ending);
      if (error) tell('acp:error', { error });
      tell('acp:idle', { turnState: turns.end() });
    },

    /** The turn's first call, as the chat shows it. */
    get shownCall() { return Object.values(session.turnFolds).at(-1)?.rows[0]; },
    /** The entries after the last prompt. */
    get afterPrompt() { return session.messages.slice(session.messages.findLastIndex((m) => m.role === 'user') + 1); },
    /** The app's own words in the chat. */
    says(words: string) { return session.messages.some((m) => m.role === 'system' && m.content.includes(words)); }
  };
}
