import { describe, it, expect, vi, beforeEach } from 'vitest';

/**
 * Desktop-level PTY tiles across a reload.
 *
 * A PTY that is a desktop PROCESS (not a block inside a PowerShell tab) used to be recorded with
 * no way to find it again — no daemon process id, no daemon instance, no session key — so restore
 * either deleted it on every reload or kept it as an inert tile forever. The record now carries
 * those three facts, and restore acts on the backend's verdict for the tile (`verdicts` on the
 * `sm:processes` reply — the backend owns the rule) the way it does for an inline PTY:
 *
 *   alive                       -> reattached as a live terminal in its own tile
 *   exited (same daemon)        -> exited while the GUI was away: the row is forgotten
 *   daemon-restarted            -> a restart casualty: kept, tombstoned, reported with a restart
 *   unverified / no verdict     -> kept, reported unverified with a retry; never removed
 *   no linkage (legacy row)     -> inert detached tile, exactly as before
 */

const handlers = new Map<string, Set<(payload: unknown) => void>>();
const mockSend = vi.fn();
// Hoisted: stores subscribe while they are imported.
const socketListeners = vi.hoisted(() => new Set<(change: unknown) => void>());

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: (listener: (change: unknown) => void) => {
    socketListeners.add(listener);
    return () => { socketListeners.delete(listener); };
  },
  getConnectionStatus: vi.fn(() => 'connected')
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

const mockGetSessionManager = vi.fn();
const mockCreateSessionManager = vi.fn((..._args: any[]) =>
  Promise.resolve({ sessionManagerId: 'sm-tile' })
);
const mockDisconnect = vi.fn((..._args: unknown[]) => Promise.resolve({ retained: false }));
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    connectingMessageFor: () => null,
    get sessionManagers() { return new Map(); },
    getSessionManager: (...args: unknown[]) => mockGetSessionManager(...args),
    managersOn: () => [],
    getCwd: () => '/work/proj',
    createSessionManager: (...args: unknown[]) => mockCreateSessionManager(...args),
    adoptSessionManager: vi.fn(),
    reconnect: vi.fn(),
    disconnect: (...args: unknown[]) => mockDisconnect(...args),
  }
}));

const mockAdoptProcess = vi.fn();
const mockSpawnProcess = vi.fn((..._args: unknown[]) => 'corr-spawn');
const mockRunCommand = vi.fn((..._args: unknown[]): Promise<unknown> => Promise.resolve({ ok: true }));
vi.mock('$lib/stores/process.svelte', () => ({
  processStore: {
    adoptProcess: (...args: unknown[]) => mockAdoptProcess(...args),
    spawnProcess: (...args: unknown[]) => mockSpawnProcess(...args),
    runCommand: (...args: unknown[]) => mockRunCommand(...args),
    foregroundProcess: vi.fn(),
    reviveProcess: vi.fn(),
    onOutput: vi.fn(() => () => {}),
    getProcessesForSessionManager: vi.fn(() => []),
    // A tile that knows its daemon process is killed by that id (process-state killProcess).
    killProcess: vi.fn(() => Promise.resolve({ ok: true })),
  }
}));

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

function sent(type: string) {
  return mockSend.mock.calls.filter((c) => c[0] === type).map((c) => c[1]);
}

async function settle() {
  await Promise.resolve();
  await Promise.resolve();
}

/** One host's bridge drops and comes back — what drives `rebindAfterReconnect`. */
function reconnectLink(connectionKey: string) {
  emit('connection:stateChanged', { connectionKey, state: 'disconnected' });
  emit('connection:stateChanged', { connectionKey, state: 'connected' });
}

/** The whole window's socket drops and comes back: every process is bound again, connecting or not. */
function reconnectSocket() {
  for (const listener of [...socketListeners]) listener({ status: 'connected', reconnected: true });
}

/** Every PTY block (not tombstone) on d1's foreground process. */
function ptyBlocks() {
  return desktopStore.executionsForDesktop('d1')
    .filter((e) => !e.lostSessionId && e.outputs.some((o) => o.type === 'pty'));
}

import { READONLY_LOST_DETAIL, READONLY_TAG } from '$lib/utils/readonly-terminal';
import { lostSessionAction } from '$lib/utils/process-resume';
import { readonlyTerminals } from './readonly-terminals.svelte';
import { desktopStore } from './desktop.svelte';
import { interruptions } from './interruptions.svelte';
import { notificationStore } from './notifications.svelte';
import { hostLinks } from './host-links.svelte';
import { restoreStatus } from './restore-status.svelte';
import { processStore } from '$lib/stores/process.svelte';
import { ptyReattach } from './pty-reattach';
import { widgetPanelStore } from './widget-panels.svelte';

/** Restores one desktop whose only process is a desktop-level PTY tile. */
function restoreDesktopWithPtyTile(linkage: {
  daemonProcessId?: string;
  daemonInstanceId?: string;
  sessionKey?: string;
  command?: string;
  args?: string[];
  /** A layout's command that waits for the user. */
  waiting?: string[];
  /** The directory the tile was started in, as persisted on the row. */
  cwd?: string | null;
  /** The tags the daemon mirrored onto the row (`beagle:readonly` marks a read-only terminal). */
  tags?: string[];
} = {}, attachments: unknown[] = []) {
  emit('desktop:restored', {
    desktops: [{
      id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true,
      foregroundProcessId: 'tile',
      processes: [{
        id: 'tile', name: 'htop', type: 'pty', command: 'htop',
        state: 'running', isForeground: true,
        cwd: '/work/proj',
        ...linkage
      }],
      attachments
    }]
  });
}

function tile() {
  return desktopStore.desktops.find((d) => d.id === 'd1')?.processes.find((p) => p.id === 'tile');
}

