import { describe, it, expect, beforeEach } from 'vitest';
import { chatActivityState, chatStatusText, createAiChatSession, SIGNED_OUT } from './ai-chat.svelte';
import { clearedAsks } from './cleared-asks.svelte';

describe('the status in the header', () => {
  it('says that the agent waits for the user, and for a signed-out one what it waits for', () => {
    const chat = createAiChatSession();
    chat.updateStatus('Responding...', '');
    expect(chatStatusText(chat)).toBe('Responding...');
    chat.providerNeedsInput = true;
    expect(chatStatusText(chat)).toBe('Waiting for you');
    chat.updateStatus(SIGNED_OUT, '');
    expect(chatStatusText(chat)).toBe('Signed out');
  });
});

describe('clearing what a chat asks', () => {
  beforeEach(() => clearedAsks.reset());

  it('hides that ask only: it stays unanswered, and the next one shows', () => {
    const chat = createAiChatSession();
    chat.isConnected = true;
    expect([chat.askKey, chat.asksUser]).toEqual([null, false]);

    chat.providerNeedsInput = true;
    const first = chat.askKey!;
    expect(chat.asksUser).toBe(true);
    clearedAsks.clear(first);
    expect([chat.asksUser, chat.blockedOnUser]).toEqual([false, true]);
    expect(chatActivityState(chat, Date.now())).toBe('ready');

    chat.providerNeedsInput = true; // the same ask reported again
    expect(chat.askKey).toBe(first);
    chat.providerNeedsInput = false;
    chat.providerNeedsInput = true;
    expect(chat.askKey).not.toBe(first);
    expect(chatActivityState(chat, Date.now())).toBe('needs-input');
  });

  it('a question that takes the place of a cleared one shows, with no gap between them', () => {
    const chat = createAiChatSession();
    chat.isConnected = true;
    chat.pendingInputRequest = { question: 'Which branch?' };
    clearedAsks.clear(chat.askKey!);
    chat.pendingInputRequest = { question: 'Which branch?' }; // the same one reported again
    expect(chat.asksUser).toBe(false);
    chat.pendingInputRequest = { question: 'Push it?' };
    expect(chat.asksUser).toBe(true);
  });

  it('a question pending beside a cleared permission still shows', () => {
    const chat = createAiChatSession();
    chat.isConnected = true;
    chat.pendingPermission = { requestId: 'perm-1' } as never;
    chat.pendingQuestion = { requestId: 'q-1' } as never;
    clearedAsks.clear(chat.askKey!);
    expect([chat.askKey, chat.asksUser]).toEqual(['chat:q-1', true]);
    clearedAsks.clear(chat.askKey!);
    expect([chat.asksUser, chat.blockedOnUser]).toEqual([false, true]);
  });

  it('names an ask by its own id where it has one, so a reload that replays it keeps it cleared', () => {
    const ask = () => {
      const chat = createAiChatSession();
      chat.providerAskId = 'perm-7';
      chat.providerNeedsInput = true;
      return chat;
    };
    clearedAsks.clear(ask().askKey!);
    expect(ask().asksUser).toBe(false);
  });
});
