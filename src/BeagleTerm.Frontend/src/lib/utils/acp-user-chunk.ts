import type { ChatMessage } from '$lib/stores/ai-chat.svelte';
import { HERE, type RecordPoint } from '$lib/stores/chat-record';

/**
 * ACP `user_message_chunk`: the user's own side of the conversation, sent by the agent when a
 * `session/load` replays it (agy, opencode), and recorded by the daemon for every prompt sent
 * through it so a reattach or a recovered chat replays both sides. A live turn never echoes it, so
 * this is history, never a new prompt.
 *
 * The text of one chunk, or null for a block with nothing to show (an image, an empty chunk).
 * A resource link is shown by its name, the way the user referred to it.
 */
export function userChunkText(update: Record<string, unknown> | undefined): string | null {
  const content = update?.content as Record<string, unknown> | undefined;
  if (!content || typeof content !== 'object') return null;
  if (content.type === 'text' && typeof content.text === 'string') return content.text || null;
  if (content.type === 'resource_link') {
    const label = typeof content.name === 'string' ? content.name : typeof content.uri === 'string' ? content.uri : null;
    return label ? `@${label}` : null;
  }
  return null;
}

/**
 * The transcript with one user chunk added. It ends whatever the agent was streaming — the reply
 * before it is finished — and it joins the user message before it when `continues` (the previous
 * update was a chunk of the same message), so a prompt split into chunks is one message.
 * Without this the replayed agent chunks all ran into one assistant message, every turn's reply
 * glued together, and the user's turns were gone.
 */
export function withUserChunk(messages: ChatMessage[], text: string, continues: boolean, point: RecordPoint = HERE): ChatMessage[] {
  const ended = messages.map((m) => (m.role === 'assistant' && m.isStreaming ? { ...m, isStreaming: false } : m));
  const last = ended[ended.length - 1];
  if (continues && last?.role === 'user') {
    return [...ended.slice(0, -1), { ...last, content: last.content + text }];
  }
  return [...ended, { ...point.mark(), role: 'user', content: text }];
}
