import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const { mockSend } = vi.hoisted(() => ({ mockSend: vi.fn() }));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args)
}));

import { serverReplacePromptStore } from './server-replace-prompt.svelte';

const basePrompt = {
  requestId: 'req-1',
  connectionKey: 'wsl://Ubuntu-24.04',
  localVersion: 'abc123',
  remoteVersion: 'def456',
  prompt: 'Replace it?'
};

describe('serverReplacePromptStore', () => {
  beforeEach(() => {
    mockSend.mockClear();
    serverReplacePromptStore.reset();
  });

  it('shows the prompt from an auth:confirm-required payload', () => {
    serverReplacePromptStore.request(basePrompt);
    // `question` and `timeoutMs` are normalized in, so the stored prompt is the payload plus the
    // two decisions the store makes for a host that did not send them.
    expect(serverReplacePromptStore.current).toEqual({
      ...basePrompt,
      question: 'VersionMismatch',
      timeoutMs: 60_000,
      deadline: expect.any(Number)
    });
  });

  it('an upgrade-impact question keeps what would be cut off, the recommendation and why it is not live', () => {
    serverReplacePromptStore.request({
      ...basePrompt,
      question: 'UpgradeImpact',
      impact: ['2 /claude chats would restart with --resume', 7, ''] as unknown as string[],
      recommend: 'later',
      detail: 'it cannot be upgraded live: too old'
    });
    const p = serverReplacePromptStore.current!;
    expect(p.question).toBe('UpgradeImpact');
    expect(p.impact).toEqual(['2 /claude chats would restart with --resume']);
    expect(p.recommend).toBe('later');
    expect(p.detail).toBe('it cannot be upgraded live: too old');
  });

  it('keeps the host label the backend names on the question (B7)', () => {
    serverReplacePromptStore.request({ ...basePrompt, hostLabel: 'Ubuntu-24.04' });
    expect(serverReplacePromptStore.current?.hostLabel).toBe('Ubuntu-24.04');
  });

  it('fills in defaults for a payload missing optional fields', () => {
    serverReplacePromptStore.request({ requestId: 'req-2' });
    const current = serverReplacePromptStore.current!;
    expect(current.requestId).toBe('req-2');
    expect(current.connectionKey).toBe('');
    expect(current.prompt).not.toBe('');
  });

  it('drops a payload with no requestId — it could never be answered', () => {
    serverReplacePromptStore.request({ connectionKey: 'wsl://x' });
    serverReplacePromptStore.request(null);
    expect(serverReplacePromptStore.current).toBeNull();
  });

  it('replies yes on replace', () => {
    serverReplacePromptStore.request(basePrompt);
    serverReplacePromptStore.replace();
    expect(mockSend).toHaveBeenCalledWith('auth:response', { requestId: 'req-1', credential: 'yes' });
    expect(serverReplacePromptStore.current).toBeNull();
  });

  it('replies no on keep', () => {
    serverReplacePromptStore.request(basePrompt);
    serverReplacePromptStore.keep();
    expect(mockSend).toHaveBeenCalledWith('auth:response', { requestId: 'req-1', credential: 'no' });
    expect(serverReplacePromptStore.current).toBeNull();
  });

  it('cancels on dismiss', () => {
    serverReplacePromptStore.request(basePrompt);
    serverReplacePromptStore.dismiss();
    expect(mockSend).toHaveBeenCalledWith('auth:cancel', { requestId: 'req-1' });
    expect(serverReplacePromptStore.current).toBeNull();
  });

  it('sends nothing when there is no prompt on screen', () => {
    serverReplacePromptStore.replace();
    serverReplacePromptStore.keep();
    serverReplacePromptStore.dismiss();
    expect(mockSend).not.toHaveBeenCalled();
  });

  it('queues a second question instead of dropping it into a timeout', () => {
    serverReplacePromptStore.request(basePrompt);
    serverReplacePromptStore.request({ ...basePrompt, requestId: 'req-2', connectionKey: 'ssh://host' });
    expect(serverReplacePromptStore.pendingCount).toBe(2);
    expect(serverReplacePromptStore.current?.requestId).toBe('req-1');

    serverReplacePromptStore.keep();
    expect(serverReplacePromptStore.current?.requestId).toBe('req-2');

    serverReplacePromptStore.replace();
    expect(mockSend).toHaveBeenNthCalledWith(1, 'auth:response', { requestId: 'req-1', credential: 'no' });
    expect(mockSend).toHaveBeenNthCalledWith(2, 'auth:response', { requestId: 'req-2', credential: 'yes' });
    expect(serverReplacePromptStore.current).toBeNull();
  });

  /**
   * The backend now says WHICH question it is asking. The two are different decisions — an
   * upgrade versus "we could not read what is running there" — and the dialog words them
   * differently, so the store has to carry it. A host that does not send it means the case that
   * was the only one before.
   */
  it('carries the question the backend asked', () => {
    serverReplacePromptStore.request({ ...basePrompt, question: 'UnrecognizedHealth' });
    expect(serverReplacePromptStore.current?.question).toBe('UnrecognizedHealth');
  });

  it('defaults to a version mismatch when the host does not say', () => {
    serverReplacePromptStore.request(basePrompt);
    expect(serverReplacePromptStore.current?.question).toBe('VersionMismatch');
  });

  it('ignores a duplicate of the question already queued', () => {
    serverReplacePromptStore.request(basePrompt);
    serverReplacePromptStore.request(basePrompt);
    expect(serverReplacePromptStore.pendingCount).toBe(1);
  });

  /**
   * The dialog counts down from the BACKEND's budget. It shipped counting down from the credential
   * prompt's 180s, copied from the password dialog, while `ConfirmReplaceAsync` gave up at 60s and
   * dropped the requestId — so from t=60s the dialog was still on screen and still clickable,
   * answering into a request nobody was listening for.
   */
  it('carries the backend timeout the dialog must count down from', () => {
    serverReplacePromptStore.request({ ...basePrompt, timeoutMs: 45_000 });
    expect(serverReplacePromptStore.current?.timeoutMs).toBe(45_000);
  });

  it('falls back to the connect budget when the host sends no timeout', () => {
    // Erring long is what produced the silent no-op, so the default is the backend's figure and
    // not the credential dialog's.
    serverReplacePromptStore.request(basePrompt);
    expect(serverReplacePromptStore.current?.timeoutMs).toBe(60_000);
  });

  it('carries the unreachable-relay question', () => {
    serverReplacePromptStore.request({ ...basePrompt, question: 'UnreachableRelay' });
    expect(serverReplacePromptStore.current?.question).toBe('UnreachableRelay');
  });

  it('dismisses the current dialog on auth:confirm-expired and says why', () => {
    serverReplacePromptStore.request(basePrompt);
    serverReplacePromptStore.expire({ requestId: 'req-1', connectionKey: 'wsl://Ubuntu-24.04' });

    expect(serverReplacePromptStore.current).toBeNull();
    expect(serverReplacePromptStore.expiredNotice).toContain('reconnect to be asked again');
    // Not the user's "keep": it says nobody answered, and where the way out is.
    expect(serverReplacePromptStore.expiredNotice).toContain('Nobody answered');
    expect(serverReplacePromptStore.expiredNotice).toContain('Replace now');
    // Nothing is sent back: the backend already dropped the requestId, so a cancel would be noise.
    expect(mockSend).not.toHaveBeenCalled();
  });

  it('advances the queue when the question on screen expires', () => {
    serverReplacePromptStore.request(basePrompt);
    serverReplacePromptStore.request({ ...basePrompt, requestId: 'req-2' });

    serverReplacePromptStore.expire({ requestId: 'req-1' });

    expect(serverReplacePromptStore.current?.requestId).toBe('req-2');
    serverReplacePromptStore.replace();
    expect(mockSend).toHaveBeenCalledWith('auth:response', { requestId: 'req-2', credential: 'yes' });
  });

  it('expires a queued question that is not the one on screen', () => {
    // A queued question can time out while an earlier one is still being answered. Leaving it in
    // would put a dialog up whose buttons answer a request nobody is listening for.
    serverReplacePromptStore.request(basePrompt);
    serverReplacePromptStore.request({ ...basePrompt, requestId: 'req-2' });

    serverReplacePromptStore.expire({ requestId: 'req-2' });

    expect(serverReplacePromptStore.current?.requestId).toBe('req-1');
    expect(serverReplacePromptStore.pendingCount).toBe(1);
  });

  it('sends nothing for a requestId that has already expired', () => {
    serverReplacePromptStore.request(basePrompt);
    serverReplacePromptStore.expire({ requestId: 'req-1' });

    serverReplacePromptStore.replace();
    serverReplacePromptStore.keep();
    serverReplacePromptStore.dismiss();

    expect(mockSend).not.toHaveBeenCalled();
  });

  it('ignores an expiry for a requestId it never had', () => {
    serverReplacePromptStore.request(basePrompt);
    serverReplacePromptStore.expire({ requestId: 'never-asked' });
    serverReplacePromptStore.expire(null);

    expect(serverReplacePromptStore.current?.requestId).toBe('req-1');
    expect(serverReplacePromptStore.expiredNotice).toBeNull();
  });

  it('clears the expiry notice once it has been shown', () => {
    serverReplacePromptStore.request(basePrompt);
    serverReplacePromptStore.expire({ requestId: 'req-1' });
    serverReplacePromptStore.clearExpiredNotice();
    expect(serverReplacePromptStore.expiredNotice).toBeNull();
  });

  describe('several hosts asking at once (a restart with sessions on each)', () => {
    // A stopped Date: each deadline is stamped at request time and compared with "now" later, so a
    // runner stalled past the 60s timeout in between would fail the comparison, not the store.
    beforeEach(() => {
      vi.useFakeTimers({ toFake: ['Date'] });
      serverReplacePromptStore.request(basePrompt);
      serverReplacePromptStore.request({ ...basePrompt, requestId: 'req-2', connectionKey: 'testuser@host:22' });
      serverReplacePromptStore.request({ ...basePrompt, requestId: 'req-3', connectionKey: 'wsl://other' });
    });
    afterEach(() => { vi.useRealTimers(); });

    it('exposes every question, oldest first, each with the backend deadline', () => {
      const before = Date.now();
      expect(serverReplacePromptStore.pending.map((p) => p.requestId)).toEqual(['req-1', 'req-2', 'req-3']);
      for (const p of serverReplacePromptStore.pending) {
        expect(p.deadline).toBeGreaterThan(before);
        expect(p.deadline).toBeLessThanOrEqual(before + p.timeoutMs);
      }
    });

    it('answers one question wherever it is, leaving the others', () => {
      serverReplacePromptStore.answerOne('req-2', 'yes');
      expect(mockSend).toHaveBeenCalledExactlyOnceWith('auth:response', { requestId: 'req-2', credential: 'yes' });
      expect(serverReplacePromptStore.pending.map((p) => p.requestId)).toEqual(['req-1', 'req-3']);
    });

    it('answers every question the same way', () => {
      serverReplacePromptStore.answerAll('no');
      expect(mockSend.mock.calls).toEqual([
        ['auth:response', { requestId: 'req-1', credential: 'no' }],
        ['auth:response', { requestId: 'req-2', credential: 'no' }],
        ['auth:response', { requestId: 'req-3', credential: 'no' }]
      ]);
      expect(serverReplacePromptStore.pending).toHaveLength(0);
    });

    it('cancels one question whose countdown ran out, and every question on dismiss', () => {
      serverReplacePromptStore.dismissOne('req-1');
      expect(mockSend).toHaveBeenCalledExactlyOnceWith('auth:cancel', { requestId: 'req-1' });
      serverReplacePromptStore.dismissAll();
      expect(mockSend).toHaveBeenCalledWith('auth:cancel', { requestId: 'req-2' });
      expect(mockSend).toHaveBeenCalledWith('auth:cancel', { requestId: 'req-3' });
      expect(serverReplacePromptStore.pending).toHaveLength(0);
    });

    it('sends nothing for an id that is no longer pending', () => {
      serverReplacePromptStore.expire({ requestId: 'req-3' });
      serverReplacePromptStore.answerOne('req-3', 'yes');
      serverReplacePromptStore.dismissOne('req-3');
      expect(mockSend).not.toHaveBeenCalled();
    });
  });

  describe('putting the dialog off (spec v11 §3.6)', () => {
    beforeEach(() => {
      serverReplacePromptStore.reset();
      mockSend.mockClear();
    });

    it('Decide later closes the dialog without refusing, and Show dialog brings it back', () => {
      serverReplacePromptStore.request({ requestId: 'q1', connectionKey: 'u@staging:22' });
      expect(serverReplacePromptStore.dialogOpen).toBe(true);
      serverReplacePromptStore.putOff();
      expect(serverReplacePromptStore.dialogOpen).toBe(false);
      expect(serverReplacePromptStore.pending).toHaveLength(1);
      expect(mockSend).not.toHaveBeenCalled();
      serverReplacePromptStore.showDialog();
      expect(serverReplacePromptStore.dialogOpen).toBe(true);
    });

    it('a new question reopens a put-off dialog', () => {
      serverReplacePromptStore.request({ requestId: 'q1', connectionKey: 'a' });
      serverReplacePromptStore.putOff();
      serverReplacePromptStore.request({ requestId: 'q2', connectionKey: 'b' });
      expect(serverReplacePromptStore.dialogOpen).toBe(true);
    });
  });
});
