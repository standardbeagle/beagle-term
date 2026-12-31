/**
 * A `/claude` chat without its panel: the parts ClaudeChat.svelte joins (link, stream, prompts, controls, recovery), joined the
 * same way, over the real message bus. The caller plays the host and Claude: it says what Claude writes and reads what Claude is
 * told. For the scenarios of the claude-code-* models.
 */
import { createAiChatSession, type AiChatInit, type AiChatSession } from '$lib/stores/ai-chat.svelte';
import { createClaudeControls } from '$lib/stores/claude-controls.svelte';
import { createClaudeProcessLink, type ClaudeChatContext, type ClaudeChatParts, type ClaudeProcessLink } from '$lib/stores/claude-process-link.svelte';
import { createClaudePrompts } from '$lib/stores/claude-prompts.svelte';
import { createClaudeRecovery } from '$lib/stores/claude-recovery.svelte';
import { createClaudeStream } from '$lib/stores/claude-stream';
import { processStore } from '$lib/stores/process.svelte';
import type { ScenarioHost } from './statewalk/scenarios';

/** One line of the stream, either way. */
export type ClaudeRecord = Record<string, any>;

const MANAGER = 'sm-1';
/** Longer than the window waits for more of what it reads back. */
const READ_BACK_MS = 1_600;

const encode = (records: ClaudeRecord[]) => {
  const bytes = new TextEncoder().encode(records.map((r) => `${JSON.stringify(r)}\n`).join(''));
  return btoa(String.fromCharCode(...bytes));
};
const decode = (data: string): ClaudeRecord[] => new TextDecoder().decode(Uint8Array.from(atob(data), (c) => c.charCodeAt(0)))
  .split('\n').filter((line) => line.trim()).map((line) => JSON.parse(line));

export const claudeResult = (extra: ClaudeRecord = {}): ClaudeRecord =>
  ({ type: 'result', subtype: 'success', is_error: false, usage: { input_tokens: 10, output_tokens: 20 }, ...extra });
/** How a turn ends that the user stopped. */
export const stoppedResult = (): ClaudeRecord => claudeResult({
  subtype: 'error_during_execution', is_error: true, terminal_reason: 'aborted_streaming', errors: ['Request was aborted.'],
  usage: { input_tokens: 0, output_tokens: 0 }
});
export const claudeSays = (id: string, content: object, extra: ClaudeRecord = {}): ClaudeRecord =>
  ({ type: 'assistant', message: { id, content: [content], stop_reason: null }, ...extra });
export const toolResult = (toolUseId: string, failed = false, extra: ClaudeRecord = {}): ClaudeRecord => ({
  type: 'user', message: { role: 'user', content: [{ type: 'tool_result', tool_use_id: toolUseId, content: failed ? 'no' : 'ok', is_error: failed }] }, ...extra
});
export const toolRequest = (id: string, tool: string, input: object): ClaudeRecord =>
  ({ type: 'control_request', request_id: id, request: { subtype: 'can_use_tool', tool_name: tool, input, tool_use_id: `call-${id}` } });
export const interruptedNotice = (): ClaudeRecord =>
  ({ type: 'user', message: { role: 'user', content: [{ type: 'text', text: '[Request interrupted by user]' }] } });
export const answerTo = (request: ClaudeRecord, response: object = {}, error?: string): ClaudeRecord => ({
  type: 'control_response',
  response: error === undefined
    ? { subtype: 'success', request_id: request.request_id, response } : { subtype: 'error', request_id: request.request_id, error }
});

