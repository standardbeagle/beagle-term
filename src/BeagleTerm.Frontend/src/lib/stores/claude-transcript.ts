/**
 * How a record of Claude's stream changes the chat's transcript, and nothing else: no status, no figures, no prompts
 * (`claude-stream.ts`). Pure, so live output, a replayed ring and a stored transcript give the same entries.
 */
import { endStreaming, type ChatMessage } from './ai-chat.svelte';
import type { ClaudeAssistantMessage, ClaudeResultMessage, ClaudeUserMessage } from '$lib/utils/claude-messages';

/** What an assistant record says in this conversation; empty for tool calls alone, and for a subagent's words. */
export function claudeProse(msg: ClaudeAssistantMessage): string {
  if (!msg.message || msg.subagent) return '';
  return msg.message.content.filter((c) => c.type === 'text').map((c) => c.text ?? '').join('');
}

/** The transcript after `msg`; the same array when it changes nothing. */
export function applyClaudeRecord(
  messages: ChatMessage[], msg: ClaudeAssistantMessage | ClaudeUserMessage | ClaudeResultMessage
): ChatMessage[] {
  switch (msg.type) {
    case 'assistant': return withProse(messages, msg);
    // A terminal's conversation opened as this chat: its prompts come seeded from Claude's transcript.
    case 'user': return msg.seededText
      ? [...messages, { id: crypto.randomUUID(), role: 'user', content: msg.seededText, timestamp: new Date() }]
      : messages;
    case 'result': return withTurnUsage(endStreaming(messages), msg);
  }
}

function withProse(messages: ChatMessage[], msg: ClaudeAssistantMessage): ChatMessage[] {
  const content = claudeProse(msg);
  if (!content) return messages;
  const cliMessageId = msg.message?.id;
  const isStreaming = msg.message?.stop_reason === null;
  const at = cliMessageId ? messages.findLastIndex((m) => m.role === 'assistant' && m.cliMessageId === cliMessageId) : -1;
  if (at >= 0) return messages.with(at, { ...messages[at], content: `${messages[at].content}\n\n${content}`, isStreaming });
  // The next message: what came before it is complete, and stays.
  return [...endStreaming(messages), {
    id: crypto.randomUUID(),
    role: 'assistant',
    content,
    timestamp: new Date(),
    isStreaming,
    ...(cliMessageId ? { cliMessageId } : {})
  }];
}

/** The turn's usage goes on its last message. */
function withTurnUsage(messages: ChatMessage[], { usage, total_cost_usd: costUsd }: ClaudeResultMessage): ChatMessage[] {
  const at = usage ? messages.findLastIndex((m) => m.role === 'assistant') : -1;
  const last = messages[at];
  if (!usage || last?.role !== 'assistant') return messages;
  return messages.with(at, { ...last, usage: { inputTokens: usage.input_tokens, outputTokens: usage.output_tokens, costUsd } });
}
