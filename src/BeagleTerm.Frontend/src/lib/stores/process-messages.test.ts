import { describe, it, expect, beforeEach, vi } from 'vitest';

const mockTryRequest = vi.hoisted(() => vi.fn());
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => mockTryRequest(...a) }));

import { processMessages } from './process-messages.svelte';

const push = (unread?: number, extra: Record<string, unknown> = {}) =>
  processMessages.activity({ processId: 'p2', sessionManagerId: 'sm', ...(unread === undefined ? {} : { mail: { unread } }), ...extra });
const reply = (unread: number, ids: string[] = []) => ({
  ok: true,
  value: { unread, messages: ids.map((messageId) => ({ messageId, text: `t ${messageId}`, from: { paneId: '%1', name: 'lead' }, sentAt: '2026-12-01T00:00:00Z' })) }
});
const settle = async () => { for (let i = 0; i < 6; i++) await Promise.resolve(); };

describe('unread messages: the daemon counts, the window shows', () => {
  beforeEach(() => {
    processMessages.reset();
    mockTryRequest.mockReset();
  });

  it('shows what the daemon says, up and down, and asks nothing', () => {
    expect(processMessages.unread('p2')).toBe(0);
    push(3);
    expect(processMessages.unread('p2')).toBe(3);
    push(0);
    expect(processMessages.unread('p2')).toBe(0);
    processMessages.arrived({ toProcessId: 'p2', mode: 'mailbox' });
    expect(mockTryRequest).not.toHaveBeenCalled();
    expect(processMessages.unread('p2')).toBe(0);
  });

  it('sums the terminals one row stands for, each once', () => {
    push(2);
    processMessages.activity({ processId: 'p3', mail: { unread: 1 } });
    expect(processMessages.unread(['p2', 'p3', 'p2', null, undefined])).toBe(3);
  });

  it('is right after a reload from the listing, unless a push has said something newer', () => {
    const asked = processMessages.mark();
    processMessages.listed({ processId: 'p2', mail: { unread: 4 } }, 'sm', asked);
    expect(processMessages.unread('p2')).toBe(4);
    const late = processMessages.mark();
    push(1);
    processMessages.listed({ processId: 'p2', mail: { unread: 4 } }, 'sm', late);
    expect(processMessages.unread('p2')).toBe(1);
  });

  it('forgets a process that exited or is gone', () => {
    push(2);
    processMessages.exited('p2');
    expect(processMessages.unread('p2')).toBe(0);
    push(2);
    push(undefined, { gone: true });
    expect(processMessages.unread('p2')).toBe(0);
  });

  it('loads what waits through its host, and corrects the count from the answer', async () => {
    push(2);
    mockTryRequest.mockResolvedValueOnce(reply(1, ['m2']));
    const got = await processMessages.load('p2');
    expect(mockTryRequest).toHaveBeenCalledWith('process:messages', { processId: 'p2', sessionManagerId: 'sm' });
    expect(got).toMatchObject({ ok: true, messages: [{ messageId: 'm2', from: 'lead', alert: false }] });
    expect(processMessages.unread('p2')).toBe(1);
  });

  it('a push that lands while it loads wins over the older answer', async () => {
    push(1);
    let answer!: (v: unknown) => void;
    mockTryRequest.mockReturnValueOnce(new Promise((r) => (answer = r)));
    const loading = processMessages.load('p2');
    push(0);
    answer(reply(1, ['m1']));
    await loading;
    expect(processMessages.unread('p2')).toBe(0);
  });

  describe('a host whose daemon predates the count', () => {
    it('is asked when a message arrives, and again when the terminal does something', async () => {
      mockTryRequest.mockResolvedValueOnce(reply(1, ['m1']));
      processMessages.arrived({ toProcessId: 'p2', mode: 'mailbox', sessionId: 'sm' });
      await settle();
      expect(processMessages.unread('p2')).toBe(1);

      mockTryRequest.mockResolvedValueOnce(reply(0));
      push(undefined, { state: 'working' });
      await settle();
      expect(processMessages.unread('p2')).toBe(0);

      // Nothing waits: its activity asks nothing more.
      push(undefined, { state: 'idle' });
      expect(mockTryRequest).toHaveBeenCalledTimes(2);
    });

    it('never counts a typed message, nor an arrival it could not confirm', async () => {
      processMessages.arrived({ toProcessId: 'p2', mode: 'typed' });
      expect(mockTryRequest).not.toHaveBeenCalled();
      mockTryRequest.mockResolvedValueOnce({ ok: false, error: new Error('unsupported') });
      processMessages.arrived({ toProcessId: 'p2', mode: 'mailbox' });
      await settle();
      expect(processMessages.unread('p2')).toBe(0);
    });
  });
});
