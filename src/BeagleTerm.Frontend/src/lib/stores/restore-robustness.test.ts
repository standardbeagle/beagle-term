import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

/**
 * The restore pipeline's failure paths.
 *
 * Every step below the root had a budget and the root itself had none: a lost `desktop:restored`
 * left `desktops` empty forever, with no message, no retry, and a status bar still reporting
 * "connected" because the link was fine. These tests pin the contract that closed that, plus the
 * three failures beside it — a verification that could not be completed must never be read as
 * "gone", a second window must not re-run this window's bootstrap, and a link that comes back
 * must re-establish the sessions rather than leaving a live-looking desktop that is inert.
 */

// Hoisted: `vi.mock` factories run before module-level consts are initialised.
const { handlers, mockSend, connectionListeners, brokenFlush } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  connectionListeners: new Set<(change: { status: string; reconnected: boolean }) => void>(),
  /** While set, every flush throws — what a page effect that throws outside any boundary does. */
  brokenFlush: { on: false }
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn((handler: (change: { status: string; reconnected: boolean }) => void) => {
    connectionListeners.add(handler);
    return () => connectionListeners.delete(handler);
  }),
  getConnectionStatus: vi.fn(() => 'connected')
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return {
    ...actual,
    flushSync: (fn?: () => void) => {
      const r = fn?.();
      if (brokenFlush.on) throw new Error('effect_failed: an effect threw during the flush');
      return r;
    }
  };
});

const mockGetSessionManager = vi.fn(() => ({
  id: 'sm-1', connectionKind: 'local', connectionUri: null, daemonInstanceId: 'daemon-A'
}));
const mockCreateSessionManager = vi.fn((..._args: any[]) =>
  Promise.resolve({ sessionManagerId: 'sm-1' })
);
const mockDisconnect = vi.fn((..._args: unknown[]) => Promise.resolve({ retained: false }));
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
getCwd: () => undefined,
    connectingMessageFor: () => null,
    get sessionManagers() { return new Map(); },
    getSessionManager: (...args: any[]) => mockGetSessionManager(...(args as [])),
    createSessionManager: (...args: unknown[]) => mockCreateSessionManager(...args),
    adoptSessionManager: vi.fn(),
    reconnect: vi.fn(),
    disconnect: (...args: unknown[]) => mockDisconnect(...args)
  }
}));

vi.mock('$lib/stores/process.svelte', () => ({
  processStore: {
    adoptProcess: vi.fn(),
    foregroundProcess: vi.fn(),
    onOutput: vi.fn(() => () => {})
  }
}));

import { desktopStore } from './desktop.svelte';
import { restoreStatus } from './restore-status.svelte';
import { interruptions } from './interruptions.svelte';
import {
  RESTORE_MAX_ATTEMPTS, RESTORE_TIMEOUT_MS, RESTORE_RETRY_DELAYS_MS, createReconnectTracker, needsRebindAfterRecovery
} from './desktop-restore';

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

function sent(type: string): Record<string, unknown>[] {
  return mockSend.mock.calls.filter((c) => c[0] === type).map((c) => c[1] as Record<string, unknown>);
}

/** The bootstrap only asks for the layout once `sm:list-active` answers (or times out). */
function answerActiveList() {
  emit('sm:active-list', { sessionManagers: [] });
}

function desktopWire(over: Record<string, unknown> = {}) {
  return {
    id: 'd1',
    name: 'Desktop 1',
    sortOrder: 0,
    isActive: true,
    foregroundProcessId: 'proc-1',
    processes: [{
      id: 'proc-1', name: 'PowerShell', type: 'powershell',
      state: 'running', isForeground: true, sourceKind: 'local'
    }],
    attachments: [],
    ...over
  };
}

/** Settles the promise chain a connect + verify runs through. */
async function settle() {
  for (let i = 0; i < 6; i++) await Promise.resolve();
}

beforeEach(() => {
  handlers.clear();
  connectionListeners.clear();
  mockSend.mockClear();
  mockCreateSessionManager.mockClear();
  mockDisconnect.mockClear();
  mockCreateSessionManager.mockResolvedValue({ sessionManagerId: 'sm-1' });
  mockGetSessionManager.mockReturnValue({
    id: 'sm-1', connectionKind: 'local', connectionUri: null, daemonInstanceId: 'daemon-A'
  });
  interruptions.reset();
  desktopStore.cleanup();
  desktopStore.initialize();
});

afterEach(() => {
  brokenFlush.on = false;
  vi.useRealTimers();
});

// --- C1 / F1: the root request has a deadline, retries, and a retry surface ---

