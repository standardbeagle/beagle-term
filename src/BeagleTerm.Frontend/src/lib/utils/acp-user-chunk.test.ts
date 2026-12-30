import { describe, it, expect } from 'vitest';
import { userChunkText, withUserChunk } from './acp-user-chunk';
import type { ChatMessage } from '$lib/stores/ai-chat.svelte';

const msg = (role: 'user' | 'assistant' | 'system', content: string, isStreaming = false): ChatMessage =>
  ({ id: content, role, content, timestamp: new Date(0), isStreaming });

describe('userChunkText', () => {
  it('reads text, names a resource link, and skips what has nothing to show', () => {
    expect(userChunkText({ content: { type: 'text', text: 'hi' } })).toBe('hi');
    expect(userChunkText({ content: { type: 'resource_link', name: 'notes.md', uri: 'file:///notes.md' } })).toBe('@notes.md');
    expect(userChunkText({ content: { type: 'image', data: 'AAAA' } })).toBeNull();
    expect(userChunkText({ content: { type: 'text', text: '' } })).toBeNull();
    expect(userChunkText({})).toBeNull();
  });
});

describe('withUserChunk', () => {
  it('ends the streaming reply and starts a user message after it', () => {
    const out = withUserChunk([msg('assistant', 'alpha', true)], 'next', false);
    expect(out.map((m) => [m.role, m.content, !!m.isStreaming])).toEqual([['assistant', 'alpha', false], ['user', 'next', false]]);
  });

  it('continues the user message only when told the previous update was its chunk', () => {
    expect(withUserChunk([msg('user', 'a')], 'b', true).map((m) => m.content)).toEqual(['ab']);
    expect(withUserChunk([msg('user', 'a')], 'b', false).map((m) => m.content)).toEqual(['a', 'b']);
  });
});
