import { describe, it, expect } from 'vitest';
import {
  createAiChatSession, trimChatMessages, MAX_CHAT_MESSAGES, TRIMMED_MARKER_ID, type ChatMessage
} from './ai-chat.svelte';

function msg(i: number, content = `m${i}`): ChatMessage {
  return { id: `id-${i}`, role: i % 2 ? 'assistant' : 'user', content, timestamp: new Date(0) };
}

describe('chat transcript retention', () => {
  it('keeps the newest messages behind one marker that counts what went', () => {
    const session = createAiChatSession();
    session.open({});
    for (let i = 0; i < MAX_CHAT_MESSAGES + 40; i++) session.messages = [...session.messages, msg(i)];

    expect(session.messages).toHaveLength(MAX_CHAT_MESSAGES + 1);
    expect(session.messages[0].id).toBe(TRIMMED_MARKER_ID);
    expect(session.messages[0].content).toContain('40 earlier messages');
    expect(session.messages[1].id).toBe('id-40');
    expect(session.messages.at(-1)!.id).toBe(`id-${MAX_CHAT_MESSAGES + 39}`);
    // One marker, not one per trim.
    expect(session.messages.filter((m) => m.id === TRIMMED_MARKER_ID)).toHaveLength(1);
  });

  it('bounds the text kept too, but never drops the newest message however large', () => {
    const big = 'x'.repeat(600);
    let messages: ChatMessage[] = [];
    let trimmed = 0;
    for (let i = 0; i < 10; i++) {
      ({ messages, trimmed } = trimChatMessages([...messages, msg(i, big)], trimmed, { maxChars: 1_000 }));
    }
    expect(messages.map((m) => m.id)).toEqual([TRIMMED_MARKER_ID, 'id-9']);
    expect(trimmed).toBe(9);

    const huge = trimChatMessages([msg(0), msg(1, 'y'.repeat(5_000))], 0, { maxChars: 1_000 });
    expect(huge.messages.at(-1)!.content).toHaveLength(5_000);
  });

  it('starts counting again for a new chat', () => {
    const session = createAiChatSession();
    session.open({});
    for (let i = 0; i < MAX_CHAT_MESSAGES + 5; i++) session.messages = [...session.messages, msg(i)];
    session.close();
    session.open({});
    session.messages = [msg(1)];
    expect(session.messages.map((m) => m.id)).toEqual(['id-1']);
    for (let i = 0; i < MAX_CHAT_MESSAGES + 2; i++) session.messages = [...session.messages, msg(i)];
    expect(session.messages[0].content).toContain('3 earlier messages');
  });
});