describe('desktop:restore is a correlated request with a budget', () => {
  it('carries a correlation id', () => {
    answerActiveList();
    expect(sent('desktop:restore')[0]).toHaveProperty('correlationId');
  });

  it('retries on silence and then exposes an actionable failure', async () => {
    vi.useFakeTimers();
    desktopStore.cleanup();
    desktopStore.initialize();
    answerActiveList();

    for (let attempt = 1; attempt <= RESTORE_MAX_ATTEMPTS; attempt++) {
      await vi.advanceTimersByTimeAsync(RESTORE_TIMEOUT_MS + 1);
      await vi.advanceTimersByTimeAsync(RESTORE_RETRY_DELAYS_MS[0] + RESTORE_RETRY_DELAYS_MS[1]);
    }

    expect(sent('desktop:restore').length).toBe(RESTORE_MAX_ATTEMPTS);
    expect(restoreStatus.isBootstrapFailed).toBe(true);
    expect(restoreStatus.error).toBeTruthy();
    // And the desktops are empty — which is exactly why the surface has to say something.
    expect(desktopStore.desktops).toHaveLength(0);
  });

  it('re-sends the request when the user retries', async () => {
    vi.useFakeTimers();
    desktopStore.cleanup();
    desktopStore.initialize();
    answerActiveList();
    for (let attempt = 1; attempt <= RESTORE_MAX_ATTEMPTS; attempt++) {
      await vi.advanceTimersByTimeAsync(RESTORE_TIMEOUT_MS + 1);
      await vi.advanceTimersByTimeAsync(RESTORE_RETRY_DELAYS_MS[0] + RESTORE_RETRY_DELAYS_MS[1]);
    }
    const before = sent('desktop:restore').length;

    restoreStatus.retry();
    await Promise.resolve();

    expect(sent('desktop:restore').length).toBe(before + 1);
  });

  it('renders the reply that echoes its own correlation id', async () => {
    answerActiveList();
    const correlationId = sent('desktop:restore')[0].correlationId as string;

    emit('desktop:restored', { correlationId, desktops: [desktopWire()] });
    await settle();

    expect(desktopStore.desktops.map((d) => d.id)).toEqual(['d1']);
    expect(restoreStatus.phase).toBe('ready');
  });

  // F3: every window on a shared instance receives the reply. Rendering another window's would
  // re-run this window's bootstrap — connecting session managers under its keys and taking its
  // PTYs over.
  it('ignores a desktop:restored that answers ANOTHER window', async () => {
    answerActiveList();

    emit('desktop:restored', { correlationId: 'some-other-window', desktops: [desktopWire()] });
    await settle();

    expect(desktopStore.desktops).toHaveLength(0);
  });

  // A host that predates the echo answers with a bare broadcast; this window must still come up.
  it('accepts an uncorrelated reply, for a backend that does not echo ids', async () => {
    answerActiveList();

    emit('desktop:restored', { desktops: [desktopWire()] });
    await settle();

    expect(desktopStore.desktops.map((d) => d.id)).toEqual(['d1']);
  });
});

// --- F11: the restored process is marked running through the context, inside a flush ---

describe('a restored process is marked running immediately', () => {
  it('does not wait for the connect to reassign it', async () => {
    // The connect never settles, which is what used to leave the tab rendering as `detached`.
    mockCreateSessionManager.mockReturnValue(new Promise(() => {}));
    answerActiveList();
    emit('desktop:restored', { desktops: [desktopWire()] });

    expect(desktopStore.desktops[0].processes[0].state).toBe('running');
  });
});

// --- C2: a verification that could not be completed keeps the records ---

describe('a failed liveness list means "could not verify", never "gone"', () => {
  const withPty = () => desktopWire({
    attachments: [{ id: 'p-top', kind: 'pty', command: 'top', ownerProcessId: 'proc-1',
      daemonInstanceId: 'daemon-A' }]
  });

  it('keeps the record and offers a retry when the list errors', async () => {
    answerActiveList();
    emit('desktop:restored', { desktops: [withPty()] });
    await settle();

    const listed = sent('sm:list-processes').at(-1)!;
    emit('sm:error', { correlationId: listed.correlationId, error: 'bridge unavailable' });
    await settle();

    expect(sent('desktop:forgetAttachment')).toHaveLength(0);
    expect(restoreStatus.verifyFailures).toHaveLength(1);
    expect(restoreStatus.verifyFailures[0].what).toBe('terminals');
  });

  it('re-issues the list when the user retries', async () => {
    answerActiveList();
    emit('desktop:restored', { desktops: [withPty()] });
    await settle();
    emit('sm:error', {
      correlationId: sent('sm:list-processes').at(-1)!.correlationId, error: 'nope'
    });
    await settle();
    const before = sent('sm:list-processes').length;

    restoreStatus.retryVerify(restoreStatus.verifyFailures[0].id);

    expect(sent('sm:list-processes').length).toBe(before + 1);
    expect(restoreStatus.verifyFailures).toHaveLength(0);
  });

  it('keeps the records on a silence timeout too', async () => {
    vi.useFakeTimers();
    desktopStore.cleanup();
    desktopStore.initialize();
    answerActiveList();
    emit('desktop:restored', { desktops: [withPty()] });
    await settle();

    await vi.advanceTimersByTimeAsync(60_000);

    expect(sent('desktop:forgetAttachment')).toHaveLength(0);
    expect(restoreStatus.verifyFailures.length).toBeGreaterThan(0);
  });
});

