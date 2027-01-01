/**
 * How Claude's stream changes the chat's transcript, and nothing else: no status, no figures, no prompts
 * (`claude-stream.ts`). Live output, a replayed ring and a stored transcript give the same entries: the pieces of a
 * text that only a live chat gets stand until the record that says the whole of it.
 */
import { endStreaming, type ChatMessage, type ToolCallEntry } from './ai-chat.svelte';
import { endTurn, interruptTurn, lastProseOfTurn, subagentOver, turnInterrupted } from './chat-turns';
import type {
  ClaudeAssistantMessage, ClaudeContentBlock, ClaudePartialMessage, ClaudeResultMessage, ClaudeTaskMessage, ClaudeToolResult,
  ClaudeUserMessage
} from '$lib/utils/claude-messages';
import { HERE, type EntryMark, type RecordPoint } from './chat-record';
import { denialOf } from '$lib/utils/claude-messages';
import { answersIn, changeOf, linesRead, sizeOfInput, subagentFrom } from '$lib/utils/tool-call';

export type ClaudeTranscriptRecord =
  ClaudeAssistantMessage | ClaudePartialMessage | ClaudeTaskMessage | ClaudeUserMessage | ClaudeResultMessage;

/** When a record was: as the CLI wrote it, else as the host stamped it. */
const dateOf = (at: number | undefined, point: RecordPoint) => (at !== undefined ? new Date(at) : point.at);

/** What the next entry begins with. `cliMessageId`: it is of that message, whose pieces and whose record give it the same id. */
function markOf(messages: ChatMessage[], point: RecordPoint, at: number | undefined, cliMessageId?: string | null, what: 'text' | 'thinking' = 'text'): EntryMark {
  const { timestamp, ...mark } = point.mark();
  const when = at !== undefined ? new Date(at) : timestamp;
  if (cliMessageId) {
    const of = `${cliMessageId}:${what}`;
    mark.id = `${of}:${messages.reduce((n, m) => (m.id.startsWith(of) ? n + 1 : n), 0)}`;
  }
  return { ...mark, ...(when ? { timestamp: when } : {}) };
}

/** What an assistant record says in this conversation; empty for tool calls alone, and for a subagent's words. */
function proseOf(msg: ClaudeAssistantMessage): string {
  if (!msg.message || msg.parentToolUseId) return '';
  return msg.message.content.filter((c) => c.type === 'text').map((c) => c.text ?? '').join('');
}

/** Results kept for calls of older pages. */
const MAX_STRAYS = 1_000;

export function createClaudeTranscript() {
  /** What the pieces that arrive now belong to. Unknown to a chat that joined in the middle: it waits for the record. */
  let messageId: string | null = null;
  let block: 'text' | 'thinking' | 'other' | null = null;

  /** What was said of calls that are not here: they stand in an older page, and are settled when it is read. */
  let strays: { msg: ClaudeTaskMessage | ClaudeUserMessage; point: RecordPoint }[] = [];

  /** The transcript after `msg`; the same array when it changes nothing. `point`: where in the chat's record `msg` stands. */
  function apply(messages: ChatMessage[], msg: ClaudeTranscriptRecord, point: RecordPoint = HERE): ChatMessage[] {
    const missing = msg.type === 'task' ? callAt(messages, msg.toolUseId) < 0
      : msg.type === 'user' && msg.toolResults.some((r) => callAt(messages, r.id) < 0);
    if (missing && strays.length < MAX_STRAYS) strays.push({ msg: msg as ClaudeTaskMessage | ClaudeUserMessage, point });
    switch (msg.type) {
      case 'partial': return withPiece(messages, msg.piece, point);
      case 'assistant': {
        if (!msg.parentToolUseId) block = null;
        const next = withBlocks(messages, msg, point);
        return msg.aborted ? interruptTurn(next, dateOf(msg.at, point)) : next;
      }
      case 'task': return withTask(messages, msg, point);
      case 'user': {
        // What the user wrote, from the chat's record.
        if (msg.seededText) return [...messages, { ...markOf(messages, point, msg.at), role: 'user', content: msg.seededText }];
        const next = msg.toolResults.reduce((all, result) => withResult(all, result, dateOf(msg.at, point)), messages);
        if (!msg.interrupted) return next;
        // Nothing ends a turn in an earlier conversation: the one that was stopped began at the user's last message.
        const from = msg.seeded ? Math.max(0, next.findLastIndex((m) => m.role === 'user')) : 0;
        return [...next.slice(0, from), ...interruptTurn(next.slice(from), dateOf(msg.at, point))];
      }
      case 'result': {
        messageId = block = null;
        return endTurn(withTurnUsage(msg.failure?.stopped ? interruptTurn(messages, point.at) : messages, msg), point.at);
      }
    }
  }

  /** The last calls of an older page have their results here: settles them, and ends its last turn. */
  function settleOlder(older: ChatMessage[]): ChatMessage[] {
    let next = older;
    for (const { msg, point } of strays) {
      if (msg.type === 'task') next = withTask(next, msg, point);
      else for (const result of msg.toolResults) next = withResult(next, result, dateOf(msg.at, point));
    }
    strays = strays.filter(({ msg }) => (msg.type === 'task' ? callAt(next, msg.toolUseId) < 0 : msg.toolResults.some((r) => callAt(next, r.id) < 0)));
    return endTurn(next);
  }

  function withPiece(messages: ChatMessage[], piece: ClaudePartialMessage['piece'], point: RecordPoint): ChatMessage[] {
    switch (piece.kind) {
      case 'message': messageId = piece.id; block = null; return messages;
      case 'block':
        block = messageId ? piece.block : null;
        return block === 'thinking' ? [...endStreaming(messages), {
          ...markOf(messages, point, undefined, messageId, 'thinking'), role: 'thinking', content: '', isStreaming: true, state: 'running'
        }] : messages;
      case 'text': break;
    }
    if (block === 'text' && messageId) {
      const at = proseAt(messages, messageId);
      const entry = messages[at];
      if (entry?.role !== 'assistant') return [...endStreaming(messages), {
        ...markOf(messages, point, undefined, messageId), role: 'assistant', content: piece.text, isStreaming: true,
        cliMessageId: messageId, recorded: 0
      }];
      const begins = entry.recorded === undefined;
      return messages.with(at, {
        ...entry,
        content: entry.content + (begins && entry.content ? '\n\n' : '') + piece.text,
        recorded: entry.recorded ?? entry.content.length,
        isStreaming: true
      });
    }
    if (block === 'thinking') {
      const at = thoughtAt(messages);
      const entry = messages[at];
      return entry?.role === 'thinking' ? messages.with(at, { ...entry, content: entry.content + piece.text }) : messages;
    }
    return messages;
  }

  return { apply, settleOlder };
}

