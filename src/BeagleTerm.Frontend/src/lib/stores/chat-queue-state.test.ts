import { describe, it, expect, vi, beforeEach } from 'vitest';

const replies = vi.hoisted(() => [] as unknown[]);
const calls = vi.hoisted(() => [] as { method: string; payload: unknown }[]);
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: (method: string, payload: unknown) => {
    calls.push({ method, payload });
    return Promise.resolve(replies.shift() ?? { ok: true, value: {} });
  }
}));

import {
  applyAttachedQueue, applyQueueNotification, askForThread, chatQueueStateOf, createChatQueueState, runQueueOp, takeReadyThreads
} from './chat-queue-state.svelte';
import type { ChatQueueTarget } from './chat-queue';

const item = (id: string, text: string, state = 'queued') => ({ id, text, state, createdAt: 1, interrupt: false, threadReady: false });

describe('chat queue state — one store for both adapters', () => {
  beforeEach(() => { calls.length = 0; replies.length = 0; });

  it('is kept on the chat session, so a remount finds what the daemon said', () => {
    const session: { providerState: unknown } = { providerState: null };
    const a = chatQueueStateOf(session);
    a.queueSupported = true;
    expect(chatQueueStateOf(session)).toBe(a);
    expect(chatQueueStateOf({ providerState: null }).queueSupported).toBe(false);
  });

  it('a notification with a queue says the host keeps one, and hands back the prompt it sent', () => {
    const st = createChatQueueState();
    const sent = applyQueueNotification(st, { queue: { items: [item('b', 'two')] }, sent: item('a', 'one', 'delivered') });
    expect(st.queueSupported).toBe(true);
    expect(st.queue.items.map((i) => i.id)).toEqual(['b']);
    expect(sent?.text).toBe('one');
    expect(applyQueueNotification(st, {})).toBeNull();
    expect(st.queue.items).toHaveLength(1);
  });

  it('an attach with no queue means the host keeps none (an older daemon)', () => {
    const st = createChatQueueState();
    applyAttachedQueue(st, { items: [item('a', 'x')], paused: 'restored' });
    expect(st.queueSupported).toBe(true);
    expect(st.queue.paused).toBe('restored');
    applyAttachedQueue(st, undefined);
    expect(st.queueSupported).toBe(false);
    expect(st.queue.items).toEqual([]);
  });

  describe('threads this window asked for', () => {
    const target: ChatQueueTarget = { kind: 'process', processId: 'p1' };
    const moving = (id: string, text: string, ready = false) =>
      ({ ...item(id, text, 'moving'), ...(ready ? { thread: { cwd: '/w', branch: 'thread/' + id, uncommitted: 0 } } : {}) });

    it('hands back a waiting message once its folder is ready, once', async () => {
      const st = createChatQueueState();
      replies.push({ ok: true, value: { queue: { items: [moving('a', 'x')] } } });
      expect(await askForThread(st, target, { itemId: 'a' }, () => target)).toBe(true);
      expect(calls[0].payload).toEqual({ processId: 'p1', op: 'thread', itemId: 'a' });
      expect(takeReadyThreads(st)).toEqual([]);
      applyQueueNotification(st, { queue: { items: [moving('a', 'x', true)] } });
      expect(takeReadyThreads(st).map((i) => i.id)).toEqual(['a']);
      expect(takeReadyThreads(st)).toEqual([]);
    });

    it('knows typed text by the message its answer added, even if a notification showed it first', async () => {
      const st = createChatQueueState();
      applyQueueNotification(st, { queue: { items: [moving('old', 'x')] } });
      replies.push({ ok: true, value: { queue: { items: [moving('old', 'x'), moving('new', 'x', true)] } } });
      const asked = askForThread(st, target, { text: 'x' }, () => target);
      applyQueueNotification(st, { queue: { items: [moving('old', 'x'), moving('new', 'x')] } });
      await asked;
      expect(takeReadyThreads(st).map((i) => i.id)).toEqual(['new']);
    });

    it('opens one that moves by itself once, and only while it holds the chat', () => {
      const st = createChatQueueState();
      const queue = { items: [{ ...moving('a', 'x', true), auto: 'Release changelog' }], judge: { mode: 'auto', restsUntil: null } };
      applyQueueNotification(st, { queue });
      expect(st.queue.judge).toEqual({ mode: 'auto', restsUntil: null });
      expect(takeReadyThreads(st)).toEqual([]);
      expect(takeReadyThreads(st, true).map((i) => i.auto)).toEqual(['Release changelog']);
      applyQueueNotification(st, { queue });
      expect(takeReadyThreads(st, true)).toEqual([]);
    });

    it('never opens a thread another window asked for, or one that was refused', async () => {
      const st = createChatQueueState();
      replies.push({ ok: false, error: { message: 'This folder is not in git.' } });
      expect(await askForThread(st, target, { itemId: 'a' }, () => target)).toBe(false);
      expect(st.queueError).toBe('This folder is not in git.');
      applyQueueNotification(st, { queue: { items: [moving('a', 'x', true), moving('b', 'y', true)] } });
      expect(takeReadyThreads(st)).toEqual([]);
    });
  });

  it('applies an answer for the chat it is still on, and shows a refusal', async () => {
    const st = createChatQueueState();
    const target: ChatQueueTarget = { kind: 'process', processId: 'p1', sessionManagerId: 'sm' };
    replies.push({ ok: true, value: { queue: { items: [item('a', 'queued one')] } } });
    expect(await runQueueOp(st, target, { op: 'add', text: 'queued one' }, () => target)).toBe(true);
    expect(st.queue.items[0].text).toBe('queued one');
    expect(calls[0]).toEqual({ method: 'process:queue', payload: { processId: 'p1', sessionManagerId: 'sm', op: 'add', text: 'queued one' } });

    replies.push({ ok: false, error: { message: 'That prompt is no longer in the queue.' } });
    expect(await runQueueOp(st, target, { op: 'remove', itemId: 'zz' }, () => target)).toBe(false);
    expect(st.queueError).toBe('That prompt is no longer in the queue.');
  });

  it('ignores an answer that lands after the chat became another one', async () => {
    const st = createChatQueueState();
    replies.push({ ok: true, value: { queue: { items: [item('a', 'x')] } } });
    await runQueueOp(st, { kind: 'process', processId: 'old' }, { op: 'add', text: 'x' },
      () => ({ kind: 'process', processId: 'new' }));
    expect(st.queue.items).toEqual([]);
  });
});