// --- C3: forget-on-missing only when the backend's verdict proves an exit ---

/**
 * The daemon comparison is the backend's (SessionReconciler): the list request carries each
 * record and the daemon it was recorded under (`verify`), and the reply carries a verdict per
 * record (`verdicts`). The frontend acts on the verdict; it no longer compares daemon ids itself.
 */
describe('the backend\'s verdict decides forget vs casualty', () => {
  const withPty = (daemonInstanceId: string | null) => desktopWire({
    attachments: [{ id: 'p-top', kind: 'pty', command: 'top', ownerProcessId: 'proc-1',
      daemonInstanceId }]
  });

  async function restoreAndList(recordedDaemon: string | null, listDaemon: string, verdict: Record<string, unknown>) {
    answerActiveList();
    emit('desktop:restored', { desktops: [withPty(recordedDaemon)] });
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-1', processes: [], daemonInstanceId: listDaemon,
      verdicts: { 'p-top': verdict }
    });
    await settle();
  }

  it('asks about the record under the daemon it was recorded on', async () => {
    answerActiveList();
    emit('desktop:restored', { desktops: [withPty('daemon-A')] });
    await settle();

    expect(sent('sm:list-processes').at(-1)?.verify).toEqual([{ id: 'p-top', daemonInstanceId: 'daemon-A' }]);
  });

  it('forgets a session that exited on the SAME daemon', async () => {
    await restoreAndList('daemon-A', 'daemon-A', { verdict: 'exited' });

    expect(sent('desktop:forgetAttachment')).toContainEqual({ id: 'p-top' });
    expect(interruptions.reasonFor('p-top')).toBeUndefined();
  });

  it('keeps and reports one lost to a DIFFERENT daemon', async () => {
    await restoreAndList('daemon-A', 'daemon-B', { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' });

    expect(sent('desktop:forgetAttachment')).toHaveLength(0);
    expect(interruptions.reasonFor('p-top')).toBe('daemon-restarted');
  });

  it('keeps and reports as unverified a record that predates the id', async () => {
    await restoreAndList(null, 'daemon-B', { verdict: 'unverified', reason: 'the record names no daemon' });

    expect(sent('desktop:forgetAttachment')).toHaveLength(0);
    interruptions.endQuietRecovery();
    expect(interruptions.reasonFor('p-top')).toBe('unverified');
    expect(desktopStore.executionsForDesktop('d1').some((e) => e.lostSessionId === 'p-top')).toBe(false);
  });
});

// --- F8: a tombstone is dismissible, and dismissing retires the record ---

describe('a daemon-restart tombstone can be cleared for good', () => {
  async function restoreLostPty(payload?: { cwd: string }) {
    answerActiveList();
    emit('desktop:restored', {
      desktops: [desktopWire({
        attachments: [{ id: 'p-top', kind: 'pty', command: 'top', ownerProcessId: 'proc-1',
          daemonInstanceId: 'daemon-OLD', ...(payload ? { payload } : {}) }]
      })]
    });
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-1', processes: [], daemonInstanceId: 'daemon-NEW',
      verdicts: { 'p-top': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-NEW' } }
    });
    await settle();
  }

  it('renders one tombstone naming the lost command', async () => {
    await restoreLostPty();

    const tombstones = desktopStore.executionsForDesktop('d1').filter((e) => e.lostSessionId === 'p-top');
    expect(tombstones).toHaveLength(1);
    expect(tombstones[0].outputs[0]).toEqual({ type: 'info', message: 'Cut off, not run again: top' });
  });

  it('the tombstone carries the directory its record says the terminal ran in', async () => {
    await restoreLostPty({ cwd: '/home/u/work/client/acme-2020' });

    const [tombstone] = desktopStore.executionsForDesktop('d1').filter((e) => e.lostSessionId === 'p-top');
    expect(tombstone.renderState?.cwd).toBe('/home/u/work/client/acme-2020');
    expect(tombstone.sessionManagerId).toBe('sm-1');
  });

  it('does not stack a second tombstone when the verification runs again', async () => {
    await restoreLostPty();
    emit('sm:processes', {
      sessionManagerId: 'sm-1', processes: [], daemonInstanceId: 'daemon-NEW',
      verdicts: { 'p-top': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-NEW' } }
    });
    await settle();

    expect(desktopStore.executionsForDesktop('d1').filter((e) => e.lostSessionId === 'p-top')).toHaveLength(1);
  });

  it('dismissing removes the block and retires the layout record', async () => {
    await restoreLostPty();

    desktopStore.dismissLostSession('p-top');

    expect(desktopStore.executionsForDesktop('d1').filter((e) => e.lostSessionId === 'p-top')).toHaveLength(0);
    // The record is what would otherwise resurrect the tombstone on the next reload.
    expect(sent('desktop:forgetAttachment')).toContainEqual({ id: 'p-top' });
    expect(interruptions.reasonFor('p-top')).toBeUndefined();
  });
});

