import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const handlers = new Map<string, Set<(payload: unknown) => void>>();

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));

import { send } from '$lib/stores/messages';
import { runAiCommand } from './ai-command';

const mockSend = send as ReturnType<typeof vi.fn>;

function emit(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

function listenerCount(): number {
  let n = 0;
  for (const set of handlers.values()) n += set.size;
  return n;
}

function start() {
  const updates: Array<{ content: string; done: boolean }> = [];
  const run = runAiCommand({
    prompt: 'explain this',
    sessionManagerId: 'sm-1',
    onUpdate: (content, done) => updates.push({ content, done }),
    createSilenceMs: 1_000,
    lateCreatedGraceMs: 5_000
  });
  const create = mockSend.mock.calls.find((c: unknown[]) => c[0] === 'copilot:create')![1] as {
    correlationId: string; sessionManagerId: string; ephemeral?: boolean;
  };
  return { run, updates, correlationId: create.correlationId, create };
}

function closes(): string[] {
  return mockSend.mock.calls
    .filter((c: unknown[]) => c[0] === 'copilot:close')
    .map((c: unknown[]) => (c[1] as { sessionId: string }).sessionId);
}

describe('runAiCommand', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    vi.useFakeTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it('an answer that goes silent ends on its own, keeps what arrived, and closes the session', () => {
    const updates: Array<{ content: string; done: boolean }> = [];
    runAiCommand({
      prompt: 'explain this', sessionManagerId: 'sm-1',
      onUpdate: (content, done) => updates.push({ content, done }),
      createSilenceMs: 1_000, streamSilenceMs: 3_000, lateCreatedGraceMs: 5_000
    });
    const { correlationId } = mockSend.mock.calls.find((c: unknown[]) => c[0] === 'copilot:create')![1] as { correlationId: string };
    emit('copilot:created', { sessionId: 'cp-s', correlationId });
    vi.advanceTimersByTime(2_000);
    emit('copilot:delta', { sessionId: 'cp-s', content: 'part' });
    // Output restarts the budget: 2s after the delta is still inside it.
    vi.advanceTimersByTime(2_000);
    expect(updates.at(-1)!.done).toBe(false);

    vi.advanceTimersByTime(1_500);
    expect(updates.at(-1)).toEqual({ content: 'part\n\n[No output for 3s — stopped]', done: true });
    expect(closes()).toEqual(['cp-s']);
    expect(listenerCount()).toBe(0);
  });

  it('an answer that finishes leaves no silence timer behind', () => {
    const updates: Array<{ content: string; done: boolean }> = [];
    runAiCommand({
      prompt: 'p', onUpdate: (content, done) => updates.push({ content, done }),
      createSilenceMs: 1_000, streamSilenceMs: 3_000
    });
    const { correlationId } = mockSend.mock.calls.find((c: unknown[]) => c[0] === 'copilot:create')![1] as { correlationId: string };
    emit('copilot:created', { sessionId: 'cp-f', correlationId });
    emit('copilot:delta', { sessionId: 'cp-f', content: 'done' });
    emit('copilot:idle', { sessionId: 'cp-f' });
    const count = updates.length;
    vi.advanceTimersByTime(10_000);
    expect(updates.length).toBe(count);
    expect(updates.at(-1)).toEqual({ content: 'done', done: true });
  });

  it('creates an ephemeral session, so a reload mid-answer kills it instead of leaking it', () => {
    const { create } = start();
    // Nothing records or restores an /ai session: without this the daemon only DETACHED it on a
    // client disconnect, and every interrupted /ai leaked one SDK session until it restarted.
    expect(create.ephemeral).toBe(true);
  });

  it('creates on the given session manager and streams the answer by session id', () => {
    const { updates, correlationId, create } = start();
    expect(create.sessionManagerId).toBe('sm-1');

    emit('copilot:created', { sessionId: 'cp-1', correlationId });
    emit('copilot:delta', { sessionId: 'cp-other', content: 'not ours' });
    emit('copilot:delta', { sessionId: 'cp-1', content: 'hello' });
    emit('copilot:idle', { sessionId: 'cp-1' });

    expect(updates).toEqual([{ content: 'hello', done: false }, { content: 'hello', done: true }]);
    expect(closes()).toEqual(['cp-1']);
    expect(listenerCount()).toBe(0);
  });

  it('ignores another request\'s copilot:error before its session is named', () => {
    const { updates, correlationId } = start();

    // Restore's copilot:list failing, another chat's input failing, an id-less error.
    emit('copilot:error', { correlationId: 'someone-else', error: 'list failed' });
    emit('copilot:error', { sessionId: 'cp-other', error: 'send failed' });
    emit('copilot:error', { error: 'no ids at all' });
    expect(updates).toEqual([]);

    emit('copilot:created', { sessionId: 'cp-1', correlationId });
    emit('copilot:delta', { sessionId: 'cp-1', content: 'still ours' });
    expect(updates).toEqual([{ content: 'still ours', done: false }]);
  });

  it('fails on its OWN error, matched by correlation before the session is named', () => {
    const { updates, correlationId } = start();
    emit('copilot:error', { correlationId, error: 'Failed to create Copilot session' });
    expect(updates).toEqual([{ content: 'Error: Failed to create Copilot session', done: true }]);
  });

  it('ends on a bridge failure for its own create', () => {
    const { updates, correlationId } = start();
    emit('copilot:bridgeFailed', { correlationId: 'not-ours', reason: 'x' });
    expect(updates).toEqual([]);
    emit('copilot:bridgeFailed', { correlationId, provider: 'copilot', reason: 'host unreachable' });
    expect(updates).toEqual([{ content: "Error: could not reach the agent's host: host unreachable", done: true }]);
  });

  it('ends on silence instead of running forever, and still closes a session created afterwards', () => {
    const { updates, correlationId } = start();

    vi.advanceTimersByTime(1_000);
    expect(updates).toHaveLength(1);
    expect(updates[0].done).toBe(true);
    expect(updates[0].content).toMatch(/did not answer/);

    emit('copilot:created', { sessionId: 'cp-late', correlationId });
    expect(closes()).toEqual(['cp-late']);
    expect(listenerCount()).toBe(0);
  });

  it('a progress tick keeps a slow create alive', () => {
    const { updates, correlationId } = start();
    vi.advanceTimersByTime(800);
    emit('rpc:progress', { correlationId });
    vi.advanceTimersByTime(800);
    expect(updates).toEqual([]);
  });

  it('Stop before the session is named closes it when it arrives; after, closes it at once', () => {
    const first = start();
    first.run.stop();
    expect(first.updates).toEqual([{ content: '[Stopped]', done: true }]);
    emit('copilot:created', { sessionId: 'cp-a', correlationId: first.correlationId });
    expect(closes()).toEqual(['cp-a']);

    mockSend.mockClear();
    const second = start();
    emit('copilot:created', { sessionId: 'cp-b', correlationId: second.correlationId });
    emit('copilot:delta', { sessionId: 'cp-b', content: 'partial' });
    second.run.stop();
    expect(second.updates.at(-1)).toEqual({ content: 'partial\n\n[Stopped]', done: true });
    expect(closes()).toEqual(['cp-b']);
  });

  it('stops listening for a late create after the grace period', () => {
    const { run } = start();
    run.stop();
    vi.advanceTimersByTime(5_000);
    expect(listenerCount()).toBe(0);
  });

  it('an exited agent ends the block without a close, keeping what it said', () => {
    const { updates, correlationId } = start();
    emit('copilot:created', { sessionId: 'cp-1', correlationId });
    emit('copilot:delta', { sessionId: 'cp-1', content: 'partial' });
    emit('copilot:exited', { sessionId: 'cp-1' });
    expect(updates.at(-1)).toEqual({ content: 'partial', done: true });
    expect(closes()).toEqual([]);
  });
});