export function claudeChat({ link: bus, passTime }: ScenarioHost) {
  /** The programs the chat started, the last one at the end. */
  const starts: { args: string[]; correlationId: string; processId: string }[] = [];
  /** What Claude was told, over all of them. */
  const heard: ClaudeRecord[] = [];
  /** What the running Claude wrote: the host keeps it. */
  let kept: ClaudeRecord[] = [];
  let unanswered: (typeof starts)[number][] = [];

  bus.sent = ({ type, payload }) => {
    if (type === 'process:spawn') {
      const start = { args: payload.args as string[], correlationId: String(payload.correlationId), processId: `claude-${crypto.randomUUID()}` };
      starts.push(start);
      unanswered.push(start);
    } else if (type === 'process:input') {
      heard.push(...decode(String(payload.data)));
    }
  };
  processStore.initialize();

  let session!: AiChatSession;
  let parts!: ClaudeChatParts;
  let teardown: (() => void) | null = null;

  /** Shows a chat: a new one that starts Claude, or one that attaches to the Claude that runs. */
  function show(props: { args?: string[]; initialPrompt?: string; resumeArgv?: string[]; attachProcessId?: string }, init: AiChatInit = {}) {
    session = createAiChatSession();
    session.open(init);
    const chat: ClaudeChatContext = {
      session, args: [], sessionManagerId: MANAGER, recovered: false, ...props,
      queueInstead: () => { throw new Error('nothing here is at rest'); }
    };
    let link: ClaudeProcessLink;
    const joined: ClaudeChatParts = {
      get link() { return link; },
      get stream() { return stream; },
      get prompts() { return prompts; },
      get controls() { return controls; },
      get recovery() { return recovery; }
    };
    link = createClaudeProcessLink(chat, joined);
    const stream = createClaudeStream(chat, joined);
    const prompts = createClaudePrompts(chat, joined);
    const controls = createClaudeControls(chat, joined);
    const recovery = createClaudeRecovery(chat, joined);
    parts = joined;
    teardown = link.setup();
  }

  /** The host answers the starts it has not answered yet. */
  function answerStarts() {
    const starting = unanswered;
    unanswered = [];
    for (const { correlationId, processId } of starting) {
      kept = [];
      bus.deliver({ type: 'process:spawned', payload: { correlationId, processId, pid: 1, sessionManagerId: MANAGER } });
    }
  }

  const processId = () => starts[starts.length - 1].processId;

  /** Claude writes; a chat that is there hears it. */
  function says(...records: ClaudeRecord[]) {
    kept.push(...records);
    if (teardown) bus.deliver({ type: 'process:output', payload: { processId: processId(), data: encode(records) } });
  }

  /** The requests of the chat that Claude has not answered, of this kind. */
  const asked = (subtype: string) => heard.filter((r) => r.type === 'control_request' && r.request.subtype === subtype);

  return {
    get session() { return session; },
    get parts() { return parts; },
    starts,
    heard,
    show,
    answerStarts,
    says,
    asked,
    /** Claude answers the last request of this kind. */
    answers(subtype: string, response?: object, error?: string) {
      const request = asked(subtype).at(-1);
      if (!request) throw new Error(`the chat did not send '${subtype}'`);
      says(answerTo(request, response, error));
    },
    /** The answers Claude was given to a request of its own. */
    answersTo: (requestId: string) => heard.filter((r) => r.type === 'control_response' && r.response.request_id === requestId),
    /** The prompts Claude was sent. */
    prompts: () => heard.filter((r) => r.type === 'user'),
    /** The user sends a prompt, as the composer does. */
    sends(text: string) {
      session.messages = [...session.messages, { id: crypto.randomUUID(), role: 'user', content: text, timestamp: new Date() }];
      session.beginTurn();
      session.isProcessing = true;
      parts.link.sendPrompt(text, session.messages.at(-1)!.id);
    },
    exits(report: ClaudeRecord) {
      bus.deliver({ type: 'process:exited', payload: { processId: processId(), ...report } });
    },
    /** The window is reloaded: its chat is gone, and Claude goes on. */
    leaves() {
      teardown?.();
      teardown = null;
    },
    /** A new chat attaches to the running Claude, and the host sends it all that Claude wrote. */
    attaches(turnRuns: boolean) {
      show({ attachProcessId: processId() });
      bus.deliver({
        type: 'process:attached',
        payload: { processId: processId(), turnState: { stateVersion: 1, turnOrdinal: 1, completedOrdinal: turnRuns ? 0 : 1, uncertain: false, errorReported: false } }
      });
      if (kept.length > 0) bus.deliver({ type: 'process:output', payload: { processId: processId(), data: encode(kept) } });
    },
    readBack: () => passTime(READ_BACK_MS),
    /** The app's own lines in the transcript. */
    notes: () => session.messages.filter((m) => m.role === 'system').map((m) => m.content),
    /** The id of the request on screen. */
    shown: () => (session.pendingPermission ?? session.pendingQuestion)?.requestId ?? null
  };
}

export type ClaudeChatUnderTest = ReturnType<typeof claudeChat>;

const OFFER = { commands: [], models: [{ value: 'default', displayName: 'Default', resolvedModel: 'claude-one' }, { value: 'other', displayName: 'Other', resolvedModel: 'claude-other' }] };

/** Claude answers `initialize`: it is ready. */
export const becomesReady = (chat: ClaudeChatUnderTest) => chat.answers('initialize', OFFER);

export const begins = (extra: ClaudeRecord = {}): ClaudeRecord =>
  ({ type: 'system', subtype: 'init', session_id: 'conversation-1', model: 'claude-one', permissionMode: 'default', ...extra });

/**
 * A scenario that begins with a chat whose Claude is ready. The first message of a page waits for the app's key (messages.ts), so
 * the start is made when the first step or look comes, not in `start`.
 */
export function whenReady(host: ScenarioHost, prelude: (chat: ClaudeChatUnderTest) => void): () => ClaudeChatUnderTest {
  const chat = claudeChat(host);
  chat.show({});
  let ready = false;
  return () => {
    if (!ready) {
      ready = true;
      chat.answerStarts();
      becomesReady(chat);
      prelude(chat);
    }
    return chat;
  };
}
