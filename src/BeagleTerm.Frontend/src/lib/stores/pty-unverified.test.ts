import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

/**
 * `pty:unverified` — "could not verify" is not "dead".
 *
 * The GUI raises it when a remote PTY's re-attach was refused after a bridge loss, or when
 * reconnect was exhausted. The daemon-side session is very likely still running, so the pane
 * must FREEZE, not close: no removed process, no `desktop:forgetAttachment`, no synthesized
 * exit. These tests pin exactly that, plus the two ways out — an explicit Retry, and any
 * evidence the session is reachable again.
 */

const handlers = new Map<string, Set<(payload: unknown) => void>>();
const mockSend = vi.fn();

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {}),
  getConnectionStatus: vi.fn(() => 'connected')
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    connectingMessageFor: () => null,
    get sessionManagers() { return new Map(); },
    getSessionManager: vi.fn(),
    createSessionManager: vi.fn(() => Promise.resolve({ sessionManagerId: 'sm-wsl' })),
    adoptSessionManager: vi.fn(),
    reconnect: vi.fn(),
  }
}));

vi.mock('$lib/stores/process.svelte', () => ({
  processStore: {
    adoptProcess: vi.fn(),
    foregroundProcess: vi.fn(),
    onOutput: vi.fn(() => () => {}),
    attachProcess: vi.fn(),
  }
}));

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

function sent(type: string) {
  return mockSend.mock.calls.filter((c) => c[0] === type).map((c) => c[1]);
}

import { desktopStore } from './desktop.svelte';
import { processConnectionKey } from './connection.svelte';
import { interruptions, describeLostSession } from './interruptions.svelte';

// Ends the requests a test leaves open, which would otherwise run out during a later test or file.
afterEach(() => desktopStore.cleanup());

/** One restored WSL desktop holding a live PTY process bound to `p-top` in the pty id-space. */
function restoreDesktopWithLivePty() {
  emit('desktop:restored', {
    desktops: [{
      id: 'd1',
      name: 'Desktop 1',
      sortOrder: 0,
      isActive: true,
      foregroundProcessId: 'proc-pty',
      processes: [{
        id: 'proc-pty',
        name: 'top',
        type: 'pty',
        state: 'running',
        isForeground: true,
        sourceKind: 'wsl',
        sourceUri: 'wsl://Ubuntu-24.04',
      }],
      attachments: [],
    }]
  });
  // `pty:created` is how a session id lands on a desktop process (see desktop.svelte.ts).
  emit('pty:created', {
    sessionId: 'p-top',
    command: 'top',
    name: 'top',
    host: 'Ubuntu-24.04',
    transport: 'wsl',
    processId: 'proc-pty',
  });
}

function ptyProcess() {
  return desktopStore.desktops[0]?.processes.find((p) => p.sessionId === 'p-top');
}