// --- C4 / F2: coming back re-establishes the sessions ---

describe('a link that comes back re-runs the connects', () => {
  it('re-issues sm:connect under the same session key on a WebSocket reconnect', async () => {
    answerActiveList();
    emit('desktop:restored', { desktops: [desktopWire()] });
    await settle();
    const connectsBefore = mockCreateSessionManager.mock.calls.length;

    connectionListeners.forEach((h) => h({ status: 'connected', reconnected: true }));
    await settle();

    expect(mockCreateSessionManager.mock.calls.length).toBe(connectsBefore + 1);
    // The KEY is what makes it a reattach to this tab's own runspace rather than a new one.
    expect(mockCreateSessionManager.mock.calls.at(-1)![3]).toBe('proc-1');
    // And no second layout request: this is a warm rebind, not a cold bootstrap.
    expect(sent('desktop:restore')).toHaveLength(1);
  });

  it('does not re-run the bootstrap on a first connect of a host', async () => {
    answerActiveList();
    emit('desktop:restored', { desktops: [desktopWire()] });
    await settle();
    const connectsBefore = mockCreateSessionManager.mock.calls.length;

    emit('connection:stateChanged', { connectionKey: 'local', state: 'connecting' });
    emit('connection:stateChanged', { connectionKey: 'local', state: 'connected' });
    await settle();

    expect(mockCreateSessionManager.mock.calls.length).toBe(connectsBefore);
  });

  it('re-runs the connects for a bridge that reconnected — including local', async () => {
    answerActiveList();
    emit('desktop:restored', { desktops: [desktopWire()] });
    await settle();
    const connectsBefore = mockCreateSessionManager.mock.calls.length;

    emit('connection:stateChanged', { connectionKey: 'local', state: 'disconnected' });
    emit('connection:stateChanged', { connectionKey: 'local', state: 'connected' });
    await settle();

    expect(mockCreateSessionManager.mock.calls.length).toBe(connectsBefore + 1);
  });

  /**
   * The SSH/WSL reconnect loop reports every attempt: `reconnecting`, then `connecting` per
   * attempt (MapReconnectAttemptState passes it through), then `connected`. Reading only the
   * previous state saw `connecting -> connected`, took it for a first connect, and never rebound.
   */
  it('rebinds after the backend reconnect loop: connected -> reconnecting -> connecting -> connected', async () => {
    answerActiveList();
    emit('desktop:restored', { desktops: [desktopWire()] });
    await settle();

    emit('connection:stateChanged', { connectionKey: 'local', state: 'connecting' });
    emit('connection:stateChanged', { connectionKey: 'local', state: 'connected' });
    await settle();
    const connectsBefore = mockCreateSessionManager.mock.calls.length;

    emit('connection:stateChanged', { connectionKey: 'local', state: 'reconnecting' });
    emit('connection:stateChanged', { connectionKey: 'local', state: 'connecting' });
    emit('connection:stateChanged', { connectionKey: 'local', state: 'connecting' });
    emit('connection:stateChanged', { connectionKey: 'local', state: 'connected' });
    await settle();

    expect(mockCreateSessionManager.mock.calls.length).toBe(connectsBefore + 1);
    expect(mockCreateSessionManager.mock.calls.at(-1)![3]).toBe('proc-1');

    // A steady `connected` afterwards is not another reconnect.
    emit('connection:stateChanged', { connectionKey: 'local', state: 'connected' });
    await settle();
    expect(mockCreateSessionManager.mock.calls.length).toBe(connectsBefore + 1);
  });

  /**
   * "Replace all" on the user's tablet: the daemon answered six `sm:connect`s and only one tab then
   * asked for its session. A flush that throws (a page effect failing outside any boundary) was
   * rethrown into the connect's continuation before `openSession`, so the other tabs stayed bound
   * to managers the backend had just retired and every keystroke in them went nowhere.
   */
  it('a reconnected tab still opens its session when drawing the rebind throws', async () => {
    answerActiveList();
    emit('desktop:restored', { desktops: [desktopWire()] });
    await settle();
    emit('connection:stateChanged', { connectionKey: 'local', state: 'connected' });
    await settle();
    const opensBefore = sent('createSession').length;
    mockCreateSessionManager.mockResolvedValue({ sessionManagerId: 'sm-2' });

    brokenFlush.on = true;
    emit('connection:stateChanged', { connectionKey: 'local', state: 'connecting' });
    emit('connection:stateChanged', { connectionKey: 'local', state: 'connected' });
    await settle();
    await settle();
    brokenFlush.on = false;

    expect(mockCreateSessionManager.mock.calls.at(-1)![3]).toBe('proc-1');
    const opens = sent('createSession');
    expect(opens.length).toBe(opensBefore + 1);
    expect(opens.at(-1)).toMatchObject({ sessionManagerId: 'sm-2' });
    // And the tab is bound to the new manager, whatever failed to draw.
    const proc = desktopStore.desktops.find((d) => d.id === 'd1')!.processes.find((p) => p.id === 'proc-1')!;
    expect(proc.sessionManagerId).toBe('sm-2');
  });

  it('rebinds when a connected link goes straight back to connecting', async () => {
    answerActiveList();
    emit('desktop:restored', { desktops: [desktopWire()] });
    await settle();
    emit('connection:stateChanged', { connectionKey: 'local', state: 'connected' });
    await settle();
    const connectsBefore = mockCreateSessionManager.mock.calls.length;

    emit('connection:stateChanged', { connectionKey: 'local', state: 'connecting' });
    emit('connection:stateChanged', { connectionKey: 'local', state: 'connected' });
    await settle();

    expect(mockCreateSessionManager.mock.calls.length).toBe(connectsBefore + 1);
  });

  /**
   * The two "link is back" triggers — the GUI WebSocket reconnect and one host's bridge — can
   * fire together, and an in-flight exec's session-manager-gone retry rebinds the same process
   * too. Each used to run its own connect: two session managers minted, and the process's
   * sessionManagerId/sessionId came from different connects depending on reply order. One
   * in-flight rebind per process is shared by every overlapping trigger.
   */
  it('shares one in-flight rebind between concurrent reconnect triggers', async () => {
    answerActiveList();
    emit('desktop:restored', { desktops: [desktopWire()] });
    await settle();
    const connectsBefore = mockCreateSessionManager.mock.calls.length;

    let resolveConnect: (v: { sessionManagerId: string }) => void = () => {};
    mockCreateSessionManager.mockImplementation(
      () => new Promise((resolve) => { resolveConnect = resolve; })
    );

    // Both triggers land while the first connect is still unanswered.
    connectionListeners.forEach((h) => h({ status: 'connected', reconnected: true }));
    emit('connection:stateChanged', { connectionKey: 'local', state: 'disconnected' });
    emit('connection:stateChanged', { connectionKey: 'local', state: 'connected' });

    expect(mockCreateSessionManager.mock.calls.length).toBe(connectsBefore + 1);

    resolveConnect({ sessionManagerId: 'sm-shared' });
    await settle();
  });

  /**
   * A casualty is reported once. Reconnects re-verify the recorded terminals, and re-running the
   * verdict on a record already reported lost raised the same banner again on every reconnect.
   */
  it('does not re-report a terminal already reported lost when the link comes back', async () => {
    mockGetSessionManager.mockReturnValue({
      id: 'sm-1', connectionKind: 'local', connectionUri: null, daemonInstanceId: 'daemon-B'
    });
    answerActiveList();
    emit('desktop:restored', {
      desktops: [desktopWire({
        attachments: [{ id: 'p-top', kind: 'pty', command: 'top', ownerProcessId: 'proc-1',
          daemonInstanceId: 'daemon-A' }]
      })]
    });
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-1', processes: [], daemonInstanceId: 'daemon-B',
      verdicts: { 'p-top': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });
    await settle();
    expect(interruptions.interruptions).toHaveLength(1);
    const listsBefore = sent('sm:list-processes').length;

    connectionListeners.forEach((h) => h({ status: 'connected', reconnected: true }));
    await settle();
    // Nothing left to verify for this pane, so nothing is asked and nothing is reported.
    expect(sent('sm:list-processes')).toHaveLength(listsBefore);
    emit('sm:processes', {
      sessionManagerId: 'sm-1', processes: [], daemonInstanceId: 'daemon-B',
      verdicts: { 'p-top': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });
    await settle();

    expect(interruptions.interruptions).toHaveLength(1);
    // Still kept: the record is retired only by the user's dismiss.
    expect(sent('desktop:forgetAttachment')).toHaveLength(0);
  });

  it('leaves another host\'s processes alone', async () => {
    answerActiveList();
    emit('desktop:restored', { desktops: [desktopWire()] });
    await settle();
    const connectsBefore = mockCreateSessionManager.mock.calls.length;

    emit('connection:stateChanged', { connectionKey: 'Ubuntu-24.04', state: 'failed' });
    emit('connection:stateChanged', { connectionKey: 'Ubuntu-24.04', state: 'connected' });
    await settle();

    expect(mockCreateSessionManager.mock.calls.length).toBe(connectsBefore);
  });

  it('does not double the terminal blocks it already rendered', async () => {
    answerActiveList();
    emit('desktop:restored', {
      desktops: [desktopWire({
        attachments: [{ id: 'p-top', kind: 'pty', command: 'top', ownerProcessId: 'proc-1',
          daemonInstanceId: 'daemon-A' }]
      })]
    });
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-1',
      processes: [{ id: 'p-top', kind: 'pty', state: 'running', name: 'top' }],
      daemonInstanceId: 'daemon-A'
    });
    await settle();
    const blocksBefore = desktopStore.executionsForDesktop('d1').length;

    connectionListeners.forEach((h) => h({ status: 'connected', reconnected: true }));
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-1',
      processes: [{ id: 'p-top', kind: 'pty', state: 'running', name: 'top' }],
      daemonInstanceId: 'daemon-A'
    });
    await settle();

    expect(desktopStore.executionsForDesktop('d1').length).toBe(blocksBefore);
  });
});

