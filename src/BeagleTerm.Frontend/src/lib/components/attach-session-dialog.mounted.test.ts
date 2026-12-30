// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL dialog; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { handlers, mockSend, mockAdopt, mockAdoptPty } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  mockAdopt: vi.fn(),
  mockAdoptPty: vi.fn()
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    sessionManagers: new Map([['sm-1', { state: 'connected', connectionKind: 'ssh', hostLabel: 'box' }]]),
    getSessionManager: () => ({ hostLabel: 'box' })
  }
}));
vi.mock('$lib/stores/connection.svelte', () => ({ remoteConnectionKey: () => 'u@box:22' }));
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: {
    activeDesktopId: 'd1',
    adoptAttachedSession: (...a: unknown[]) => mockAdopt(...a),
    adoptAttachedPty: (...a: unknown[]) => mockAdoptPty(...a)
  }
}));

import { mount, unmount, tick } from 'svelte';
import AttachSessionDialog from './AttachSessionDialog.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function deliver(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

function sentOf(type: string): Record<string, any>[] {
  return mockSend.mock.calls.filter((c) => c[0] === type).map((c) => c[1]);
}

async function settle() {
  for (let i = 0; i < 4; i++) { await tick(); await Promise.resolve(); }
}

/** Mounts the dialog and walks it to the session list of the one remote, with one session. */
async function openSessionList(onClose = vi.fn()) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(AttachSessionDialog as never, { target: host, props: { onClose } }) as Record<string, unknown>;
  await settle();
  (host.querySelector('.item-btn') as HTMLButtonElement).click();
  await settle();
  deliver('connection:sessions', {
    connectionKey: 'u@box:22',
    sessions: [{ sessionId: 'remote-1', type: 'pty', name: 'htop', cwd: '/' }]
  });
  await settle();
  return { el: host, onClose };
}

async function pickSession(el: HTMLElement) {
  (el.querySelector('.item-btn') as HTMLButtonElement).click();
  await settle();
  const attach = sentOf('connection:attach').at(-1)!;
  expect(attach).toMatchObject({ connectionKey: 'u@box:22', sessionId: 'remote-1', desktopId: 'd1', sessionType: 'pty' });
  expect(typeof attach.correlationId).toBe('string');
  return attach.correlationId as string;
}

beforeEach(() => vi.useFakeTimers());

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
  handlers.clear();
  mockSend.mockReset();
  mockAdopt.mockReset();
  mockAdopt.mockResolvedValue({ processId: 'p' });
  mockAdoptPty.mockReset();
  vi.useRealTimers();
});

describe('attaching a remote session waits for the answer', () => {
  it('stays open while attaching and closes once the session is created', async () => {
    const { el, onClose } = await openSessionList();
    const correlationId = await pickSession(el);

    expect(onClose).not.toHaveBeenCalled();
    expect(el.querySelector('[data-testid="attach-pending"]')).toBeTruthy();

    // Another window's attach is not ours.
    deliver('pty:created', { correlationId: 'someone-else', sessionId: 'pty-x' });
    await settle();
    expect(onClose).not.toHaveBeenCalled();

    deliver('pty:created', { correlationId, sessionId: 'pty-local-1' });
    await settle();
    expect(onClose).toHaveBeenCalledOnce();
    // The terminal becomes a tile in the window that asked — from its own reply.
    expect(mockAdoptPty).toHaveBeenCalledWith(expect.objectContaining({ correlationId, sessionId: 'pty-local-1' }));
    expect(mockAdoptPty).not.toHaveBeenCalledWith(expect.objectContaining({ sessionId: 'pty-x' }));
  });

  it('shows connection:attach:error in the dialog, and Retry sends the attach again', async () => {
    const { el, onClose } = await openSessionList();
    const correlationId = await pickSession(el);

    deliver('connection:attach:error', { correlationId, connectionKey: 'u@box:22', sessionId: 'remote-1', error: 'Not connected' });
    await settle();

    expect(onClose).not.toHaveBeenCalled();
    expect(el.querySelector('[data-testid="attach-error"]')?.textContent).toContain('Not connected');

    (el.querySelector('[data-testid="attach-retry"]') as HTMLButtonElement).click();
    await settle();
    const retryId = sentOf('connection:attach').at(-1)!.correlationId;
    expect(sentOf('connection:attach')).toHaveLength(2);
    expect(retryId).not.toBe(correlationId);

    deliver('session:created', { correlationId: retryId, sessionId: 'remote-1', type: 'ps' });
    await settle();
    expect(onClose).toHaveBeenCalledOnce();
    // The tab is opened by the window that asked, from its own reply — not by every window's bus.
    expect(mockAdopt).toHaveBeenCalledWith(expect.objectContaining({ correlationId: retryId, sessionId: 'remote-1' }));
  });

  it('says a session held by another window is in use, and Take over resends naming that holder', async () => {
    mockAdopt.mockResolvedValue({ processId: 'p-adopted' });
    const { el, onClose } = await openSessionList();
    const correlationId = await pickSession(el);
    expect(sentOf('connection:attach')[0]).not.toHaveProperty('takeover');

    deliver('connection:attach:error', {
      correlationId, connectionKey: 'u@box:22', sessionId: 'remote-1',
      error: 'Session manager is owned by a different client', code: 'held-elsewhere', holderClientId: 'other-gui'
    });
    await settle();

    expect(onClose).not.toHaveBeenCalled();
    expect(el.querySelector('[data-testid="attach-error"]')?.textContent).toContain('Another window is using this session');
    (el.querySelector('[data-testid="attach-takeover"]') as HTMLButtonElement).click();
    await settle();

    const takeover = sentOf('connection:attach').at(-1)!;
    expect(sentOf('connection:attach')).toHaveLength(2);
    expect(takeover).toMatchObject({ sessionId: 'remote-1', takeover: 'other-gui' });

    deliver('session:created', { correlationId: takeover.correlationId, sessionId: 'remote-1', sessionKey: 'k', type: 'ps' });
    await settle();
    expect(onClose).toHaveBeenCalledOnce();
  });

  it('offers no Take over for an ordinary failure', async () => {
    const { el } = await openSessionList();
    const correlationId = await pickSession(el);
    deliver('connection:attach:error', { correlationId, error: 'Session manager not found' });
    await settle();
    expect(el.querySelector('[data-testid="attach-error"]')?.textContent).toContain('Session manager not found');
    expect(el.querySelector('[data-testid="attach-takeover"]')).toBeNull();
  });

  it('stays open with an error when the reply cannot be adopted, instead of opening a fresh shell', async () => {
    mockAdopt.mockResolvedValue({ refused: 'The host did not identify the session to attach.' });
    const { el, onClose } = await openSessionList();
    const correlationId = await pickSession(el);
    deliver('session:created', { correlationId, sessionId: 'remote-1', type: 'ps' });
    await settle();
    expect(onClose).not.toHaveBeenCalled();
    expect(el.querySelector('[data-testid="attach-error"]')?.textContent).toContain('did not identify the session');
  });

  it('ends in an error when the backend goes silent, not in a dialog that waits forever', async () => {
    const { el, onClose } = await openSessionList();
    await pickSession(el);

    vi.advanceTimersByTime(30_000);
    await settle();

    expect(onClose).not.toHaveBeenCalled();
    expect(el.querySelector('[data-testid="attach-pending"]')).toBeNull();
    expect(el.querySelector('[data-testid="attach-error"]')?.textContent).toContain('did not answer the attach');
  });
});