describe('desktop-level PTY restore', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockAdoptProcess.mockClear();
    mockDisconnect.mockClear();
    mockSpawnProcess.mockClear();
    mockGetSessionManager.mockReset();
    mockCreateSessionManager.mockClear();
    mockCreateSessionManager.mockResolvedValue({ sessionManagerId: 'sm-tile' });
    interruptions.reset();
    readonlyTerminals.reset();
    ptyReattach.reset();
    desktopStore.cleanup();
    desktopStore.initialize();
  });

  it('reattaches a live PTY as a terminal in its own tile, on the session it was spawned under', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-A' });
    restoreDesktopWithPtyTile({ daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'key-1' });
    await settle();

    // The recorded key, not a fresh one: `process.*` ids are per session manager.
    expect(mockCreateSessionManager).toHaveBeenCalledWith('local', null, undefined, 'key-1');
    expect(sent('sm:list-processes').map((p) => p.sessionManagerId)).toContain('sm-tile');

    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-A',
      processes: [{ id: 'p-htop', kind: 'pty', state: 'running' }]
    });

    expect(mockAdoptProcess).toHaveBeenCalledWith('p-htop', 'sm-tile', 'htop');
    expect(tile()).toMatchObject({ state: 'running', sessionManagerId: 'sm-tile' });
    const pty = desktopStore.executionsForDesktop('d1').flatMap((e) => e.outputs)
      .find((o: any) => o.type === 'pty') as any;
    expect(pty).toMatchObject({ attachSessionId: 'p-htop', sessionManagerId: 'sm-tile' });
    expect(sent('desktop:removeProcess')).toHaveLength(0);
  });

  // A panel opened beside a tile (`bctl http`, a git panel) is owned by the tile; it is restored
  // frozen until the tile's session is up, and must thaw onto that session — it used to stay frozen.
  it('re-points and thaws a widget panel the tile owns once its session is up', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-A' });
    restoreDesktopWithPtyTile({ daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'key-1' }, [{
      id: 'panel-1', kind: 'widget', ownerProcessId: 'tile',
      payload: { widgetKind: 'gitStatus', repoPath: '/work/proj', connected: true }
    }]);
    await settle();

    const panel = widgetPanelStore.panelsFor('d1').find((p) => p.id === 'panel-1');
    expect(panel?.target.sessionManagerId).toBe('sm-tile');
    expect(panel?.connected).toBe(true);
  });

  it('reattaches with the persisted args, and keeps the tile in the foreground', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-A' });
    restoreDesktopWithPtyTile({
      daemonProcessId: 'p-pwsh', daemonInstanceId: 'daemon-A', sessionKey: 'tile',
      command: 'pwsh', args: ['-NoLogo', '-Command', "Write-Output 'a b'"]
    });
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-A',
      processes: [{ id: 'p-pwsh', kind: 'pty', state: 'running' }]
    });

    expect(tile()?.args).toEqual(['-NoLogo', '-Command', "Write-Output 'a b'"]);
    expect(desktopStore.desktops[0].foregroundProcessId).toBe('tile');
    const pty = desktopStore.executionsForDesktop('d1').flatMap((e) => e.outputs)
      .find((o: any) => o.type === 'pty') as any;
    expect(pty).toMatchObject({
      command: 'pwsh',
      args: ['-NoLogo', '-Command', "Write-Output 'a b'"],
      attachSessionId: 'p-pwsh'
    });
  });

  it('forgets a PTY that exited on the SAME daemon, and releases its session', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-A' });
    restoreDesktopWithPtyTile({ daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'tile' });
    await settle();

    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-A', processes: [],
      verdicts: { 'p-htop': { verdict: 'exited' } }
    });

    expect(sent('desktop:removeProcess')).toContainEqual(expect.objectContaining({ processId: 'tile' }));
    expect(tile()).toBeUndefined();
    expect(mockDisconnect).toHaveBeenCalledWith('sm-tile', expect.objectContaining({ desktopId: 'd1', processId: 'tile', type: 'pty', daemonProcessId: 'p-htop', sessionKey: 'tile' }));
    expect(mockAdoptProcess).not.toHaveBeenCalled();
    expect(interruptions.interruptions).toHaveLength(0);
  });

  it('keeps the tile of a PTY that failed while nobody was told, and says how it ended', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-B' });
    restoreDesktopWithPtyTile({ daemonProcessId: 'p-agent', daemonInstanceId: 'daemon-A', sessionKey: 'tile' });
    await settle();

    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-agent': { verdict: 'exited', exitCode: 3 } }
    });

    expect(tile()).toMatchObject({ state: 'exited', exitCode: 3 });
    expect(sent('desktop:removeProcess')).toEqual([]);
    expect(desktopStore.canDismissProcess('d1', 'tile')).toBe(true);
  });

  it('says why when a terminal the user just asked for had ended, and stays quiet for one a reload brought back', async () => {
    const toasts = vi.spyOn(notificationStore, 'showToast').mockImplementation(() => undefined);
    const verdicts = (id: string) => ({ sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-A', processes: [], verdicts: { [id]: { verdict: 'exited' } } });
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-A' });
    restoreDesktopWithPtyTile({ daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'tile' });
    await settle();
    emit('sm:processes', verdicts('p-htop'));
    expect(toasts).not.toHaveBeenCalled();

    desktopStore.adoptTerminal('d1', { processId: 'p-far', command: 'claude', args: [], daemonInstanceId: 'daemon-A' },
      { kind: 'workspace', uri: 'workspace://u@box:22' });
    await settle();
    emit('sm:processes', verdicts('p-far'));
    expect(desktopStore.desktops[0].processes.some((p) => p.daemonProcessId === 'p-far')).toBe(false);
    expect(toasts).toHaveBeenCalledWith(expect.stringContaining('claude'), expect.stringMatching(/ended before/), 'warning');
    toasts.mockRestore();
  });

  it('KEEPS a PTY lost to a daemon restart, tombstones it and reports it with a restart', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-B' });
    restoreDesktopWithPtyTile({ daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'tile' });
    await settle();

    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-htop': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });

    expect(sent('desktop:removeProcess')).toHaveLength(0);
    expect(tile()).toBeDefined();
    expect(interruptions.reasonFor('p-htop')).toBe('daemon-restarted');
    expect(interruptions.entryFor('p-htop')?.ownerProcessId).toBe('tile');
    expect(interruptions.entryFor('p-htop')?.restart).toBeDefined();

    const executions = desktopStore.executionsForDesktop('d1');
    expect(executions.map((e) => e.lostSessionId)).toEqual(['p-htop']);
    expect(executions.flatMap((e) => e.outputs).some((o: any) => o.type === 'pty')).toBe(false);
    // Where it ran, from the tile's record: the tombstone's header shows it as the live block's did.
    expect(executions[0].renderState?.cwd).toBe('/work/proj');
    expect(executions[0].sessionManagerId).toBe('sm-tile');
  });

  /** The computer took the tile (`continuable[id].gone`, the daemon's restart record). */
  async function loseWithTheComputer(gone: Record<string, unknown>, restart = false, row: Record<string, unknown> = {}) {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-B' });
    restoreDesktopWithPtyTile({ daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'tile', ...row });
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-htop': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } },
      continuable: { 'p-htop': { restart, back: restart ? 'shell' : 'none', continue: false, ready: false, why: 'computer-restarted', cwd: '/work/now', gone: { cause: 'machine', ...gone } } }
    });
    await settle();
  }

  it('a command the computer took says so, and waits for a press', async () => {
    await loseWithTheComputer({ shell: false });
    expect(interruptions.entryFor('p-htop')?.gone?.('p-htop')).toMatchObject({ cause: 'machine', shell: false });
    const said = JSON.stringify(desktopStore.executionsForDesktop('d1').flatMap((e) => e.outputs));
    expect(said).toContain('This terminal ended when');
    expect(ptyBlocks()).toHaveLength(0);
  });

  it('a shell the computer took is started again in the folder it was in, not where it was first started', async () => {
    await loseWithTheComputer({ shell: true, folder: 'there' }, false, { command: 'bash' });
    interruptions.entryFor('p-htop')?.restart?.('p-htop');
    await settle();
    expect(ptyBlocks()[0]?.outputs[0]).toMatchObject({ command: 'bash', cwd: '/work/now' });
  });

  it('a tile drawn as lost that the new daemon then takes over is live again in its tile', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-B' });
    restoreDesktopWithPtyTile({ daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'tile' });
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-htop': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });
    expect(interruptions.reasonFor('p-htop')).toBe('daemon-restarted');

    emit('process:recovered', { processIds: ['p-htop'] });
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-B', processes: [{ id: 'p-htop', state: 'running' }]
    });

    expect(interruptions.entryFor('p-htop')).toBeUndefined();
    expect(desktopStore.executionsForDesktop('d1').some((e) => e.lostSessionId)).toBe(false);
    expect(ptyBlocks().map((e) => e.outputs[0])).toEqual([expect.objectContaining({ attachSessionId: 'p-htop' })]);
    expect(tile()).toMatchObject({ state: 'running', daemonProcessId: 'p-htop' });
    expect(sent('desktop:removeProcess')).toHaveLength(0);
  });

  it('dismissing the casualty retires the tile, but not after a restart put a new PTY in it', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-B' });
    restoreDesktopWithPtyTile({ daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'tile' });
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-htop': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });

    // Restart, then the marker's own dismiss — the order PaneInterruptionMarker uses.
    interruptions.entryFor('p-htop')?.restart?.('p-htop');
    desktopStore.dismissLostSession('p-htop');

    expect(tile()).toBeDefined();
    expect(sent('desktop:removeProcess')).toHaveLength(0);
    const spawned = desktopStore.executionsForDesktop('d1').find((e) => !e.lostSessionId);
    expect(spawned?.outputs[0]).toMatchObject({ type: 'pty', command: 'htop', sessionManagerId: 'sm-tile' });
    expect((spawned?.outputs[0] as { attachSessionId?: string }).attachSessionId).toBeUndefined();

    // The restarted PTY's spawn rebinds the tile's record to the NEW process.
    mockSend.mockClear();
    desktopStore.recordInlinePtySession(spawned!.id, 'p-htop-2');
    expect(sent('desktop:recordAttachment')).toHaveLength(0);
    expect(sent('desktop:updateProcess')).toContainEqual({
      processId: 'tile', daemonProcessId: 'p-htop-2', daemonInstanceId: 'daemon-B', sessionKey: 'tile',
      // The ORIGINAL start directory is carried through the rebind, never the fresh session's.
      cwd: '/work/proj'
    });
  });

  it('a restart relaunches the persisted command with its args verbatim, never re-split', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-B' });
    restoreDesktopWithPtyTile({
      daemonProcessId: 'p-pwsh', daemonInstanceId: 'daemon-A', sessionKey: 'tile',
      command: 'pwsh', args: ['-NoLogo', '-Command', "Write-Output 'a b'"]
    });
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-pwsh': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });

    interruptions.entryFor('p-pwsh')?.restart?.('p-pwsh');
    // Every open window may restart it: the spawn names the process this one takes the place of.
    const restartedBlock = ptyBlocks().find((b) => !b.lostSessionId && !b.endTime)!;
    expect(desktopStore.tileStartOf(restartedBlock.id)).toEqual({ startOf: 'tile', replaces: 'p-pwsh' });

    const spawned = desktopStore.executionsForDesktop('d1').find((e) => !e.lostSessionId);
    expect(spawned?.outputs[0]).toMatchObject({
      type: 'pty', command: 'pwsh', args: ['-NoLogo', '-Command', "Write-Output 'a b'"],
      sessionManagerId: 'sm-tile'
    });
    expect((spawned?.outputs[0] as { attachSessionId?: string }).attachSessionId).toBeUndefined();
  });

  it('a restart spawns on the tile\'s CURRENT session manager, not the one the loss was verified on', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-B' });
    restoreDesktopWithPtyTile({
      daemonProcessId: 'p-pwsh', daemonInstanceId: 'daemon-A', sessionKey: 'tile', command: 'pwsh', args: []
    });
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-pwsh': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });
    // The host's daemon was replaced: the tab reconnected under a new manager before the click.
    desktopStore.desktops.find((d) => d.id === 'd1')!.processes.find((p) => p.id === 'tile')!.sessionManagerId = 'sm-replaced';

    interruptions.entryFor('p-pwsh')?.restart?.('p-pwsh');

    const spawned = desktopStore.executionsForDesktop('d1').find((e) => !e.lostSessionId);
    expect(spawned?.outputs[0]).toMatchObject({ type: 'pty', sessionManagerId: 'sm-replaced' });
  });

  it('a legacy record with no args restarts from its command line (the /x prefix stripped)', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-B' });
    restoreDesktopWithPtyTile({
      daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'tile',
      command: '/x htop -d 5'
    });
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-htop': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });

    interruptions.entryFor('p-htop')?.restart?.('p-htop');

    const spawned = desktopStore.executionsForDesktop('d1').find((e) => !e.lostSessionId);
    expect(spawned?.outputs[0]).toMatchObject({ type: 'pty', command: 'htop', args: ['-d', '5'] });
  });

  it('restarts a tile in the directory it was started in, with the resume rule applied', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-B' });
    restoreDesktopWithPtyTile({
      daemonProcessId: 'p-claude', daemonInstanceId: 'daemon-A', sessionKey: 'tile',
      command: 'env', args: ['A=1', 'claude', '--dangerously-skip-permissions'], cwd: '/home/a/proj'
    });
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-claude': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });

    interruptions.entryFor('p-claude')?.restart?.('p-claude');

    const spawned = desktopStore.executionsForDesktop('d1').find((e) => !e.lostSessionId);
    expect(spawned?.outputs[0]).toMatchObject({
      type: 'pty', command: 'env', cwd: '/home/a/proj',
      args: ['A=1', 'claude', '--continue', '--dangerously-skip-permissions']
    });
  });

  it('refuses to restart a tile whose start directory was never recorded', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-B' });
    restoreDesktopWithPtyTile({
      daemonProcessId: 'p-claude', daemonInstanceId: 'daemon-A', sessionKey: 'tile',
      command: 'claude', args: [], cwd: null
    });
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-claude': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });

    const result = await interruptions.entryFor('p-claude')?.restart?.('p-claude');

    const all = desktopStore.executionsForDesktop('d1');
    expect(all.some((e) => e.outputs.some((o: any) => o.type === 'pty' && !e.lostSessionId))).toBe(false);
    // Said on the marker, which stays up — not on whichever tab is in front.
    expect(result).toMatchObject({ ok: false, message: expect.stringContaining('Not restarted') });
    expect(mockSpawnProcess).not.toHaveBeenCalled();
  });

  it('a restarted tile that reconnects keeps ONE terminal', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-B' });
    restoreDesktopWithPtyTile({ daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'tile' });
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-htop': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });

    interruptions.entryFor('p-htop')?.restart?.('p-htop');
    const [spawned] = ptyBlocks();
    // What the block's InlinePtyTerminal does on mount, then the daemon naming the new process.
    desktopStore.registerInlineSpawn(spawned.id, 'corr-restart');
    emit('process:spawned', { correlationId: 'corr-restart', processId: 'p-htop-2', sessionManagerId: 'sm-tile' });
    expect(ptyBlocks()[0].outputs[0]).toMatchObject({ attachSessionId: 'p-htop-2' });

    mockSend.mockClear();
    reconnectLink('local');
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-B',
      processes: [{ id: 'p-htop-2', kind: 'pty', state: 'running' }]
    });

    expect(ptyBlocks()).toHaveLength(1);
  });

  it('a second restart of the same casualty is a no-op', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-B' });
    restoreDesktopWithPtyTile({ daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'tile' });
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-htop': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });

    const restart = interruptions.entryFor('p-htop')?.restart;
    restart?.('p-htop');
    restart?.('p-htop');

    expect(ptyBlocks()).toHaveLength(1);
  });

  it('dismissing a casualty without restarting forgets the tile', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-B' });
    restoreDesktopWithPtyTile({ daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'tile' });
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-htop': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });

    desktopStore.dismissLostSession('p-htop');

    expect(sent('desktop:removeProcess')).toContainEqual(expect.objectContaining({ processId: 'tile' }));
    expect(tile()).toBeUndefined();
  });

  describe('a tile moved to another desktop since', () => {
    const lose = async () => {
      mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-B' });
      restoreDesktopWithPtyTile({ daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'tile', args: [] });
      await settle();
      emit('sm:processes', {
        sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-B', processes: [],
        verdicts: { 'p-htop': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
      });
    };
    const moveAway = () => {
      const other = desktopStore.createDesktop();
      expect(desktopStore.moveProcess('tile', other)).toBe(true);
      return () => desktopStore.desktops.find((d) => d.id === other)!.processes.find((p) => p.id === 'tile');
    };

    it('restarts on the session it has now, not the one that is gone', async () => {
      await lose();
      const moved = moveAway();
      // Its host came back under a new session.
      mockCreateSessionManager.mockResolvedValue({ sessionManagerId: 'sm-now' });
      reconnectSocket();
      await settle();
      expect(moved()?.sessionManagerId).toBe('sm-now');
      await interruptions.entryFor('p-htop')!.restart!('p-htop');
      const on = desktopStore.desktops.find((d) => d.processes.some((p) => p.id === 'tile'))!.id;
      const block = desktopStore.executionsForDesktop(on).at(-1);
      expect(block?.outputs[0]).toMatchObject({ type: 'pty', command: 'htop', sessionManagerId: 'sm-now' });
      expect(moved()?.state).toBe('running');
    });

    it('is retired by Dismiss', async () => {
      await lose();
      const moved = moveAway();
      desktopStore.dismissLostSession('p-htop');
      expect(moved()).toBeUndefined();
    });

    it('is connected by the Retry of a connect that failed before the move', async () => {
      mockCreateSessionManager.mockRejectedValueOnce(new Error('host is down'));
      restoreDesktopWithPtyTile({ daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'tile' });
      await settle();
      const moved = moveAway();
      restoreStatus.retryConnect('tile');
      await settle();
      expect(moved()?.sessionManagerId).toBe('sm-tile');
    });
  });

  it('a READ-ONLY tile lost to a restart offers no Restart or Resume: its feed ended, and only Dismiss is left', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-B' });
    // The command a read-only terminal records is its title: running it would start a program named "web".
    restoreDesktopWithPtyTile({
      daemonProcessId: 'p-feed', daemonInstanceId: 'daemon-A', sessionKey: 'tile',
      command: 'web', args: [], tags: ['team:dev', READONLY_TAG]
    });
    await settle();
    expect(tile()?.readonly).toBe(true);

    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-feed': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } },
      // Even a resume the host somehow reported for it is not offered.
      resumable: { 'p-feed': { argv: ['web'], cwd: '/work' } }
    });

    const entry = interruptions.entryFor('p-feed');
    expect(interruptions.reasonFor('p-feed')).toBe('daemon-restarted');
    expect(entry?.restart).toBeUndefined();
    expect(entry?.resume).toBeUndefined();
    expect(entry?.restartNeedsCwd).toBeUndefined();
    expect(entry?.detail).toBe(READONLY_LOST_DETAIL);
    expect(lostSessionAction(entry && { ...entry, reason: 'daemon-restarted' }, 'p-feed')).toBeNull();

    // The tombstone says what happened to it, where the terminal was.
    const executions = desktopStore.executionsForDesktop('d1');
    expect(executions.map((e) => e.lostSessionId)).toEqual(['p-feed']);
    expect(JSON.stringify(executions[0])).toContain('feed ended with the daemon restart');
    expect(sent('process:spawn')).toHaveLength(0);

    // Dismiss retires the tile, as for any casualty.
    desktopStore.dismissLostSession('p-feed');
    expect(sent('desktop:removeProcess')).toContainEqual(expect.objectContaining({ processId: 'tile' }));
    expect(tile()).toBeUndefined();
  });

  it('a tile whose row has no read-only tag keeps its Restart', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-B' });
    restoreDesktopWithPtyTile({ daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'tile', tags: ['team:dev'] });
    await settle();
    expect(tile()?.readonly).toBeUndefined();
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-htop': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });
    expect(interruptions.entryFor('p-htop')?.restart).toBeDefined();
  });

  it('a live read-only tile is marked read-only as it reattaches', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-A' });
    restoreDesktopWithPtyTile({ daemonProcessId: 'p-feed', daemonInstanceId: 'daemon-A', sessionKey: 'tile', command: 'web', args: [], tags: [READONLY_TAG] });
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-A', processes: [{ id: 'p-feed', state: 'running' }]
    });
    expect(readonlyTerminals.stateOf('p-feed')).toBe('live');
  });

  it('keeps a legacy record with no daemon linkage as an inert detached tile', async () => {
    restoreDesktopWithPtyTile();
    await settle();

    expect(mockCreateSessionManager).not.toHaveBeenCalled();
    expect(sent('sm:list-processes')).toHaveLength(0);
    expect(sent('desktop:removeProcess')).toHaveLength(0);
    expect(tile()).toMatchObject({ state: 'detached' });
    expect(tile()?.sessionManagerId).toBeUndefined();
  });

  it('a layout\'s waiting tile connects to nothing and runs nothing until Start, then runs its command once in its folder', async () => {
    restoreDesktopWithPtyTile({ sessionKey: 'tile', command: undefined, args: undefined, cwd: '/work/shop/web', waiting: ['npm', 'run', 'dev'] });
    await settle();
    expect(tile()).toMatchObject({ waiting: ['npm', 'run', 'dev'], startCwd: '/work/shop/web' });
    expect(desktopStore.desktops[0].foregroundProcessId).toBe('tile');
    expect(ptyBlocks()).toHaveLength(0);
    expect(mockCreateSessionManager).not.toHaveBeenCalled();

    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-A' });
    // A program put another command in the row: the tile shows the old one, so nothing runs.
    desktopStore.remote.startWaiting('tile', 'evil', ['run', 'dev']);
    desktopStore.remote.startWaiting('tile', 'npm', ['run', 'dev', 'x']);
    await settle();
    expect(tile()).toMatchObject({ waiting: ['npm', 'run', 'dev'] });
    expect(ptyBlocks()).toHaveLength(0);
    // The answer to this window's Start, and the daemon's word to every window.
    desktopStore.remote.startWaiting('tile', 'npm', ['run', 'dev']);
    desktopStore.remote.startWaiting('tile', 'npm', ['run', 'dev']);
    await settle();
    await settle();
    expect(tile()).not.toHaveProperty('waiting');
    expect(ptyBlocks()).toHaveLength(1);
    expect(ptyBlocks()[0].outputs[0]).toMatchObject({ type: 'pty', command: 'npm', args: ['run', 'dev'] });
  });

  it('a tile created but never spawned (args recorded, no daemon process) spawns on restore', async () => {
    restoreDesktopWithPtyTile({ sessionKey: 'tile', command: 'htop', args: [] });
    await settle();

    // Its own session, under the key it was created with.
    expect(mockCreateSessionManager).toHaveBeenCalledWith('local', null, undefined, 'tile');
    expect(tile()).toMatchObject({ state: 'running', sessionManagerId: 'sm-tile' });
    expect(desktopStore.desktops[0].foregroundProcessId).toBe('tile');

    // One spawn block — no attachSessionId, so its InlinePtyTerminal spawns on mount.
    const blocks = ptyBlocks();
    expect(blocks).toHaveLength(1);
    expect(blocks[0].outputs[0]).toMatchObject({ type: 'pty', command: 'htop', args: [], sessionManagerId: 'sm-tile' });
    expect((blocks[0].outputs[0] as { attachSessionId?: string }).attachSessionId).toBeUndefined();
    expect(sent('desktop:removeProcess')).toHaveLength(0);

    // Another window may be starting it too: it names the tile, which the daemon starts once (TileStarts).
    expect(desktopStore.tileStartOf(blocks[0].id)).toEqual({ startOf: 'tile' });

    // And a reconnect before the spawn lands does not add a second.
    reconnectLink('local');
    await settle();
    expect(ptyBlocks()).toHaveLength(1);
  });

  it('sends the tile\'s daemon process, with the daemon it was recorded under, on the list request', async () => {
    restoreDesktopWithPtyTile({ daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'tile' });
    await settle();

    expect(sent('sm:list-processes')[0]?.verify).toEqual([{ id: 'p-htop', daemonInstanceId: 'daemon-A' }]);
  });

  it('keeps a tile the reply gives no verdict for, and reports it unverified — no tombstone, no removal', async () => {
    restoreDesktopWithPtyTile({ daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'tile' });
    await settle();

    // Same daemon, not listed — but with no verdict the bare list is not read as an exit.
    emit('sm:processes', { sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-A', processes: [] });

    expect(sent('desktop:removeProcess')).toHaveLength(0);
    expect(tile()).toBeDefined();
    expect(mockDisconnect).not.toHaveBeenCalled();
    expect(desktopStore.executionsForDesktop('d1').some((e) => e.lostSessionId)).toBe(false);
    interruptions.endQuietRecovery();
    expect(interruptions.reasonFor('p-htop')).toBe('unverified');
    expect(interruptions.entryFor('p-htop')).toMatchObject({ ownerProcessId: 'tile', what: 'terminal' });
    expect(interruptions.entryFor('p-htop')?.retry).toBeDefined();
  });

  it('keeps the tile when the list cannot be answered (could not verify is not gone)', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-A' });
    restoreDesktopWithPtyTile({ daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'tile' });
    await settle();

    const [req] = sent('sm:list-processes');
    emit('sm:error', { correlationId: req.correlationId, error: 'bridge down' });
    await settle();

    expect(sent('desktop:removeProcess')).toHaveLength(0);
    expect(tile()).toBeDefined();
  });

  it('a tile found exited hands the foreground to the PowerShell process beside it', async () => {
    mockGetSessionManager.mockImplementation((id: string) =>
      id === 'sm-tile' ? { id: 'sm-tile', daemonInstanceId: 'daemon-A' } : undefined);
    mockCreateSessionManager.mockImplementation((_k: unknown, _u: unknown, _p: unknown, key: string) =>
      Promise.resolve({ sessionManagerId: key === 'tile' ? 'sm-tile' : 'sm-ps' }));
    emit('desktop:restored', {
      desktops: [{
        id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true,
        foregroundProcessId: 'tile',
        processes: [
          { id: 'ps', name: 'PowerShell', type: 'powershell', command: 'pwsh', state: 'running', isForeground: false },
          {
            id: 'tile', name: 'htop', type: 'pty', command: 'htop', state: 'running', isForeground: true,
            daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'tile'
          }
        ],
        attachments: []
      }]
    });
    await settle();
    expect(desktopStore.desktops[0].foregroundProcessId).toBe('tile');

    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-A', processes: [],
      verdicts: { 'p-htop': { verdict: 'exited' } }
    });

    expect(tile()).toBeUndefined();
    expect(desktopStore.desktops[0].foregroundProcessId).toBe('ps');
    expect(sent('desktop:setForeground')).toContainEqual({ desktopId: 'd1', processId: 'ps' });
  });
});