describe('createReconnectTracker', () => {
  it('a first-ever connecting -> connected is not a reconnect', () => {
    const t = createReconnectTracker();
    expect(t.observe('host', 'connecting')).toBe(false);
    expect(t.observe('host', 'connected')).toBe(false);
  });

  it('reconnecting -> connecting -> connected after a connect is a reconnect, once', () => {
    const t = createReconnectTracker();
    t.observe('host', 'connecting');
    t.observe('host', 'connected');
    expect(t.observe('host', 'reconnecting')).toBe(false);
    expect(t.observe('host', 'connecting')).toBe(false);
    expect(t.observe('host', 'connected')).toBe(true);
    expect(t.observe('host', 'connected')).toBe(false);
  });

  it('keeps keys apart and ignores a missing key', () => {
    const t = createReconnectTracker();
    t.observe('a', 'connected');
    t.observe('a', 'reconnecting');
    expect(t.observe('b', 'connected')).toBe(false);
    expect(t.observe('a', 'connected')).toBe(true);
    expect(t.observe(null, 'connected')).toBe(false);
  });

  it('an explicit loss state counts even for a key never seen connected', () => {
    const t = createReconnectTracker();
    t.observe('host', 'disconnected');
    expect(t.observe('host', 'connected')).toBe(true);
  });
});