/**
 * The entry that further text of a message is added to: its own, while nothing else was done since. A prompt shown
 * meanwhile does not count, it waits for the next turn.
 */
function proseAt(messages: ChatMessage[], cliMessageId: string | undefined): number {
  const at = messages.findLastIndex((m) => m.role !== 'user' && m.role !== 'system' && !(m.role === 'tool' && m.parentId));
  const entry = messages[at];
  return cliMessageId && entry?.role === 'assistant' && entry.cliMessageId === cliMessageId ? at : -1;
}

const thoughtAt = (messages: ChatMessage[]) => messages.findLastIndex((m) => m.role === 'thinking' && m.state === 'running');

/** A record's blocks, in their order. The CLI sends one to a record; a seeded transcript may hold several. */
function withBlocks(messages: ChatMessage[], msg: ClaudeAssistantMessage, point: RecordPoint): ChatMessage[] {
  let next = messages;
  for (const c of msg.message?.content ?? []) if (c.type === 'thinking' && !msg.parentToolUseId) next = withThought(next, msg, c.thinking ?? '', point);
  next = withProse(next, msg, point);
  for (const c of msg.message?.content ?? []) if (c.type === 'tool_use' && c.id) next = withCall(next, msg, c, c.id, point);
  return next;
}

function withThought(messages: ChatMessage[], msg: ClaudeAssistantMessage, content: string, point: RecordPoint): ChatMessage[] {
  const endedAt = dateOf(msg.at, point);
  const done = { content, state: 'done' as const, isStreaming: false, ...(endedAt ? { endedAt } : {}) };
  const at = thoughtAt(messages);
  const entry = messages[at];
  const began = msg.thinkingMs !== undefined && endedAt ? { timestamp: new Date(endedAt.getTime() - msg.thinkingMs) } : {};
  const mark = markOf(messages, point, msg.at, msg.message?.id, 'thinking');
  if (entry?.role === 'thinking') return messages.with(at, { ...entry, ...(mark.record ? { record: mark.record } : {}), ...began, ...done });
  return [...endStreaming(messages), { ...mark, role: 'thinking', ...began, ...done }];
}

function withProse(messages: ChatMessage[], msg: ClaudeAssistantMessage, point: RecordPoint): ChatMessage[] {
  const content = proseOf(msg);
  if (!content) return messages;
  const cliMessageId = msg.message?.id;
  const isStreaming = msg.message?.stop_reason === null;
  const at = proseAt(messages, cliMessageId);
  const entry = messages[at];
  if (entry?.role === 'assistant') {
    // What came in pieces is said again by this record, whole.
    const before = entry.content.slice(0, entry.recorded);
    // Until now it was only in pieces: its place and its time are its record's.
    const { id: _, ...place } = entry.recorded === 0 ? markOf(messages, point, msg.at) : { id: '' };
    return messages.with(at, { ...entry, ...place, content: before ? `${before}\n\n${content}` : content, recorded: undefined, isStreaming });
  }
  // The next message: what came before it is complete, and stays.
  return [...endStreaming(messages), {
    ...markOf(messages, point, msg.at, cliMessageId),
    role: 'assistant',
    content,
    isStreaming,
    ...(cliMessageId ? { cliMessageId } : {})
  }];
}

