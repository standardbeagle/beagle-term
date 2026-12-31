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
import { denialOf } from '$lib/utils/claude-messages';
import { answersIn, changeOf, linesRead, sizeOfInput, subagentFrom } from '$lib/utils/tool-call';

export type ClaudeTranscriptRecord =
  ClaudeAssistantMessage | ClaudePartialMessage | ClaudeTaskMessage | ClaudeUserMessage | ClaudeResultMessage;

const dateOf = (at: number | undefined) => (at !== undefined ? new Date(at) : new Date());

/** What an assistant record says in this conversation; empty for tool calls alone, and for a subagent's words. */
function proseOf(msg: ClaudeAssistantMessage): string {
  if (!msg.message || msg.parentToolUseId) return '';
  return msg.message.content.filter((c) => c.type === 'text').map((c) => c.text ?? '').join('');
}

export function createClaudeTranscript() {
  /** What the pieces that arrive now belong to. Unknown to a chat that joined in the middle: it waits for the record. */
  let messageId: string | null = null;
  let block: 'text' | 'thinking' | 'other' | null = null;

  /** The transcript after `msg`; the same array when it changes nothing. */
  function apply(messages: ChatMessage[], msg: ClaudeTranscriptRecord): ChatMessage[] {
    switch (msg.type) {
      case 'partial': return withPiece(messages, msg.piece);
      case 'assistant': {
        if (!msg.parentToolUseId) block = null;
        const next = withBlocks(messages, msg);
        return msg.aborted ? interruptTurn(next) : next;
      }
      case 'task': return withTask(messages, msg);
      case 'user': {
        // What the user wrote, from the chat's record.
        if (msg.seededText) return [...messages, { id: crypto.randomUUID(), role: 'user', content: msg.seededText, timestamp: dateOf(msg.at) }];
        const next = msg.toolResults.reduce((all, result) => withResult(all, result, msg.at), messages);
        if (!msg.interrupted) return next;
        // Nothing ends a turn in an earlier conversation: the one that was stopped began at the user's last message.
        const from = msg.seeded ? Math.max(0, next.findLastIndex((m) => m.role === 'user')) : 0;
        return [...next.slice(0, from), ...interruptTurn(next.slice(from))];
      }
      case 'result': {
        messageId = block = null;
        return endTurn(withTurnUsage(msg.failure?.stopped ? interruptTurn(messages) : messages, msg));
      }
    }
  }

  function withPiece(messages: ChatMessage[], piece: ClaudePartialMessage['piece']): ChatMessage[] {
    switch (piece.kind) {
      case 'message': messageId = piece.id; block = null; return messages;
      case 'block':
        block = messageId ? piece.block : null;
        return block === 'thinking' ? [...endStreaming(messages), {
          id: crypto.randomUUID(), role: 'thinking', content: '', timestamp: new Date(), isStreaming: true, state: 'running'
        }] : messages;
      case 'text': break;
    }
    if (block === 'text' && messageId) {
      const at = proseAt(messages, messageId);
      const entry = messages[at];
      if (entry?.role !== 'assistant') return [...endStreaming(messages), {
        id: crypto.randomUUID(), role: 'assistant', content: piece.text, timestamp: new Date(), isStreaming: true,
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

  return { apply };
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
function withBlocks(messages: ChatMessage[], msg: ClaudeAssistantMessage): ChatMessage[] {
  let next = messages;
  for (const c of msg.message?.content ?? []) if (c.type === 'thinking' && !msg.parentToolUseId) next = withThought(next, msg, c.thinking ?? '');
  next = withProse(next, msg);
  for (const c of msg.message?.content ?? []) if (c.type === 'tool_use' && c.id) next = withCall(next, msg, c, c.id);
  return next;
}

function withThought(messages: ChatMessage[], msg: ClaudeAssistantMessage, content: string): ChatMessage[] {
  const endedAt = dateOf(msg.at);
  const done = { content, state: 'done' as const, isStreaming: false, endedAt };
  const at = thoughtAt(messages);
  const entry = messages[at];
  const began = msg.thinkingMs !== undefined ? { timestamp: new Date(endedAt.getTime() - msg.thinkingMs) } : {};
  if (entry?.role === 'thinking') return messages.with(at, { ...entry, ...began, ...done });
  return [...endStreaming(messages), { id: crypto.randomUUID(), role: 'thinking', timestamp: endedAt, ...began, ...done }];
}

function withProse(messages: ChatMessage[], msg: ClaudeAssistantMessage): ChatMessage[] {
  const content = proseOf(msg);
  if (!content) return messages;
  const cliMessageId = msg.message?.id;
  const isStreaming = msg.message?.stop_reason === null;
  const at = proseAt(messages, cliMessageId);
  const entry = messages[at];
  if (entry?.role === 'assistant') {
    // What came in pieces is said again by this record, whole.
    const before = entry.content.slice(0, entry.recorded);
    return messages.with(at, { ...entry, content: before ? `${before}\n\n${content}` : content, recorded: undefined, isStreaming });
  }
  // The next message: what came before it is complete, and stays.
  return [...endStreaming(messages), {
    id: crypto.randomUUID(),
    role: 'assistant',
    content,
    timestamp: dateOf(msg.at),
    isStreaming,
    ...(cliMessageId ? { cliMessageId } : {})
  }];
}

const callAt = (messages: ChatMessage[], id: string) => messages.findLastIndex((m) => m.role === 'tool' && m.id === id);

function withCall(messages: ChatMessage[], msg: ClaudeAssistantMessage, c: ClaudeContentBlock, id: string): ChatMessage[] {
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
    id, role: 'tool', content: '', timestamp: dateOf(msg.at), state: 'running', ...call,
    ...(msg.parentToolUseId ? { parentId: msg.parentToolUseId } : {})
  }];
}

function withResult(messages: ChatMessage[], result: ClaudeToolResult, when: number | undefined): ChatMessage[] {
  const at = callAt(messages, result.id);
  const entry = messages[at];
  if (entry?.role !== 'tool') return messages;
  // A subagent sent to the background: this only says it was started. Its report comes with the task's end.
  if (entry.subagent && !result.failed && (entry.subagent.background || result.detail?.status === 'async_launched')) {
    return entry.state === 'running' ? messages.with(at, { ...entry, subagent: { ...entry.subagent, background: true } }) : messages;
  }
  const change = changeOf(entry.name, entry.input, result.detail);
  const fileLines = linesRead(result.detail);
  const answers = answersIn(result.detail);
  const done: ToolCallEntry = {
    ...entry,
    state: !result.failed ? 'done' : denialOf(result.text) ? 'denied' : 'failed',
    // A subagent's report is given with its end, without what the CLI wraps around it for Claude.
    content: entry.subagent && entry.content ? entry.content : entry.subagent ? reportOf(result) : result.text,
    endedAt: entry.endedAt ?? dateOf(when),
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
function withTask(messages: ChatMessage[], task: ClaudeTaskMessage): ChatMessage[] {
  const at = callAt(messages, task.toolUseId);
  const entry = messages[at];
  if (entry?.role !== 'tool' || !entry.subagent) return messages;
  const subagent = {
    ...entry.subagent,
    ...(task.background ? { background: true } : {}),
    ...(task.doing ? { doing: task.doing } : {})
  };
  if (task.state === 'running') return entry.state === 'running' ? messages.with(at, { ...entry, subagent }) : messages;
  return subagentOver(messages, entry.id).with(at, { ...entry, subagent, state: task.state, content: task.report ?? entry.content, endedAt: dateOf(task.at) });
}

/** The turn's usage goes on its last message: never on an earlier turn's, and not on one that was interrupted, which has none. */
function withTurnUsage(messages: ChatMessage[], { usage, total_cost_usd: costUsd }: ClaudeResultMessage): ChatMessage[] {
  if (!usage || !(usage.input_tokens || usage.output_tokens) || turnInterrupted(messages)) return messages;
  const at = lastProseOfTurn(messages);
  const last = messages[at];
  if (last?.role !== 'assistant') return messages;
  return messages.with(at, { ...last, usage: { inputTokens: usage.input_tokens, outputTokens: usage.output_tokens, costUsd } });
}