describe('needsRebindAfterRecovery', () => {
  it('rebinds a session that was connected before the link was lost', () => {
    expect(needsRebindAfterRecovery(
      { hasSession: true, hasFailedConnect: false, connecting: false, sessionConnectedAt: 100 }, 200)).toBe(true);
  });

  it('leaves a session alone when it connected after the loss', () => {
    // Its connect already ran on the recovered link; re-running it swallowed the next command.
    expect(needsRebindAfterRecovery(
      { hasSession: true, hasFailedConnect: false, connecting: false, sessionConnectedAt: 300 }, 200)).toBe(false);
  });

  it('leaves a process whose first connect is still in flight to that connect', () => {
    expect(needsRebindAfterRecovery({ hasSession: false, hasFailedConnect: false, connecting: true }, 200)).toBe(false);
  });

  it('connects a process that has no session and no connect out', () => {
    expect(needsRebindAfterRecovery({ hasSession: false, hasFailedConnect: false, connecting: false }, 200)).toBe(true);
  });

  it('re-runs a connect that failed', () => {
    expect(needsRebindAfterRecovery({ hasSession: false, hasFailedConnect: true, connecting: false }, 200)).toBe(true);
  });

  it('rebinds when it cannot tell (an adopted session, or no recorded loss)', () => {
    expect(needsRebindAfterRecovery({ hasSession: true, hasFailedConnect: false, connecting: false }, 200)).toBe(true);
    expect(needsRebindAfterRecovery(
      { hasSession: true, hasFailedConnect: false, connecting: false, sessionConnectedAt: 300 }, undefined)).toBe(true);
  });

  it('the tracker reports when the loss behind a recovery began', () => {
    let clock = 10;
    const t = createReconnectTracker(() => clock);
    t.observe('host', 'connected');
    clock = 20; t.observe('host', 'reconnecting');
    clock = 30; t.observe('host', 'connecting');
    clock = 40; expect(t.observe('host', 'connected')).toBe(true);
    expect(t.lossBehindRecovery('host')).toBe(20);
  });
});

// --- F9: a failed connect on restore is retryable ---

