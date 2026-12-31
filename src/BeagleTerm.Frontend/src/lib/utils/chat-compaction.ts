/**
 * Compaction — the agent summarizing its own conversation to free context — shown the same way
 * in every agent chat: one system line per compaction, written when it starts and rewritten when
 * it ends, so a chat that sat silent for a minute says why, and the point where the agent's memory
 * was cut is marked in the transcript.
 *
 * Compaction is the AGENT's: BeagleTerm keeps no summary of its own and never compacts. It starts
 * one only by sending the agent's own `/compact` command, and only where the agent advertises it
 * (`hasCompactCommand`).
 *
 * The two wires that report it:
 *   - ACP `compaction_update` (`in_progress` → `completed` / `failed` / `cancelled`), sent only to
 *     a client that advertised `session.compaction` at initialize (AcpService does);
 *   - Claude's stream-json `system/status` `compacting`, then `system/compact_boundary` with the
 *     trigger and the token count before.
 */
import type { AiChatSession } from '$lib/stores/ai-chat.svelte';
import { HERE } from '$lib/stores/chat-record';
import { formatTokens } from '$lib/stores/agent-stats.svelte';

export type CompactionPhase = 'running' | 'completed' | 'failed' | 'cancelled';

export interface CompactionReport {
  /** The agent's id for this compaction; one line per id. */
  id: string;
  phase: CompactionPhase;
  /** `auto` (the agent decided) or `manual` (a /compact), when the agent says. */
  trigger?: string;
  /** Context tokens before the compaction, when the agent says. */
  preTokens?: number;
  /** The agent's own error text for a failed one. */
  error?: string;
}

const messageId = (id: string) => `compaction:${id}`;

/** The line a compaction reads as. */
export function compactionText(r: CompactionReport): string {
  const how = r.trigger === 'auto' ? ' automatically' : '';
  switch (r.phase) {
    case 'running':
      return `Compacting the conversation${how}…`;
    case 'completed': {
      const before = r.preTokens !== undefined ? ` (${formatTokens(r.preTokens)} tokens of context before)` : '';
      return `Conversation compacted${how}${before}. The agent now works from its summary of what came before.`;
    }
    case 'failed':
      return `Compaction failed${r.error ? `: ${r.error}` : ''}. The conversation is unchanged.`;
    case 'cancelled':
      return 'Compaction was cancelled. The conversation is unchanged.';
  }
}

/** Writes (or rewrites) the compaction's line in the transcript. */
export function noteCompaction(sess: Pick<AiChatSession, 'messages'> & Partial<Pick<AiChatSession, 'point'>>, r: CompactionReport): void {
  const id = messageId(r.id);
  const content = compactionText(r);
  const at = sess.messages.findIndex((m) => m.id === id);
  if (at >= 0) {
    if (sess.messages[at].content === content) return;
    sess.messages = sess.messages.map((m, i) => (i === at ? { ...m, content } : m));
    return;
  }
  sess.messages = [...sess.messages, { ...(sess.point ?? HERE).mark(), id, role: 'system', content }];
}

const num = (v: unknown): number | undefined => (typeof v === 'number' && Number.isFinite(v) ? v : undefined);
const str = (v: unknown): string | undefined => (typeof v === 'string' && v ? v : undefined);

/** An ACP `compaction_update`, or null when it is not one this can read. */
export function readAcpCompaction(update: Record<string, unknown>): CompactionReport | null {
  const id = str(update.compactionId);
  const status = update.status;
  const phase: CompactionPhase | null =
    status === 'in_progress' ? 'running'
      : status === 'completed' ? 'completed'
        : status === 'failed' ? 'failed'
          : status === 'cancelled' ? 'cancelled'
            : null;
  if (!id || !phase) return null;
  return { id, phase, ...(str(update.error) ? { error: str(update.error) } : {}) };
}

/** Whether the agent advertises its own compaction command (`/compact`). */
export function hasCompactCommand(commands: { name: string }[]): boolean {
  return commands.some((c) => c.name.replace(/^\//, '').toLowerCase() === 'compact');
}

/** Claude's `compact_metadata` on a `compact_boundary`, read tolerantly. */
export function readClaudeCompactMetadata(raw: unknown): { trigger?: string; preTokens?: number } {
  if (!raw || typeof raw !== 'object') return {};
  const m = raw as Record<string, unknown>;
  return { trigger: str(m.trigger), preTokens: num(m.pre_tokens) };
}
