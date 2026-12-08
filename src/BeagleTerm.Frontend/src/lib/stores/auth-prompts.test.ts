import { describe, it, expect, vi, beforeEach } from 'vitest';

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));

import { authPromptStore } from './auth-prompts.svelte';
import { notificationStore } from './notifications.svelte';
import { serverReplacePromptStore } from './server-replace-prompt.svelte';
import { overlayForIframeRequest, subscribeIframeRouting, type IframeOverlay } from './iframe-routing';
import type { Desktop } from '$lib/types/desktop';

function emit(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

describe('authPromptStore', () => {
  let unsubs: (() => void)[] = [];
  beforeEach(() => {
    unsubs.forEach((u) => u());
    handlers.clear();
    mockSend.mockClear();
    authPromptStore.reset();
    unsubs = authPromptStore.subscribe();
  });

  it('raises the credential the backend asks for, and answers it', () => {
    emit('auth:required', { requestId: 'r1', prompt: 'Password for andy@box' });
    expect(authPromptStore.credential).toEqual({ requestId: 'r1', prompt: 'Password for andy@box' });

    authPromptStore.respond('r1', 'hunter2');
    expect(mockSend).toHaveBeenCalledWith('auth:response', { requestId: 'r1', credential: 'hunter2' });
    expect(authPromptStore.credential).toBeNull();
  });

  it('keeps the host the backend names on the question (B7)', () => {
    emit('auth:required', { requestId: 'r3', prompt: 'Password', connectionKey: 'u@devbox:2232', hostLabel: 'devbox' });
    expect(authPromptStore.credential).toEqual({
      requestId: 'r3', prompt: 'Password', connectionKey: 'u@devbox:2232', hostLabel: 'devbox'
    });
    authPromptStore.cancel('r3');
    // A raw ssh:// PTY has no connection key: null is "none", not a key.
    emit('auth:required', { requestId: 'r4', prompt: 'Password', connectionKey: null, hostLabel: 'devbox' });
    expect(authPromptStore.credential).toEqual({ requestId: 'r4', prompt: 'Password', hostLabel: 'devbox' });
    authPromptStore.cancel('r4');
  });

  it('queues a second credential behind the first instead of overwriting it (B7)', () => {
    emit('auth:required', { requestId: 'a', prompt: 'Password for devbox', connectionKey: 'u@devbox:22' });
    emit('auth:required', { requestId: 'b', prompt: 'Password for staging', connectionKey: 'u@staging:22' });
    expect(authPromptStore.credentials.map((c) => c.requestId)).toEqual(['a', 'b']);
    expect(authPromptStore.credential?.requestId).toBe('a');
    authPromptStore.respond('a', 'x');
    expect(authPromptStore.credential?.requestId).toBe('b');
    // A re-raised request (a resync) keeps its place.
    emit('auth:required', { requestId: 'b', prompt: 'Password for staging (again)' });
    expect(authPromptStore.credentials).toHaveLength(1);
    authPromptStore.cancel('b');
    expect(authPromptStore.credential).toBeNull();
  });

  it('a cancel answers the request and takes the dialog down', () => {
    emit('auth:required', { requestId: 'r2', prompt: 'Passphrase' });
    authPromptStore.cancel('r2');
    expect(mockSend).toHaveBeenCalledWith('auth:cancel', { requestId: 'r2' });
    expect(authPromptStore.credential).toBeNull();
  });

  it('resync asks the backend to re-raise questions a previous page left open', () => {
    authPromptStore.resync();
    expect(mockSend).toHaveBeenCalledWith('auth:resync', {});
  });
});

describe('iframe routing', () => {
  const desktops = [
    { id: 'd1', processes: [{ id: 'p1', type: 'pty', sessionId: 'pty-1' }] },
    { id: 'd2', processes: [] }
  ] as unknown as Desktop[];

  function overlays() {
    const d1: IframeOverlay = { iframeState: null };
    const d2: IframeOverlay = { iframeState: null };
    return { d1, d2, set: { overlayStates: new Map([['d1', d1], ['d2', d2]]), activeOverlay: d2 } };
  }

  it('shows a page on the overlay of the desktop whose PTY asked, else on the active one', () => {
    const o = overlays();
    expect(overlayForIframeRequest(desktops, o.set, 'pty-1')).toBe(o.d1);
    expect(overlayForIframeRequest(desktops, o.set, 'pty-unknown')).toBe(o.d2);
  });

  it('request and release go to the right overlay', () => {
    handlers.clear();
    const o = overlays();
    const unsubs = subscribeIframeRouting(() => desktops, o.set);
    const request = { sessionId: 'pty-1', url: 'http://localhost:3000' };
    emit('pty:iframe:request', request);
    expect(o.d1.iframeState).toEqual(request);
    expect(o.d2.iframeState).toBeNull();

    emit('pty:iframe:release', { sessionId: 'pty-1' });
    expect(o.d1.iframeState).toBeNull();
    unsubs.forEach((u) => u());
  });

});

describe('an expired replace question', () => {
  let unsubs: (() => void)[] = [];
  beforeEach(() => {
    unsubs.forEach((u) => u());
    handlers.clear();
    authPromptStore.reset();
    unsubs = authPromptStore.subscribe();
  });

  it('files an expired replace question once per host in the history, with no toast', () => {
    notificationStore.dismissAll();
    const toast = vi.spyOn(notificationStore, 'showToast');
    for (const id of ['x1', 'x2', 'x3']) {
      emit('auth:confirm-required', { requestId: id, connectionKey: 'wsl://Ubuntu', localVersion: 'b', remoteVersion: 'a' });
      emit('auth:confirm-expired', { requestId: id, connectionKey: 'wsl://Ubuntu' });
    }
    expect(toast).not.toHaveBeenCalled();
    const rows = notificationStore.notifications.filter((n) => n.title === 'Session server left running');
    expect(rows).toHaveLength(1);
    expect(rows[0].dedupeKey).toBe('server-replace-expired:wsl://Ubuntu');
    expect(rows[0].scope).toBe('host');
    expect(rows[0].repeatCount ?? 1).toBeGreaterThan(1);
    expect(serverReplacePromptStore.expiredNotice).toBeNull();
    toast.mockRestore();
  });
});