describe('a failed sm:connect during restore', () => {
  it('is reported with a retry that reconnects under the same key', async () => {
    mockCreateSessionManager.mockRejectedValueOnce(new Error('bridge down'));
    answerActiveList();
    emit('desktop:restored', { desktops: [desktopWire()] });
    await settle();

    const failure = restoreStatus.connectFailure('proc-1');
    expect(failure?.message).toContain('bridge down');

    mockCreateSessionManager.mockResolvedValue({ sessionManagerId: 'sm-1' });
    restoreStatus.retryConnect('proc-1');
    await settle();

    expect(mockCreateSessionManager.mock.calls.at(-1)![3]).toBe('proc-1');
    expect(restoreStatus.connectFailure('proc-1')).toBeUndefined();
  });

  // The tab was closed and opened again while the shell's first connect was out: it comes back cold, and connects again.
  it('is not reported on a shell that a second connect gave its session', async () => {
    const connects: Array<{ land: () => void; fail: () => void }> = [];
    mockCreateSessionManager.mockImplementation(() => new Promise((resolve, reject) => {
      connects.push({ land: () => resolve({ sessionManagerId: 'sm-1' }), fail: () => reject(new Error('bridge down')) });
    }));
    answerActiveList();
    emit('desktop:restored', { desktops: [desktopWire()] });
    await settle();
    desktopStore.createDesktop('Other');
    desktopStore.closeDesktop('d1');
    desktopStore.reattachDesktop('d1');
    emit('desktop:reattached', {
      id: 'd1', correlationId: sent('desktop:reattach')[0].correlationId, desktops: [desktopWire()]
    });
    await settle();
    expect(connects, 'the restore and the reattach both connect').toHaveLength(2);

    connects[0].fail();
    await settle();
    connects[1].land();
    await settle();

    expect(restoreStatus.connectFailure('proc-1')).toBeUndefined();
    const shell = desktopStore.desktops.find((d) => d.id === 'd1')?.processes[0];
    expect(shell).toMatchObject({ sessionManagerId: 'sm-1', connectionStatus: undefined });
  });

  it('its retry connects the tab on the desktop it was moved to since', async () => {
    mockCreateSessionManager.mockRejectedValueOnce(new Error('bridge down'));
    answerActiveList();
    emit('desktop:restored', { desktops: [desktopWire(), desktopWire({ id: 'other', isActive: false, processes: [] })] });
    await settle();
    expect(desktopStore.moveProcess('proc-1', 'other')).toBe(true);

    mockCreateSessionManager.mockResolvedValue({ sessionManagerId: 'sm-1' });
    restoreStatus.retryConnect('proc-1');
    await settle();

    const moved = desktopStore.desktops.find((d) => d.id === 'other')?.processes.find((p) => p.id === 'proc-1');
    expect(moved?.sessionManagerId).toBe('sm-1');
    expect(restoreStatus.connectFailure('proc-1')).toBeUndefined();
  });
});

// --- a process killed while its restore connect is out ---

describe('a restored process killed while its connect is out', () => {
  function twoProcessDesktop() {
    return desktopWire({
      processes: [
        { id: 'proc-1', name: 'PowerShell', type: 'powershell', state: 'running', isForeground: true, sourceKind: 'local' },
        { id: 'proc-2', name: 'Ubuntu', type: 'powershell', state: 'running', isForeground: false,
          sourceKind: 'wsl', sourceUri: 'wsl://Ubuntu' }
      ]
    });
  }

  it('stops the session that lands for it instead of opening a tab nobody holds', async () => {
    let land!: (r: { sessionManagerId: string }) => void;
    mockCreateSessionManager.mockImplementation((...args: any[]) => args[3] === 'proc-2'
      ? new Promise((resolve) => { land = resolve; })
      : Promise.resolve({ sessionManagerId: 'sm-1' }));
    answerActiveList();
    emit('desktop:restored', { desktops: [twoProcessDesktop()] });
    await settle();

    desktopStore.killProcess('d1', 'proc-2');
    mockSend.mockClear();
    land({ sessionManagerId: 'sm-wsl' });
    await settle();

    expect(mockDisconnect).toHaveBeenCalledWith('sm-wsl', expect.objectContaining({ desktopId: 'd1', processId: 'proc-2' }));
    expect(sent('workspace:openTab')).toEqual([]);
  });

  it('leaves the session alone when the DESKTOP is gone — a detach keeps its sessions', async () => {
    let land!: (r: { sessionManagerId: string }) => void;
    mockCreateSessionManager.mockImplementation((...args: any[]) => args[3] === 'proc-2'
      ? new Promise((resolve) => { land = resolve; })
      : Promise.resolve({ sessionManagerId: 'sm-1' }));
    answerActiveList();
    emit('desktop:restored', { desktops: [
      twoProcessDesktop(),
      desktopWire({ id: 'd2', name: 'Desktop 2', sortOrder: 1, isActive: false, foregroundProcessId: 'proc-3',
        processes: [{ id: 'proc-3', name: 'PowerShell', type: 'powershell', state: 'running', isForeground: true, sourceKind: 'local' }] })
    ] });
    await settle();

    desktopStore.closeDesktop('d1');
    land({ sessionManagerId: 'sm-wsl' });
    await settle();

    expect(mockDisconnect).not.toHaveBeenCalledWith('sm-wsl');
  });
});

// --- a terminal started in this page, then the daemon restarts ---