describe('pty:unverified', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    interruptions.reset();
    desktopStore.cleanup();
    desktopStore.initialize();
    restoreDesktopWithLivePty();
    expect(ptyProcess()).toBeDefined();
  });

  it('freezes the pane and reports an interruption without removing anything', () => {
    emit('pty:unverified', { sessionId: 'p-top', reason: 'reconnect exhausted' });
    interruptions.endQuietRecovery();

    // The tile is still there — this is the whole point.
    const proc = ptyProcess();
    expect(proc).toBeDefined();
    // (Counted by binding: restore now KEEPS the recorded `proc-pty` tile as a detached,
    // unverifiable record instead of deleting it, so the desktop holds it beside the tile the
    // pty:created bound. Neither is removed by the unverified report.)
    expect(desktopStore.desktops[0].processes.filter((p) => p.sessionId === 'p-top')).toHaveLength(1);
    expect(desktopStore.desktops[0].processes.some((p) => p.id === 'proc-pty')).toBe(true);

    // ...but no longer reads as live.
    expect(proc!.state).toBe('detached');
    expect(desktopStore.isSessionUnverified('p-top')).toBe(true);

    // ...and the marker knows why.
    expect(interruptions.reasonFor('p-top')).toBe('unverified');
    expect(interruptions.entryFor('p-top')?.detail).toBe('reconnect exhausted');
  });

  it('never forgets the layout record or synthesizes an exit', () => {
    emit('pty:unverified', { sessionId: 'p-top', reason: 'attach refused' });
    interruptions.endQuietRecovery();

    expect(sent('desktop:forgetAttachment')).toHaveLength(0);
    expect(sent('pty:close')).toHaveLength(0);
    expect(sent('sm:disconnect')).toHaveLength(0);
    // Dismissing hides the marker; it must NOT retire the record — the session may be running.
    interruptions.dismissSession('p-top');
    expect(sent('desktop:forgetAttachment')).toHaveLength(0);
    expect(ptyProcess()).toBeDefined();
  });

  it('reports it once, however many times the transport gives up', () => {
    emit('pty:unverified', { sessionId: 'p-top', reason: 'attach refused' });
    emit('pty:unverified', { sessionId: 'p-top', reason: 'attach refused' });
    emit('pty:unverified', { sessionId: 'p-top', reason: 'attach refused' });
    interruptions.endQuietRecovery();

    expect(interruptions.interruptions.filter((i) => i.reason === 'unverified')).toHaveLength(1);
  });

  it('a blip never shows: the pane stays live and unmarked while it recovers, and after', () => {
    emit('pty:unverified', { sessionId: 'p-top', reason: 'attach refused' });

    // Inside the quiet window: nothing painted, nothing marked.
    expect(ptyProcess()!.state).toBe('running');
    expect(interruptions.reasonFor('p-top')).toBeUndefined();
    expect(interruptions.isRecovering('p-top')).toBe(true);

    // The session answers (a quiet retry's reattach, or output) — the window closes unseen.
    emit('pty:output', { sessionId: 'p-top', data: 'x' });
    interruptions.endQuietRecovery();

    expect(interruptions.isRecovering('p-top')).toBe(false);
    expect(interruptions.reasonFor('p-top')).toBeUndefined();
    expect(ptyProcess()!.state).toBe('running');
    expect(desktopStore.isSessionUnverified('p-top')).toBe(false);
  });

  it('a displaced session is shown at once — retrying it would only be refused again', () => {
    emit('pty:unverified', { sessionId: 'p-top', reason: 'Another client has taken over this session' });

    expect(interruptions.reasonFor('p-top')).toBe('unverified');
    expect(ptyProcess()!.state).toBe('detached');
  });

  it('ignores a session no desktop is bound to', () => {
    emit('pty:unverified', { sessionId: 'p-unknown', reason: 'attach refused' });

    expect(interruptions.reasonFor('p-unknown')).toBeUndefined();
    expect(desktopStore.isSessionUnverified('p-unknown')).toBe(false);
  });

  /**
   * Retry sends `pty:reattach`, not `pty:foreground`.
   *
   * `pty:foreground` resolves an already-live session; it cannot make a transport re-run its
   * `session.attach`, which is the only thing that helps in the one state Retry is reachable
   * from. It is a correlated request (`rpc.ts`), so the reply must echo the id it was sent with —
   * these tests read that id back off the wire rather than assuming one.
   */
  function lastReattachCorrelationId() {
    const calls = sent('pty:reattach');
    return (calls.at(-1) as { correlationId?: string } | undefined)?.correlationId;
  }

  it('retry re-issues the ATTACH for that session, correlated, and nothing else', () => {
    emit('pty:unverified', { sessionId: 'p-top', reason: 'attach refused' });
    interruptions.endQuietRecovery();
    mockSend.mockClear();

    interruptions.entryFor('p-top')!.retry!();

    const calls = sent('pty:reattach');
    expect(calls).toHaveLength(1);
    expect((calls[0] as { sessionId: string }).sessionId).toBe('p-top');
    expect(lastReattachCorrelationId()).toBeTruthy();
    // The old, useless request is gone.
    expect(sent('pty:foreground')).toHaveLength(0);

    // Still frozen: nothing is painted live until the daemon actually answers.
    expect(desktopStore.isSessionUnverified('p-top')).toBe(true);
    expect(interruptions.reasonFor('p-top')).toBe('unverified');
  });

  it('thaws only when pty:reattached answers the request', async () => {
    emit('pty:unverified', { sessionId: 'p-top', reason: 'attach refused' });
    interruptions.endQuietRecovery();
    mockSend.mockClear();

    interruptions.entryFor('p-top')!.retry!();
    const correlationId = lastReattachCorrelationId()!;

    emit('pty:reattached', { sessionId: 'p-top', correlationId, isRunning: true });
    await Promise.resolve();

    expect(desktopStore.isSessionUnverified('p-top')).toBe(false);
    expect(interruptions.reasonFor('p-top')).toBeUndefined();
    expect(ptyProcess()!.state).toBe('running');
  });

  it('stays frozen when the reattach is refused — a refusal is not proof of anything', async () => {
    emit('pty:unverified', { sessionId: 'p-top', reason: 'attach refused' });
    interruptions.endQuietRecovery();
    mockSend.mockClear();

    interruptions.entryFor('p-top')!.retry!();
    const correlationId = lastReattachCorrelationId()!;

    emit('pty:reattach:error', { correlationId, error: 'the host would not hand it back' });
    await Promise.resolve();
    await Promise.resolve();

    expect(desktopStore.isSessionUnverified('p-top')).toBe(true);
    expect(interruptions.reasonFor('p-top')).toBe('unverified');
    expect(ptyProcess()!.state).toBe('detached');
    // And nothing was forgotten on the way — the session may well still be running.
    expect(sent('desktop:forgetAttachment')).toHaveLength(0);
  });

  it.each([
    ['pty:output', { sessionId: 'p-top', data: 'aGk=' }],
    ['pty:richOutput', { sessionId: 'p-top', data: 'hi' }],
    ['pty:foregrounded', { sessionId: 'p-top', command: 'top', isRunning: true }],
    ['pty:created', { sessionId: 'p-top', command: 'top', processId: 'proc-pty' }],
  ])('clears the marker when %s proves the session is reachable', (type, payload) => {
    emit('pty:unverified', { sessionId: 'p-top', reason: 'attach refused' });
    interruptions.endQuietRecovery();
    expect(desktopStore.isSessionUnverified('p-top')).toBe(true);

    emit(type, payload);

    expect(desktopStore.isSessionUnverified('p-top')).toBe(false);
    expect(interruptions.reasonFor('p-top')).toBeUndefined();
    expect(ptyProcess()!.state).toBe('running');
  });

  it('does not thaw a session it never froze', () => {
    // A lost connection puts a process in the same state; output must not undo that.
    emit('connection:stateChanged', { connectionKey: processConnectionKey(ptyProcess()!), state: 'failed' });
    expect(ptyProcess()!.state).toBe('detached');

    emit('pty:output', { sessionId: 'p-top', data: 'aGk=' });

    expect(ptyProcess()!.state).toBe('detached');
  });

  it('describes the reason as an unknown, not a loss', () => {
    expect(describeLostSession('unverified')).toContain('unverified');
    expect(describeLostSession('unverified', 'reconnect exhausted'))
      .toContain('reconnect exhausted');
  });
});