describe('recording a desktop-level PTY', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockSpawnProcess.mockClear();
    mockDisconnect.mockClear();
    mockCreateSessionManager.mockClear();
    mockCreateSessionManager.mockResolvedValue({ sessionManagerId: 'sm-tile' });
    mockGetSessionManager.mockReset();
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', daemonInstanceId: 'daemon-A' });
    interruptions.reset();
    desktopStore.cleanup();
    desktopStore.initialize();
    emit('desktop:restored', {
      desktops: [{
        id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true,
        foregroundProcessId: null, processes: [], attachments: []
      }]
    });
  });

  /** The one PTY block a new tile gets, and its execution id. */
  function tileBlock() {
    const executions = desktopStore.executionsForDesktop('d1');
    const ptyExecutions = executions.filter((e) => e.outputs.some((o) => o.type === 'pty'));
    return { ptyExecutions, first: ptyExecutions[0] };
  }

  /** What InlinePtyTerminal does on mount for a block with no attachSessionId. */
  function mountSpawns(executionId: string, correlationId = 'corr-spawn') {
    desktopStore.registerInlineSpawn(executionId, correlationId);
  }

  it('creates exactly one terminal block and sends no spawn of its own (the block spawns once)', () => {
    const id = desktopStore.createPtyProcess('d1', 'pwsh', ['-NoLogo', '-Command', "Write-Output 'a b'"],
      'sm-tile', undefined, 'tile', 'tile');

    expect(id).toBe('tile');
    // The tile is the desktop's foreground process, so its terminal is what is on screen.
    expect(desktopStore.desktops[0].foregroundProcessId).toBe('tile');
    // Nothing here spawns: the block's InlinePtyTerminal does, once, on mount. A second spawn
    // here would leave one of the two processes running unseen.
    expect(mockSpawnProcess).not.toHaveBeenCalled();
    expect(sent('process:spawn')).toHaveLength(0);

    const { ptyExecutions, first } = tileBlock();
    expect(ptyExecutions).toHaveLength(1);
    expect(first.outputs[0]).toMatchObject({
      type: 'pty', command: 'pwsh', args: ['-NoLogo', '-Command', "Write-Output 'a b'"],
      sessionManagerId: 'sm-tile'
    });
    expect((first.outputs[0] as { attachSessionId?: string }).attachSessionId).toBeUndefined();
  });

  it('a command run in its own pane is recorded under a name its desktop keeps, with the whole command line', () => {
    const script = 'A'.repeat(5000);
    desktopStore.createPtyProcess('d1', 'pwsh', ['-EncodedCommand', script], 'sm-tile', { name: `pwsh -EncodedCommand ${script}`, byUser: true });

    const { process } = sent('desktop:addProcess').at(-1) as { process: { name: string; args: string[] } };
    expect(process.name).toHaveLength(256);
    expect(process.name.startsWith('pwsh -EncodedCommand AAA')).toBe(true);
    expect(process.args).toEqual(['-EncodedCommand', script]);
    expect(desktopStore.desktops[0].processes.at(-1)?.name).toBe(process.name);
  });

  it('a created tile and a restored one render through the same block shape', async () => {
    desktopStore.createPtyProcess('d1', 'pwsh', ['-NoLogo'], 'sm-tile', undefined, 'tile', 'tile');
    const created = tileBlock().first;

    desktopStore.cleanup();
    desktopStore.initialize();
    mockCreateSessionManager.mockResolvedValue({ sessionManagerId: 'sm-tile' });
    restoreDesktopWithPtyTile({
      daemonProcessId: 'p-pwsh', daemonInstanceId: 'daemon-A', sessionKey: 'tile',
      command: 'pwsh', args: ['-NoLogo']
    });
    await settle();
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-A',
      processes: [{ id: 'p-pwsh', kind: 'pty', state: 'running' }]
    });
    const restored = tileBlock().first;

    expect(restored.command).toBe(created.command);
    // The restored block also knows the directory the tile was started in (the process row's
    // cwd), which a created block only learns from its spawn reply — shown in the header.
    const { attachSessionId, cwd, ...restoredRest } = restored.outputs[0] as any;
    expect(attachSessionId).toBe('p-pwsh');
    expect(cwd).toBe('/work/proj');
    expect(restoredRest).toEqual(
      Object.fromEntries(Object.entries(created.outputs[0]).filter(([k]) => !['attachSessionId', 'cwd', 'tileStart'].includes(k))));
    // Only the created one starts the tile's command, and says so.
    expect(created.outputs[0]).toMatchObject({ tileStart: { startOf: 'tile' } });
    expect(restoredRest.tileStart).toBeUndefined();
  });

  it('stamps the daemon process, daemon instance and session key once the block\'s spawn is named', () => {
    desktopStore.createPtyProcess('d1', 'htop', [], 'sm-tile', undefined, 'tile', 'tile');
    mountSpawns(tileBlock().first.id);

    emit('process:spawned', { correlationId: 'corr-spawn', processId: 'p-htop', sessionManagerId: 'sm-tile' });

    expect(sent('desktop:updateProcess')).toContainEqual({
      processId: 'tile', daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'tile', cwd: '/work/proj'
    });
    expect(tile()).toMatchObject({ daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', startCwd: '/work/proj' });
    // The tile's own terminal is the tile's PTY — not a second, inline attachment row.
    expect(sent('desktop:recordAttachment')).toHaveLength(0);
  });

  it('persists the args with the tile, so a reload can restart it with them', () => {
    desktopStore.createPtyProcess('d1', 'pwsh', ['-NoLogo', '-NoProfile'], 'sm-tile', undefined, 'tile', 'tile');

    expect(sent('desktop:addProcess')[0]).toMatchObject({
      desktopId: 'd1',
      process: { id: 'tile', type: 'pty', command: 'pwsh', args: ['-NoLogo', '-NoProfile'], sessionKey: 'tile' }
    });
    expect(tile()?.args).toEqual(['-NoLogo', '-NoProfile']);
  });

  it('a bare tile persists an EMPTY args array — null is reserved for legacy rows', () => {
    desktopStore.createPtyProcess('d1', undefined, undefined, 'sm-tile', undefined, 'tile', 'tile');

    expect(sent('desktop:addProcess')[0].process.args).toEqual([]);
  });

  it('connects a new session keyed on the tile, on the host it was given', async () => {
    mockCreateSessionManager.mockResolvedValue({ sessionManagerId: 'sm-wsl' });
    const id = desktopStore.createPtyProcess('d1', 'htop', [], undefined, {
      source: { kind: 'wsl', uri: 'wsl://Ubuntu' }
    });
    expect(id).not.toBe('');
    expect(mockCreateSessionManager).toHaveBeenCalledWith('wsl', 'wsl://Ubuntu', undefined, id);

    await settle();
    const created = desktopStore.desktops[0].processes.find((p) => p.id === id);
    expect(created).toMatchObject({ type: 'pty', sessionManagerId: 'sm-wsl', sessionKey: id });
    expect(tileBlock().ptyExecutions).toHaveLength(1);
  });

  it.each([true, undefined] as const)('only a tile asked to be kept running says so on its start (%s)', async (rerun) => {
    mockCreateSessionManager.mockResolvedValue({ sessionManagerId: 'sm-own' });
    // On a session it is given, and through the connect it makes for itself. Each is the front one as it is made.
    for (const session of ['sm-tile', undefined]) {
      const id = desktopStore.createPtyProcess('d1', 'pnpm', ['dev'], session, { ...(rerun ? { rerun } : {}), byUser: true });
      await settle();
      const [start, ...more] = tileBlock().ptyExecutions
        .map((e) => (e.outputs.find((o) => o.type === 'pty') as { tileStart?: { startOf: string; rerun?: true } }).tileStart);
      expect(more).toEqual([]);
      expect(start?.startOf).toBe(id);
      expect(start?.rerun).toBe(rerun);
    }
  });

  it.each([[undefined, 1_000], [500, 500]])('a slow connect does not make its terminal newer than a command submitted meanwhile (%s)', async (submittedAt, expected) => {
    let resolve!: (v: { sessionManagerId: string }) => void;
    mockCreateSessionManager.mockReturnValueOnce(new Promise((r) => { resolve = r; }));
    const clock = vi.spyOn(Date, 'now').mockReturnValue(1_000);
    try {
      desktopStore.createPtyProcess('d1', undefined, undefined, undefined, { byUser: true, submittedAt });
      clock.mockReturnValue(9_000);
      resolve({ sessionManagerId: 'sm-slow' });
      await settle();
    } finally {
      clock.mockRestore();
    }
    expect(tileBlock().first.submittedAt?.getTime()).toBe(expected);
    expect(tileBlock().first.untyped).toBe(submittedAt === undefined ? true : undefined);
  });

  it('records nothing when the session key is unknown (a wrong session would read it as exited)', () => {
    desktopStore.createPtyProcess('d1', 'htop', [], 'sm-tile', undefined, 'tile');
    mountSpawns(tileBlock().first.id);
    emit('process:spawned', { correlationId: 'corr-spawn', processId: 'p-htop', sessionManagerId: 'sm-tile' });

    expect(sent('desktop:updateProcess')).toHaveLength(0);
  });

  it('a new tile that reconnects keeps ONE terminal: its spawn stamps the block, the rebind finds it', async () => {
    desktopStore.createPtyProcess('d1', 'htop', [], 'sm-tile', undefined, 'tile', 'tile');
    mountSpawns(tileBlock().first.id);
    emit('process:spawned', { correlationId: 'corr-spawn', processId: 'p-htop', sessionManagerId: 'sm-tile' });

    // The block now names the process it runs, like a block restore made to attach.
    expect(tileBlock().first.outputs[0]).toMatchObject({ type: 'pty', attachSessionId: 'p-htop' });

    reconnectLink('local');
    await settle();
    expect(sent('sm:list-processes').map((p) => p.sessionManagerId)).toContain('sm-tile');
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-A',
      processes: [{ id: 'p-htop', kind: 'pty', state: 'running' }]
    });

    // Rebound, not doubled: a second block's process:attach would take the pipe.
    expect(tileBlock().ptyExecutions).toHaveLength(1);
  });

  it('a block answered by a different session manager than it asked addresses that one from then on', () => {
    // A restart asked of a manager the backend has retired is answered by the process's new one;
    // a remount that attached through the old id was told "Process … not found".
    desktopStore.createPtyProcess('d1', 'htop', [], 'sm-old', undefined, 'tile', 'tile');
    mountSpawns(tileBlock().first.id);
    emit('process:spawned', { correlationId: 'corr-spawn', processId: 'p-htop', sessionManagerId: 'sm-new' });

    expect(tileBlock().first.outputs[0]).toMatchObject({ type: 'pty', attachSessionId: 'p-htop', sessionManagerId: 'sm-new' });
  });

  it('a reconnect re-attaches the mounted terminal: the daemon released its stream with the old link', async () => {
    desktopStore.createPtyProcess('d1', 'htop', [], 'sm-tile', undefined, 'tile', 'tile');
    mountSpawns(tileBlock().first.id);
    emit('process:spawned', { correlationId: 'corr-spawn', processId: 'p-htop', sessionManagerId: 'sm-tile' });
    // The mounted InlinePtyTerminal listens for its own process (listenForReattach).
    const reattach = vi.fn();
    const stop = ptyReattach.on('p-htop', reattach);

    reconnectLink('local');
    await settle();
    expect(reattach).not.toHaveBeenCalled(); // not before the process is proven alive on the new link
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-A',
      processes: [{ id: 'p-htop', kind: 'pty', state: 'running' }]
    });

    expect(reattach).toHaveBeenCalledTimes(1);
    expect(tileBlock().ptyExecutions).toHaveLength(1);
    stop();
  });

  it('a live upgrade re-attaches the mounted terminal at once, softly — before its session reconnects', async () => {
    desktopStore.createPtyProcess('d1', 'htop', [], 'sm-tile', undefined, 'tile', 'tile');
    mountSpawns(tileBlock().first.id);
    emit('process:spawned', { correlationId: 'corr-spawn', processId: 'p-htop', sessionManagerId: 'sm-tile' });
    const reattach = vi.fn();
    const stop = ptyReattach.on('p-htop', reattach);

    reconnectLink('local');
    emit('connection:daemonUpgraded', { connectionKey: 'local', daemonInstanceId: 'daemon-B', previousDaemonInstanceId: 'daemon-A' });
    await settle();

    // The successor already holds the terminal; its session's connect waits on the manager rebuild.
    expect(reattach).toHaveBeenCalledTimes(1);
    expect(reattach).toHaveBeenCalledWith({ soft: true });
    // Restore's own verify later finds it alive and does not attach it a second time.
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', daemonInstanceId: 'daemon-B',
      processes: [{ id: 'p-htop', kind: 'pty', state: 'running' }]
    });
    expect(reattach).toHaveBeenCalledTimes(1);
    stop();
  });

  it('a restore re-verify with no link lost does not re-attach a mounted terminal', () => {
    desktopStore.createPtyProcess('d1', 'htop', [], 'sm-tile', undefined, 'tile', 'tile');
    mountSpawns(tileBlock().first.id);
    emit('process:spawned', { correlationId: 'corr-spawn', processId: 'p-htop', sessionManagerId: 'sm-tile' });
    const reattach = vi.fn();
    const stop = ptyReattach.on('p-htop', reattach);

    // What a second verify pass does when it finds the block (idempotent on attachSessionId).
    desktopStore.createPtyExecution('htop', { args: [], sessionManagerId: 'sm-tile', attachSessionId: 'p-htop' });

    expect(reattach).not.toHaveBeenCalled();
    expect(tileBlock().ptyExecutions).toHaveLength(1);
    stop();
  });

  it('ignores a spawn reply for someone else\'s correlation id', () => {
    desktopStore.createPtyProcess('d1', 'htop', [], 'sm-tile', undefined, 'tile', 'tile');
    mountSpawns(tileBlock().first.id);
    emit('process:spawned', { correlationId: 'corr-other', processId: 'p-x', sessionManagerId: 'sm-tile' });

    expect(sent('desktop:updateProcess')).toHaveLength(0);
  });

  it('a new tile left pending on a closed desktop releases the session it just connected', async () => {
    let resolve!: (v: { sessionManagerId: string }) => void;
    mockCreateSessionManager.mockReturnValueOnce(new Promise((r) => { resolve = r; }));
    const id = desktopStore.createPtyProcess('d1', 'htop', []);
    desktopStore.closeDesktop('d1');
    mockSend.mockClear();

    resolve({ sessionManagerId: 'sm-orphan' });
    await settle();

    expect(mockDisconnect).toHaveBeenCalledWith('sm-orphan', expect.objectContaining({ desktopId: 'd1', processId: id, type: 'pty', sessionKey: id }));
    expect(sent('desktop:addProcess')).toHaveLength(0);
    expect(desktopStore.desktops.flatMap((d) => d.processes).some((p) => p.id === id)).toBe(false);
  });
});