const callAt = (messages: ChatMessage[], id: string) => messages.findLastIndex((m) => m.role === 'tool' && m.id === id);

function withCall(messages: ChatMessage[], msg: ClaudeAssistantMessage, c: ClaudeContentBlock, id: string, point: RecordPoint): ChatMessage[] {
  const name = c.name || 'tool';
  const input = c.input && typeof c.input === 'object' ? c.input as Record<string, unknown> : {};
  const change = changeOf(name, input);
  const subagent = subagentFrom(name, input);
  const call = { name, input, size: sizeOfInput(input), ...(change ? { change } : {}), ...(subagent ? { subagent } : {}) };
  const at = callAt(messages, id);
  const entry = messages[at];
  // Sent again: the same call.
  if (entry?.role === 'tool') return entry.state === 'running' ? messages.with(at, { ...entry, ...call }) : messages;
  // What a subagent does ends nothing that the conversation itself is still saying.
  return [...(msg.parentToolUseId ? messages : endStreaming(messages)), {
    ...markOf(messages, point, msg.at), id, role: 'tool', content: '', state: 'running', ...call,
    ...(msg.parentToolUseId ? { parentId: msg.parentToolUseId } : {})
  }];
}

function withResult(messages: ChatMessage[], result: ClaudeToolResult, when: Date | undefined): ChatMessage[] {
  const at = callAt(messages, result.id);
  const entry = messages[at];
  if (entry?.role !== 'tool') return messages;
  // A subagent sent to the background: this only says it was started. Its report comes with the task's end.
  if (entry.subagent && !result.failed && (entry.subagent.background || result.detail?.status === 'async_launched')) {
    return entry.state === 'running' ? messages.with(at, { ...entry, subagent: { ...entry.subagent, background: true } }) : messages;
  }
  const change = changeOf(entry.name, entry.input, result.detail);
  // Whole files: one of each is enough to know what the chat began with.
  if (change?.original !== undefined && messages.some((m) => m.role === 'tool' && m.change?.path === change.path && m.change.original !== undefined)) {
    delete change.original;
  }
  const fileLines = linesRead(result.detail);
  const answers = answersIn(result.detail);
  const done: ToolCallEntry = {
    ...entry,
    state: !result.failed ? 'done' : denialOf(result.text) ? 'denied' : 'failed',
    // A subagent's report is given with its end, without what the CLI wraps around it for Claude.
    content: entry.subagent && entry.content ? entry.content : entry.subagent ? reportOf(result) : result.text,
    ...(entry.endedAt ?? when ? { endedAt: entry.endedAt ?? when } : {}),
    ...(change && !result.failed ? { change } : {}),
    ...(answers.length ? { answers } : {}),
    ...(fileLines !== undefined ? { fileLines } : {})
  };
  return messages.with(at, done);
}

function reportOf({ detail, text }: ClaudeToolResult): string {
  const parts = Array.isArray(detail?.content) ? detail.content as { text?: unknown }[] : [];
  return parts.map((p) => (typeof p?.text === 'string' ? p.text : '')).filter(Boolean).join('\n') || text;
}

/** What the CLI says about a subagent while it works, and when it is done. */
function withTask(messages: ChatMessage[], task: ClaudeTaskMessage, point: RecordPoint): ChatMessage[] {
  const at = callAt(messages, task.toolUseId);
  const entry = messages[at];
  if (entry?.role !== 'tool' || !entry.subagent) return messages;
  const subagent = {
    ...entry.subagent,
    ...(task.background ? { background: true } : {}),
    ...(task.doing ? { doing: task.doing } : {})
  };
  if (task.state === 'running') return entry.state === 'running' ? messages.with(at, { ...entry, subagent }) : messages;
  const endedAt = dateOf(task.at, point);
  return subagentOver(messages, entry.id, endedAt).with(at, { ...entry, subagent, state: task.state, content: task.report ?? entry.content, ...(endedAt ? { endedAt } : {}) });
}

/** The turn's usage goes on its last message: never on an earlier turn's, and not on one that was interrupted, which has none. */
function withTurnUsage(messages: ChatMessage[], { usage, total_cost_usd: costUsd }: ClaudeResultMessage): ChatMessage[] {
  if (!usage || !(usage.input_tokens || usage.output_tokens) || turnInterrupted(messages)) return messages;
  const at = lastProseOfTurn(messages);
  const last = messages[at];
  if (last?.role !== 'assistant') return messages;
  return messages.with(at, { ...last, usage: { inputTokens: usage.input_tokens, outputTokens: usage.output_tokens, costUsd } });
}
