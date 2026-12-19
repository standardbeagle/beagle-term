import { describe, it, expect } from 'vitest';
import {
  compactionText, noteCompaction, readAcpCompaction, hasCompactCommand, readClaudeCompactMetadata
} from './chat-compaction';
import type { AiChatSession } from '$lib/stores/ai-chat.svelte';

type Msgs = Pick<AiChatSession, 'messages'>;

describe('chat-compaction', () => {
  it('reads ACP compaction_update statuses and refuses what it cannot read', () => {
    expect(readAcpCompaction({ compactionId: 'a', status: 'in_progress' })).toEqual({ id: 'a', phase: 'running' });
    expect(readAcpCompaction({ compactionId: 'a', status: 'failed', error: 'too big' }))
      .toEqual({ id: 'a', phase: 'failed', error: 'too big' });
    expect(readAcpCompaction({ compactionId: 'a', status: 'paused' })).toBeNull();
    expect(readAcpCompaction({ status: 'completed' })).toBeNull();
  });

  it('rewrites the same line rather than adding one per status', () => {
    const sess: Msgs = { messages: [] };
    noteCompaction(sess, { id: 'x', phase: 'running' });
    expect(sess.messages).toHaveLength(1);
    expect(sess.messages[0].role).toBe('system');
    noteCompaction(sess, { id: 'x', phase: 'completed', trigger: 'auto', preTokens: 150_000 });
    expect(sess.messages).toHaveLength(1);
    expect(sess.messages[0].content).toMatch(/compacted automatically/);
    expect(sess.messages[0].content).toMatch(/before/);
  });

  it('says a failed or cancelled compaction left the conversation unchanged', () => {
    expect(compactionText({ id: 'x', phase: 'failed', error: 'boom' })).toMatch(/failed: boom.*unchanged/);
    expect(compactionText({ id: 'x', phase: 'cancelled' })).toMatch(/unchanged/);
  });

  it('finds the agent-advertised compact command', () => {
    expect(hasCompactCommand([{ name: 'plan' }, { name: 'compact' }])).toBe(true);
    expect(hasCompactCommand([{ name: '/compact' }])).toBe(true);
    expect(hasCompactCommand([{ name: 'init' }])).toBe(false);
  });

  it("reads Claude's compact_metadata tolerantly", () => {
    expect(readClaudeCompactMetadata({ trigger: 'manual', pre_tokens: 1234 })).toEqual({ trigger: 'manual', preTokens: 1234 });
    expect(readClaudeCompactMetadata('nope')).toEqual({});
  });
});