describe('an inline terminal started in this page', () => {
  async function startHtopThenReconnect(listDaemon: string, verdict: Record<string, unknown>) {
    answerActiveList();
    emit('desktop:restored', { desktops: [desktopWire()] });
    await settle();

    const executionId = desktopStore.createPtyExecution('/x htop', { command: 'htop', args: [], sessionManagerId: 'sm-1' })!;
    desktopStore.recordInlinePtySession(executionId, 'p-htop');

    emit('connection:stateChanged', { connectionKey: 'local', state: 'disconnected' });
    emit('connection:stateChanged', { connectionKey: 'local', state: 'connected' });
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-1', processes: [], daemonInstanceId: listDaemon,
      verdicts: { 'p-htop': verdict }
    });
    await settle();
    return executionId;
  }

  it('is reported lost, with its block closed, when the daemon that answers is a different one', async () => {
    const executionId = await startHtopThenReconnect('daemon-B', { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' });

    expect(interruptions.reasonFor('p-htop')).toBe('daemon-restarted');
    const executions = desktopStore.executionsForDesktop('d1');
    expect(executions.find((e) => e.id === executionId)?.endTime).toBeDefined();
    // The ended block IS the tombstone — its pane marker shows the loss with Restart and Dismiss.
    // A second tombstone block beside it showed the same loss twice.
    expect(executions.some((e) => e.lostSessionId === 'p-htop')).toBe(false);
  });

  it('is left to its own exit event when the SAME daemon simply does not list it', async () => {
    const executionId = await startHtopThenReconnect('daemon-A', { verdict: 'exited' });

    expect(interruptions.reasonFor('p-htop')).toBeUndefined();
    expect(desktopStore.executionsForDesktop('d1').find((e) => e.id === executionId)?.endTime).toBeUndefined();
    expect(sent('desktop:forgetAttachment')).toEqual([]);
  });

  it('is left to its own exit event, unreported, when the backend cannot verify it either', async () => {
    // The block on screen is the live view; only a proven restart ends it from here.
    const executionId = await startHtopThenReconnect('daemon-A', { verdict: 'unverified' });

    expect(interruptions.reasonFor('p-htop')).toBeUndefined();
    expect(desktopStore.executionsForDesktop('d1').find((e) => e.id === executionId)?.endTime).toBeUndefined();
    expect(sent('desktop:forgetAttachment')).toEqual([]);
  });
});

// --- F10: overlapping lists settle on their own replies ---

describe('two liveness lists in flight', () => {
  it('each carries its own correlation id', async () => {
    answerActiveList();
    emit('desktop:restored', {
      desktops: [
        desktopWire({
          attachments: [{ id: 'p-a', kind: 'pty', command: 'top', ownerProcessId: 'proc-1',
            daemonInstanceId: 'daemon-A' }]
        }),
        desktopWire({
          id: 'd2', name: 'Desktop 2', isActive: false, sortOrder: 1,
          foregroundProcessId: 'proc-2',
          processes: [{ id: 'proc-2', name: 'PowerShell', type: 'powershell',
            state: 'running', isForeground: true, sourceKind: 'local' }],
          attachments: [{ id: 'p-b', kind: 'pty', command: 'htop', ownerProcessId: 'proc-2',
            daemonInstanceId: 'daemon-A' }]
        })
      ]
    });
    await settle();

    const ids = sent('sm:list-processes').map((p) => p.correlationId);
    expect(ids.filter(Boolean)).toHaveLength(ids.length);
    expect(new Set(ids).size).toBe(ids.length);
  });
});

// --- F12: cleanup leaves nothing behind ---

describe('cleanup', () => {
  it('clears the Detached list and the restore surface as well as the tabs', async () => {
    answerActiveList();
    emit('desktop:restored', {
      desktops: [desktopWire(), desktopWire({ id: 'd-det', name: 'Detached', detachedAt: 'now' })]
    });
    await settle();
    expect(desktopStore.detachedDesktops).toHaveLength(1);

    desktopStore.cleanup();

    expect(desktopStore.detachedDesktops).toHaveLength(0);
    expect(desktopStore.desktops).toHaveLength(0);
    expect(restoreStatus.phase).toBe('idle');
    expect(restoreStatus.verifyFailures).toHaveLength(0);
  });
});

// --- A desktop opened from a host's whole list joins the tabs once ---

describe('opening one desktop from a payload that lists the whole host', () => {
  /**
   * desktop-sync's `remote.open(id, rows)` hands over every row a `desktop.changed` carried. After
   * "Replace all" the restarted daemons announce their desktops again, and restore rendered the
   * whole list and inserted the FIRST one: a desktop that was already a tab went into the list a
   * second time, and the duplicate key broke every `{#each desktops}` — the rail and the window
   * both stopped drawing ("Cannot read properties of undefined (reading 'prev')").
   */
  it('adds only the named desktop, and never a second copy of an open tab', async () => {
    answerActiveList();
    const correlationId = sent('desktop:restore')[0].correlationId as string;
    emit('desktop:restored', { correlationId, desktops: [desktopWire()] });
    await settle();
    expect(desktopStore.desktops.map((d) => d.id)).toEqual(['d1']);

    const d2 = desktopWire({
      id: 'd2', name: 'Desktop 2', sortOrder: 1, isActive: false, foregroundProcessId: 'proc-2',
      processes: [{ id: 'proc-2', name: 'PowerShell', type: 'powershell', state: 'running', isForeground: true, sourceKind: 'local' }]
    });
    desktopStore.remote.open('d2', [desktopWire(), d2]);
    await settle();

    expect(desktopStore.desktops.map((d) => d.id)).toEqual(['d1', 'd2']);
    expect(desktopStore.activeDesktopId).toBe('d1');
  });
});