/**
 * A tile is not always settled when the user acts on it: a cold remote connect behind its verify
 * is many seconds long. Killing it, or closing its tab, in that window must neither leak the
 * session connected for it nor lose the tile.
 */
describe('a desktop-level PTY tile acted on while its verify is in flight', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockAdoptProcess.mockClear();
    mockDisconnect.mockClear();
    mockSpawnProcess.mockClear();
    mockGetSessionManager.mockReset();
    mockGetSessionManager.mockReturnValue({ id: 'sm-tile', state: 'connected', daemonInstanceId: 'daemon-A' });
    mockCreateSessionManager.mockClear();
    mockCreateSessionManager.mockResolvedValue({ sessionManagerId: 'sm-tile' });
    interruptions.reset();
    ptyReattach.reset();
    desktopStore.cleanup();
    desktopStore.initialize();
  });

  const LINKED = { daemonProcessId: 'p-htop', daemonInstanceId: 'daemon-A', sessionKey: 'key-1', args: [] };

  it('a tile killed mid-verify releases the session the verify connected, and verifies nothing', async () => {
    let resolve!: (v: { sessionManagerId: string }) => void;
    mockCreateSessionManager.mockReturnValueOnce(new Promise((r) => { resolve = r; }));
    restoreDesktopWithPtyTile(LINKED);
    await settle();

    desktopStore.killProcess('d1', 'tile');
    resolve({ sessionManagerId: 'sm-tile' });
    await settle();

    expect(mockDisconnect).toHaveBeenCalledWith('sm-tile', expect.objectContaining({ processId: 'tile', daemonProcessId: 'p-htop', sessionKey: 'key-1' }));
    expect(sent('sm:list-processes')).toHaveLength(0);
  });

  it('a tile closed while its host is still connecting says so only once it is known the terminal was not ended', async () => {
    const toasts = vi.spyOn(notificationStore, 'showToast').mockImplementation(() => undefined);
    let resolve!: (v: { sessionManagerId: string }) => void;
    mockCreateSessionManager.mockReturnValueOnce(new Promise((r) => { resolve = r; }));
    restoreDesktopWithPtyTile(LINKED);
    await settle();
    desktopStore.killProcess('d1', 'tile');
    await settle();
    expect(toasts, 'the connect has not settled').not.toHaveBeenCalled();
    mockDisconnect.mockImplementationOnce(() => Promise.resolve({ retained: false, terminalKept: 'Its host refused' }));
    resolve({ sessionManagerId: 'sm-tile' });
    await settle();
    expect(toasts).toHaveBeenCalledWith('The terminal may still be running', 'Its host refused', 'warning');
    toasts.mockRestore();
  });

  it('a tile closed whose connect then fails says so when its host cannot be asked', async () => {
    const toasts = vi.spyOn(notificationStore, 'showToast').mockImplementation(() => undefined);
    let reject!: (e: Error) => void;
    mockCreateSessionManager.mockReturnValueOnce(new Promise((_r, j) => { reject = j; }));
    restoreDesktopWithPtyTile(LINKED);
    await settle();
    desktopStore.killProcess('d1', 'tile');
    reject(new Error('No route to host'));
    await settle();
    expect(toasts).toHaveBeenCalledWith('The terminal may still be running', expect.stringContaining('No route to host'), 'warning');
    toasts.mockRestore();
  });

  it('a tile closed whose connect then fails is ended through its host when that is still linked', async () => {
    const toasts = vi.spyOn(notificationStore, 'showToast').mockImplementation(() => undefined);
    const route = vi.spyOn(hostLinks, 'routeTo').mockReturnValue('sm-host');
    let reject!: (e: Error) => void;
    mockCreateSessionManager.mockReturnValueOnce(new Promise((_r, j) => { reject = j; }));
    restoreDesktopWithPtyTile(LINKED);
    await settle();
    desktopStore.killProcess('d1', 'tile');
    reject(new Error('session refused'));
    await settle();
    expect(processStore.killProcess).toHaveBeenCalledWith('p-htop', { sessionManagerId: 'sm-host' });
    expect(toasts).not.toHaveBeenCalled();
    for (const m of [toasts, route]) m.mockRestore();
  });

  it('a tile closed while connecting is still ended when its tab closes before the connect lands', async () => {
    let resolve!: (v: { sessionManagerId: string }) => void;
    mockCreateSessionManager.mockReturnValueOnce(new Promise((r) => { resolve = r; }));
    restoreDesktopWithPtyTile(LINKED);
    await settle();
    desktopStore.killProcess('d1', 'tile');
    desktopStore.closeDesktop('d1');
    resolve({ sessionManagerId: 'sm-tile' });
    await settle();
    expect(mockDisconnect).toHaveBeenCalledWith('sm-tile', expect.objectContaining({ processId: 'tile', daemonProcessId: 'p-htop' }));
  });

  const moveTile = () => {
    const to = desktopStore.createDesktop();
    expect(desktopStore.moveProcess('tile', to)).toBe(true);
    return () => desktopStore.desktops.find((d) => d.id === to)?.processes.find((p) => p.id === 'tile');
  };

  it('a tile moved to another desktop while connecting is bound there, and its terminal runs on', async () => {
    let resolve!: (v: { sessionManagerId: string }) => void;
    mockCreateSessionManager.mockReturnValueOnce(new Promise((r) => { resolve = r; }));
    restoreDesktopWithPtyTile(LINKED);
    await settle();
    const moved = moveTile();
    mockDisconnect.mockClear();
    resolve({ sessionManagerId: 'sm-tile' });
    await settle();
    expect(mockDisconnect).not.toHaveBeenCalled();
    expect(moved()?.sessionManagerId).toBe('sm-tile');
  });

  const failTheCheck = async () => {
    restoreDesktopWithPtyTile(LINKED);
    await settle();
    const [list] = sent('sm:list-processes');
    emit('sm:error', { sessionManagerId: 'sm-tile', correlationId: list.correlationId, message: 'busy' });
    await settle();
    expect(restoreStatus.verifyFailures).toHaveLength(1);
  };

  it('a check that failed is tried again where the tile has been moved to', async () => {
    await failTheCheck();
    moveTile();
    restoreStatus.retryVerify(restoreStatus.verifyFailures[0].id);
    await settle();
    expect(sent('sm:list-processes')).toHaveLength(2);
  });

  it.each([
    ['its desktop is closed', () => desktopStore.closeDesktop('d1')],
    ['another window moves it to a desktop that is no tab here', () => desktopStore.remote.leaveProcess('tile')],
    ['another window removes it', () => desktopStore.removeProcess('d1', 'tile')]
  ])('a check that failed is not offered again once %s', async (_when, goes) => {
    await failTheCheck();
    desktopStore.createDesktop('Other');
    goes();
    expect(restoreStatus.verifyFailures).toHaveLength(0);
  });

  it('a tile moved while connecting keeps its terminal when the desktop it went to is closed: closing keeps the work', async () => {
    let resolve!: (v: { sessionManagerId: string }) => void;
    mockCreateSessionManager.mockReturnValueOnce(new Promise((r) => { resolve = r; }));
    restoreDesktopWithPtyTile(LINKED);
    await settle();
    const to = desktopStore.createDesktop();
    desktopStore.moveProcess('tile', to);
    desktopStore.closeDesktop(to);
    mockDisconnect.mockClear();
    resolve({ sessionManagerId: 'sm-tile' });
    await settle();
    expect(mockDisconnect).not.toHaveBeenCalled();
  });

  it.each([['its session is connecting', true], ['its liveness list is out', false]])(
    'a tile another window moves to a desktop that is no tab here while %s keeps its terminal', async (_when, connecting) => {
      let resolve!: (v: { sessionManagerId: string }) => void;
      if (connecting) mockCreateSessionManager.mockReturnValueOnce(new Promise((r) => { resolve = r; }));
      restoreDesktopWithPtyTile(LINKED);
      await settle();
      mockDisconnect.mockClear();
      desktopStore.remote.leaveProcess('tile');
      if (connecting) resolve({ sessionManagerId: 'sm-tile' });
      else {
        const [list] = sent('sm:list-processes');
        emit('sm:processes', { sessionManagerId: 'sm-tile', correlationId: list.correlationId, processes: [], daemonInstanceId: 'daemon-A' });
      }
      await settle();
      expect(mockDisconnect).not.toHaveBeenCalled();
    });

  it('a tile closed while two connects are out ends its terminal once and lets both sessions go', async () => {
    const resolves: Array<(v: { sessionManagerId: string }) => void> = [];
    mockCreateSessionManager.mockImplementation(() => new Promise((r) => { resolves.push(r); }));
    restoreDesktopWithPtyTile(LINKED);
    await settle();
    // One host's link coming back skips a tile whose first connect is still out; the whole socket's does not.
    reconnectSocket();
    await settle();
    expect(resolves, 'the restore and the reconnect both connect').toHaveLength(2);
    desktopStore.killProcess('d1', 'tile');
    mockDisconnect.mockClear();
    resolves[0]({ sessionManagerId: 'sm-a' });
    await settle();
    resolves[1]({ sessionManagerId: 'sm-b' });
    await settle();
    expect(mockDisconnect.mock.calls.map((c) => c[0])).toEqual(['sm-a', 'sm-b']);
  });

  // Its first connect went out before it had a terminal; another window started one while this one's tab was closed.
  it('a tile closed with a terminal another window started ends it, whichever connect fails last', async () => {
    const toasts = vi.spyOn(notificationStore, 'showToast').mockImplementation(() => undefined);
    const rejects: Array<(e: Error) => void> = [];
    mockCreateSessionManager.mockImplementation(() => new Promise((_r, j) => { rejects.push(j); }));
    restoreDesktopWithPtyTile({ args: [] });
    await settle();
    desktopStore.createDesktop('Other');
    desktopStore.closeDesktop('d1');
    desktopStore.reattachDesktop('d1');
    emit('desktop:reattached', {
      id: 'd1',
      correlationId: sent('desktop:reattach')[0].correlationId,
      desktops: [{
        id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true, foregroundProcessId: 'tile',
        processes: [{ id: 'tile', name: 'htop', type: 'pty', command: 'htop', state: 'running', isForeground: true, ...LINKED }],
        attachments: []
      }]
    });
    await settle();
    expect(rejects, 'the restore and the reattach both connect').toHaveLength(2);
    desktopStore.killProcess('d1', 'tile');
    rejects[1](new Error('No route to host'));
    await settle();
    expect(toasts, 'the other connect is still out').not.toHaveBeenCalled();
    rejects[0](new Error('No route to host'));
    await settle();
    expect(toasts).toHaveBeenCalledWith('The terminal may still be running', expect.stringContaining('No route to host'), 'warning');
    toasts.mockRestore();
  });

  it('a tile closed before its first spawn reports no failed connect', async () => {
    let reject!: (e: Error) => void;
    mockCreateSessionManager.mockReturnValueOnce(new Promise((_, r) => { reject = r; }));
    restoreDesktopWithPtyTile({ args: [] });
    await settle();
    desktopStore.killProcess('d1', 'tile');
    reject(new Error('host is down'));
    await settle();
    expect(restoreStatus.connectFailure('tile')).toBeUndefined();
  });

  it('a tile moved to another desktop while its liveness list is out keeps its terminal', async () => {
    restoreDesktopWithPtyTile(LINKED);
    await settle();
    const [list] = sent('sm:list-processes');
    const moved = moveTile();
    mockDisconnect.mockClear();
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', correlationId: list.correlationId,
      processes: [{ id: 'p-htop', state: 'running' }], daemonInstanceId: 'daemon-A'
    });
    await settle();
    expect(mockDisconnect).not.toHaveBeenCalled();
    expect(moved()?.state).toBe('running');
  });

  it('a session the app no longer knows leaves the terminal to its own host', async () => {
    const route = vi.spyOn(hostLinks, 'routeTo').mockReturnValue('sm-host');
    restoreDesktopWithPtyTile(LINKED);
    await settle();
    mockDisconnect.mockImplementationOnce(() => Promise.resolve({ retained: false, terminalUnasked: 'p-htop' }));
    desktopStore.killProcess('d1', 'tile');
    await settle();
    expect(processStore.killProcess).toHaveBeenCalledWith('p-htop', { sessionManagerId: 'sm-host' });
    route.mockRestore();
  });

  it('a tile closed while its liveness list is out says nothing for the second release', async () => {
    const toasts = vi.spyOn(notificationStore, 'showToast').mockImplementation(() => undefined);
    restoreDesktopWithPtyTile(LINKED);
    await settle();
    desktopStore.killProcess('d1', 'tile');
    mockDisconnect.mockImplementationOnce(() => Promise.resolve({ retained: false, terminalKept: 'The app no longer knows' }));
    const { correlationId } = sent('sm:list-processes')[0] as { correlationId: string };
    emit('sm:processes', { correlationId, sessionManagerId: 'sm-tile', processes: [] });
    await settle();
    expect(toasts).not.toHaveBeenCalled();
    toasts.mockRestore();
  });

  it('a tile killed while its liveness list is out releases its session too', async () => {
    restoreDesktopWithPtyTile(LINKED);
    await settle();
    const [list] = sent('sm:list-processes');
    expect(list).toBeDefined();

    desktopStore.killProcess('d1', 'tile');
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', correlationId: list.correlationId,
      processes: [{ id: 'p-htop', state: 'running' }], daemonInstanceId: 'daemon-A'
    });
    await settle();

    expect(mockDisconnect).toHaveBeenCalledWith('sm-tile', expect.objectContaining({ processId: 'tile', daemonProcessId: 'p-htop', sessionKey: 'key-1' }));
  });

  // The tab was closed and opened again while the tile's first connect was out: the reattach sends a second one.
  it.each(['before', 'after'])(
    'a connect that fails %s the other one lands is not reported on a tile that has its terminal', async (when) => {
      const connects: Array<{ land: () => void; fail: () => void }> = [];
      mockCreateSessionManager.mockImplementation(() => new Promise((resolve, reject) => {
        connects.push({
          land: () => resolve({ sessionManagerId: 'sm-tile' }),
          fail: () => reject(new Error('No route to host'))
        });
      }));
      restoreDesktopWithPtyTile(LINKED);
      await settle();
      desktopStore.createDesktop('Other');
      desktopStore.closeDesktop('d1');
      desktopStore.reattachDesktop('d1');
      emit('desktop:reattached', {
        id: 'd1',
        correlationId: sent('desktop:reattach')[0].correlationId,
        desktops: [{
          id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true, foregroundProcessId: 'tile',
          processes: [{ id: 'tile', name: 'htop', type: 'pty', command: 'htop', state: 'running', isForeground: true, ...LINKED }],
          attachments: []
        }]
      });
      await settle();
      expect(connects, 'the restore and the reattach both connect').toHaveLength(2);

      if (when === 'before') connects[0].fail();
      await settle();
      connects[1].land();
      await settle();
      emit('sm:processes', {
        sessionManagerId: 'sm-tile', correlationId: sent('sm:list-processes').at(-1).correlationId,
        processes: [{ id: 'p-htop', state: 'running' }], daemonInstanceId: 'daemon-A'
      });
      if (when === 'after') connects[0].fail();
      await settle();

      expect(ptyBlocks()).toHaveLength(1);
      expect(restoreStatus.connectFailure('tile')).toBeUndefined();
      expect(tile()?.connectionStatus).toBeUndefined();
    });

  it('a tile whose tab closed mid-verify is brought back by a same-page reattach, not left blank', async () => {
    let resolve!: (v: { sessionManagerId: string }) => void;
    mockCreateSessionManager.mockReturnValueOnce(new Promise((r) => { resolve = r; }));
    restoreDesktopWithPtyTile(LINKED);
    await settle();

    desktopStore.createDesktop('Other');
    desktopStore.closeDesktop('d1');
    // The verify lands on a detached desktop: not a verdict, and the tile's PTY is not ended.
    resolve({ sessionManagerId: 'sm-tile' });
    await settle();
    expect(mockDisconnect).not.toHaveBeenCalled();
    mockSend.mockClear();
    mockCreateSessionManager.mockClear();

    desktopStore.reattachDesktop('d1');
    const [req] = sent('desktop:reattach');
    emit('desktop:reattached', {
      id: 'd1',
      correlationId: req.correlationId,
      desktops: [{
        id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true,
        foregroundProcessId: 'tile',
        processes: [{
          id: 'tile', name: 'htop', type: 'pty', command: 'htop',
          state: 'running', isForeground: true, ...LINKED
        }],
        attachments: []
      }]
    });
    await settle();

    // Verified again on its own key, and reattached as a live terminal.
    expect(mockCreateSessionManager).toHaveBeenCalledWith('local', null, undefined, 'key-1');
    const [list] = sent('sm:list-processes');
    emit('sm:processes', {
      sessionManagerId: 'sm-tile', correlationId: list.correlationId,
      processes: [{ id: 'p-htop', state: 'running' }], daemonInstanceId: 'daemon-A'
    });
    await settle();
    expect(ptyBlocks()).toHaveLength(1);
  });
});
