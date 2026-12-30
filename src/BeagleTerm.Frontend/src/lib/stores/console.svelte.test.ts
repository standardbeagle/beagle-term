import { beforeEach, describe, expect, it, vi } from 'vitest';

const tryRequest = vi.fn();
vi.mock('./rpc', () => ({ tryRequest: (...args: unknown[]) => tryRequest(...args) }));
let linkStatus = 'connected';
let linkListener: ((c: { status: string; reconnected: boolean }) => void) | null = null;
vi.mock('./messages', () => ({
  getConnectionStatus: () => linkStatus,
  onConnectionChange: (l: typeof linkListener) => { linkListener = l; return () => { linkListener = null; }; }
}));
const createSessionManager = vi.fn((..._args: unknown[]) => new Promise<{ sessionManagerId: string }>(() => {}));
const disconnect = vi.fn(async (..._args: unknown[]) => ({ retained: false }));
vi.mock('./session-manager.svelte', () => ({
  sessionManagerStore: {
    createSessionManager: (...args: unknown[]) => createSessionManager(...args),
    disconnect: (...args: unknown[]) => disconnect(...args),
    getSessionManager: () => undefined
  }
}));
const cancelConnect = vi.fn();
vi.mock('./connection.svelte', () => ({
  LOCAL_CONNECTION_KEY: 'local',
  // As the real one: a scheme whose key only the backend can name reads as local until its session manager is there.
  processConnectionKey: (p: { sessionManagerId?: string; source?: { uri?: string } }) =>
    p.source?.uri && (p.sessionManagerId || !/^(psremote|docker):/.test(p.source.uri)) ? `key:${p.source.uri}` : 'local',
  connectionStore: { cancelConnect: (key: string) => cancelConnect(key) }
}));
const showToast = vi.fn();
vi.mock('./notifications.svelte', () => ({ notificationStore: { showToast: (...args: unknown[]) => showToast(...args) } }));
vi.mock('../utils/host-name', () => ({ hostLabelOf: (key: string) => (key === 'local' ? 'This PC' : key) }));

import { cliOf, consoleStore, KEY_UNKNOWN, LINK_DOWN, NO_ANSWER, STILL_CONNECTING } from './console.svelte';
import { restoreStatus } from './restore-status.svelte';
import type { DesktopProcess } from '../types/desktop';

const shell = (id: string, extra: Partial<DesktopProcess> = {}): DesktopProcess => ({
  id, type: 'powershell', name: id, command: 'pwsh', state: 'running', startedAt: '', ...extra
});

beforeEach(() => {
  consoleStore._reset();
  linkStatus = 'connected';
  tryRequest.mockReset();
  createSessionManager.mockReset();
  createSessionManager.mockImplementation(() => new Promise(() => {}));
  disconnect.mockClear();
  cancelConnect.mockClear();
  showToast.mockClear();
});

/** A connect the test settles by hand. */
function pendingConnect(): { resolve: (id: string) => void; reject: (msg: string) => void } {
  let resolve!: (v: { sessionManagerId: string }) => void;
  let reject!: (e: Error) => void;
  createSessionManager.mockImplementationOnce(() => new Promise((res, rej) => { resolve = res; reject = rej; }));
  return { resolve: (id) => resolve({ sessionManagerId: id }), reject: (msg) => reject(new Error(msg)) };
}

/** The daemon's answer to addMachineShell for machine 2 on `hostKey`. */
function answerAdd(hostKey: string): void {
  tryRequest.mockResolvedValueOnce({ ok: true, value: {
    host: { hostKey, number: 2, processId: 'm2' },
    console: { hosts: [{ hostKey: 'local', number: 1 }, { hostKey, number: 2, processId: 'm2' }], target: hostKey, shell: 'pwsh' }
  } });
}

const flush = () => new Promise((r) => setTimeout(r, 0));

describe('cliOf', () => {
  it('is the row the daemon marked, else (an older daemon) the first shell', () => {
    expect(cliOf({ processes: [shell('a'), shell('b', { cliRole: 'cli' })] })?.id).toBe('b');
    expect(cliOf({ processes: [{ ...shell('t'), type: 'pty' }, shell('a'), shell('b')] })?.id).toBe('a');
    expect(cliOf({ processes: [] })).toBeUndefined();
  });
});

describe('consoleStore', () => {
  it('lists the daemon-numbered machines and reads the target and shell from the row', () => {
    const cli = shell('cli', { cliRole: 'cli' });
    consoleStore.applyRow('cli', {
      hosts: [{ hostKey: 'local', number: 1 }, { hostKey: 'gone', number: 2, processId: 's2', closed: true }, { hostKey: 'b3', number: 3, processId: 's3' }],
      target: 'b3',
      shell: 'pwsh'
    });
    expect(consoleStore.machinesOf(cli).map((m) => [m.number, m.label, m.home])).toEqual([[1, 'This PC', true], [3, 'b3', false]]);
    expect(consoleStore.targetOf(cli)?.hostKey).toBe('b3');
    expect(consoleStore.shellOf(cli)).toBe('pwsh');
  });

  it('before the daemon answers, the CLI is its own machine and ps-bash is its shell', () => {
    const cli = shell('cli');
    expect(consoleStore.machinesOf(cli).map((m) => m.number)).toEqual([1]);
    expect(consoleStore.shellOf(cli)).toBe('ps-bash');
  });

  it('accepts with the daemon, and falls back to no order against an older daemon', async () => {
    const cli = shell('cli');
    tryRequest.mockResolvedValueOnce({ ok: true, value: { entry: { seq: 4 } } });
    const accepted = await consoleStore.accept(cli, 'local', 'ls');
    expect(accepted).toMatchObject({ seq: 4 });
    expect(tryRequest.mock.calls[0][0]).toBe('desktop:consoleAccept');
    expect(tryRequest.mock.calls[0][1]).toMatchObject({ consoleId: 'cli', hostKey: 'local', command: 'ls' });

    tryRequest.mockResolvedValueOnce({ ok: false, error: { message: 'x', payload: { reason: 'unsupported' } } });
    expect(await consoleStore.accept(cli, 'local', 'ls')).toBeNull();
    expect(consoleStore.isUnsupported('cli')).toBe(true);
    // Once known, nothing more is asked of that daemon.
    expect(await consoleStore.accept(cli, 'local', 'pwd')).toBeNull();
    expect(tryRequest).toHaveBeenCalledTimes(2);
  });

  it('answers a refusal with the owner\'s text and reason', async () => {
    tryRequest.mockResolvedValueOnce({ ok: false, error: { message: 'x', payload: { error: 'That machine is not in this CLI', reason: 'unknown-machine' } } });
    expect(await consoleStore.setTarget(shell('cli'), 'nope', null)).toEqual({ message: 'That machine is not in this CLI', reason: 'unknown-machine' });
  });
});

describe("the console's own machine", () => {
  const home = (cli: DesktopProcess) => consoleStore.machinesOf(cli)[0];

  it('is failed, with the reason, once its connect failed; connecting while one is out; ready with a session', () => {
    const cli = shell('cli', { cliRole: 'cli', connectionStatus: 'Connection failed: bridge down' });
    restoreStatus.reportConnectFailure({ processId: 'cli', desktopId: 'd1', message: 'bridge down', retry: () => {} });
    expect(consoleStore.statusOf(home(cli), cli)).toBe('failed');
    expect(consoleStore.errorOf(home(cli), cli)).toBe('bridge down');
    restoreStatus.clearConnectFailure('cli');
    expect(consoleStore.statusOf(home(cli), cli)).toBe('connecting');
    expect(consoleStore.errorOf(home(cli), cli)).toBeUndefined();
    const up = { ...cli, sessionManagerId: 'sm-1' };
    expect(consoleStore.statusOf(home(up), up)).toBe('ready');
  });
});

describe('a remote tab whose connection key is not known yet', () => {
  const uri = 'psremote://u@10.0.0.9:2232?transport=ssh';
  const tab = shell('cli', { cliRole: 'cli', source: { kind: 'psremote', uri } });
  const connected = { ...tab, sessionManagerId: 'sm-1' };

  it('makes no console settings until it is connected, then under its own key and the shell chosen meanwhile', async () => {
    await consoleStore.ensure(tab);
    expect(await consoleStore.accept(tab, 'local', 'ls')).toBeNull();
    expect(await consoleStore.setTarget(tab, consoleStore.targetOf(tab)!.hostKey, 'pwsh')).toBeNull();
    expect(consoleStore.shellOf(tab)).toBe('pwsh');
    expect(tryRequest).not.toHaveBeenCalled();
    expect(consoleStore.isUnsupported('cli')).toBe(false);

    tryRequest.mockResolvedValueOnce({ ok: true, value: {} });
    await consoleStore.ensure(connected);
    expect(tryRequest.mock.calls).toEqual([['desktop:ensureConsole', { consoleId: 'cli', homeHostKey: `key:${uri}`, shell: 'pwsh' }]]);
  });

  it('refuses another machine while it connects', async () => {
    const box = { kind: 'ssh' as const, uri: 'workspace://u@box', label: 'box', detail: 'SSH' };
    expect(await consoleStore.addMachine(tab, box)).toMatchObject({ reason: STILL_CONNECTING });
    expect(await consoleStore.setTarget(tab, 'u@box', null)).toMatchObject({ reason: STILL_CONNECTING });
    expect(tryRequest).not.toHaveBeenCalled();
  });

  it('keeps an older daemon\'s other shell in this window without storing a home for the tab', async () => {
    await consoleStore.adoptExtra(tab, { id: 'x', sourceKind: 'ssh', sourceUri: 'workspace://u@box', name: 'box' });
    expect(tryRequest).not.toHaveBeenCalled();
    expect(createSessionManager).toHaveBeenCalledTimes(1);
    consoleStore.applyRow('cli', { hosts: [{ hostKey: `key:${uri}`, number: 1 }], target: null, shell: 'pwsh' });
    expect(consoleStore.settingsOf('cli')?.hosts.map((h) => h.processId)).toEqual([undefined, 'x']);
  });

  it('is named after its address, and after its own key once connected, also when `local` was stored for it', () => {
    expect(consoleStore.targetOf(tab)?.label).toBe('u@10.0.0.9:2232');
    consoleStore.applyRow('cli', { hosts: [{ hostKey: 'local', number: 1 }], target: 'local', shell: 'pwsh' });
    expect(consoleStore.targetOf(tab)?.label).toBe('u@10.0.0.9:2232');
    // The stored key stays what rows and targets are matched on.
    expect(consoleStore.targetOf(connected)).toMatchObject({ hostKey: 'local', label: `key:${uri}`, home: true });
  });

  it('is never added to another console as that console\'s own machine', async () => {
    const local = shell('here', { cliRole: 'cli' });
    const other = { kind: 'psremote' as const, uri, label: 'far', detail: '' };
    expect(consoleStore.holdsMachine(local, other)).toBe(false);
    expect(await consoleStore.addMachine(local, other)).toMatchObject({ reason: KEY_UNKNOWN });
    expect(tryRequest).not.toHaveBeenCalled();
    // A saved connection carries the backend's key.
    answerAdd('psremote:ssh:u@10.0.0.9:2232');
    expect(await consoleStore.addMachine(local, { ...other, hostKey: 'psremote:ssh:u@10.0.0.9:2232' }))
      .toEqual({ hostKey: 'psremote:ssh:u@10.0.0.9:2232' });
  });

  it('uses the settings its daemon already holds', async () => {
    consoleStore.applyRow('cli', { hosts: [{ hostKey: 'stored', number: 1 }], target: 'stored', shell: 'pwsh' });
    tryRequest.mockResolvedValueOnce({ ok: true, value: { entry: { seq: 2 } } });
    expect(await consoleStore.accept(tab, 'stored', 'ls')).toMatchObject({ seq: 2 });
    expect(tryRequest.mock.calls[0][1]).toMatchObject({ homeHostKey: 'stored' });
  });
});

describe('a machine kept under a key without its port', () => {
  const cli = shell('cli', { cliRole: 'cli', source: { kind: 'ssh', uri: 'workspace://u@home' } });
  const restore = () => {
    consoleStore.applyRow('cli', { hosts: [{ hostKey: 'u@home', number: 1 }, { hostKey: 'u@box', number: 2, processId: 'm2' }], target: 'u@box', shell: 'pwsh' });
    consoleStore.restoreShells([{ id: 'm2', sourceKind: 'ssh', sourceUri: 'workspace://u@box', name: 'box' }]);
  };

  it('is connected again when its link comes back under the key with the port', async () => {
    const connect = pendingConnect();
    restore();
    connect.reject('gone');
    await vi.waitFor(() => expect(consoleStore.statusOf(consoleStore.targetOf(cli), cli)).toBe('failed'));
    expect(consoleStore.shellsToReconnect('u@box:22', () => false).map((s) => s.processId)).toEqual(['m2']);
    expect(consoleStore.shellsToReconnect('u@box:2222', () => false)).toEqual([]);
  });

  it('that this window never connected asks for Retry, which connects it under its row', () => {
    consoleStore.applyRow('cli', { hosts: [{ hostKey: 'u@home', number: 1 }, { hostKey: 'u@home:22', number: 3, processId: 'm3' }], target: 'u@home:22', shell: 'pwsh' });
    const target = consoleStore.targetOf(cli)!;
    expect(target.number).toBe(3);
    expect(consoleStore.statusOf(target, cli)).toBe('failed');
    expect(consoleStore.retry(target)).toBe(true);
    expect(consoleStore.statusOf(target, cli)).toBe('connecting');
    expect(createSessionManager.mock.calls[0].slice(0, 4)).toEqual(['ssh', 'workspace://u@home:22', undefined, 'm3']);
  });

  it('connects under the session key and the saved connection its row carries', () => {
    consoleStore.restoreShells([{ id: 'm3', sourceKind: 'ssh', sourceUri: 'workspace://u@c', name: 'c', sessionKey: 'adopted', connectionProfileId: 'prof' }]);
    expect(createSessionManager.mock.calls[0].slice(0, 4)).toEqual(['ssh', 'workspace://u@c', undefined, 'adopted']);
    expect(JSON.stringify(createSessionManager.mock.calls[0])).toContain('prof');
  });
});

describe('a command while the link to the backend drops', () => {
  const cli = shell('cli', { cliRole: 'cli' });
  const notSent = { ok: false, error: { code: 'disconnected', message: 'desktop:consoleAccept: not sent', payload: { code: 'link-down' } } };
  const noAnswer = { ok: false, error: { code: 'disconnected', message: 'desktop:consoleAccept: disconnected' } };
  const setLink = (status: string) => { linkStatus = status; linkListener?.({ status, reconnected: status === 'connected' }); };

  it('says it plainly, never as the name of a message', async () => {
    tryRequest.mockResolvedValueOnce(notSent);
    const refused = await consoleStore.accept(cli, 'local', 'ls');
    expect(refused).toMatchObject({ reason: LINK_DOWN });
    expect((refused as { message: string }).message).not.toMatch(/desktop:|consoleAccept/);
    // Nothing reached the owner, so nothing is withdrawn.
    setLink('connected');
    await flush();
    expect(tryRequest).toHaveBeenCalledTimes(1);
  });

  it('withdraws a command whose accept got no answer once the link is back, and only then', async () => {
    linkStatus = 'disconnected';
    tryRequest.mockResolvedValueOnce(noAnswer);
    const refused = await consoleStore.accept(cli, 'local', 'ls');
    expect(refused).toMatchObject({ reason: NO_ANSWER });
    expect((refused as { message: string }).message).not.toMatch(/desktop:|consoleAccept/);
    const acceptId = tryRequest.mock.calls[0][1].acceptId;
    expect(tryRequest).toHaveBeenCalledTimes(1);

    tryRequest.mockResolvedValue({ ok: true, value: { moved: true } });
    setLink('connected');
    await flush();
    expect(tryRequest).toHaveBeenCalledTimes(2);
    expect(tryRequest.mock.calls[1][0]).toBe('desktop:consoleClaim');
    expect(tryRequest.mock.calls[1][1]).toMatchObject({ acceptId, from: 'waiting', to: 'cancelled' });
    setLink('connected');
    await flush();
    expect(tryRequest).toHaveBeenCalledTimes(2);
  });

  it('claims to run: mine, another window\'s, nobody\'s, or not known', async () => {
    tryRequest.mockResolvedValueOnce({ ok: true, value: { moved: true } });
    expect(await consoleStore.claimToRun(cli, 'a')).toBe('mine');
    tryRequest.mockResolvedValueOnce({ ok: true, value: { moved: false, entry: { state: 'started' } } });
    expect(await consoleStore.claimToRun(cli, 'b')).toBe('taken');
    tryRequest.mockResolvedValueOnce({ ok: true, value: { moved: false, entry: { state: 'cancelled' } } });
    expect(await consoleStore.claimToRun(cli, 'b2')).toBe('gone');
    linkStatus = 'disconnected';
    tryRequest.mockResolvedValueOnce(noAnswer);
    expect(await consoleStore.claimToRun(cli, 'c')).toMatchObject({ reason: NO_ANSWER });
  });

  it('a line taken back is cancelled with its owner, again when the link is back if it was down', async () => {
    const cancelled = { consoleId: 'cli', acceptId: 'a', from: 'waiting', to: 'cancelled', reason: 'ctrl-c' };
    linkStatus = 'disconnected';
    consoleStore.withdraw(cli, 'a');
    expect(tryRequest).not.toHaveBeenCalled();
    tryRequest.mockResolvedValue({ ok: true, value: { moved: true } });
    linkListener!({ status: 'connected', reconnected: true });
    expect(tryRequest).toHaveBeenCalledWith('desktop:consoleClaim', cancelled);
    linkStatus = 'connected';
    consoleStore.withdraw(cli, 'b');
    expect(tryRequest).toHaveBeenLastCalledWith('desktop:consoleClaim', { ...cancelled, acceptId: 'b' });
    const taken = vi.fn();
    tryRequest.mockResolvedValue({ ok: true, value: { moved: false, entry: { state: 'cancelled' } } });
    consoleStore.withdraw(cli, 'c', taken);
    await flush();
    expect(taken).not.toHaveBeenCalled();
    tryRequest.mockResolvedValue({ ok: true, value: { moved: false, entry: { state: 'dispatching' } } });
    consoleStore.withdraw(cli, 'd', taken);
    await flush();
    expect(taken).toHaveBeenCalledTimes(1);
  });
});

describe('a machine added to the console (the Connection picker, /wsl, /workspace)', () => {
  const cli = shell('cli', { cliRole: 'cli' });
  const machine = () => consoleStore.machinesOf(cli).find((m) => m.number === 2);

  it('connects through the profile under the key the backend gave it, and is the target', async () => {
    const c = pendingConnect();
    answerAdd('beagle@box:22');
    const r = await consoleStore.addMachine(cli, { kind: 'ssh', uri: 'workspace://box', label: 'box', detail: 'SSH', profileId: 'p1', hostKey: 'beagle@box:22' });
    expect(r).toEqual({ hostKey: 'beagle@box:22' });
    expect(tryRequest.mock.calls[0][1]).toMatchObject({ hostKey: 'beagle@box:22' });
    expect(createSessionManager).toHaveBeenCalledWith('ssh', 'workspace://box', undefined, 'm2', { profileId: 'p1', byUser: true });
    expect(consoleStore.targetOf(cli)?.hostKey).toBe('beagle@box:22');
    expect(consoleStore.statusOf(machine(), cli)).toBe('connecting');
    c.resolve('sm-2');
    await flush();
    expect(consoleStore.statusOf(machine(), cli)).toBe('ready');
    expect(consoleStore.sessionManagerOf(machine(), cli)).toBe('sm-2');
  });

  it('closing a machine tells what still waits for it', async () => {
    pendingConnect();
    answerAdd('beagle@box:22');
    await consoleStore.addMachine(cli, { kind: 'ssh', uri: 'workspace://box', label: 'box', detail: 'SSH', hostKey: 'beagle@box:22' });
    const settled = vi.fn();
    consoleStore.onShellSettled(settled);
    tryRequest.mockResolvedValueOnce({ ok: true, value: { removed: { id: 'm2' } } });
    await consoleStore.closeMachine(cli, 'beagle@box:22');
    expect(settled).toHaveBeenCalledWith('m2');
    expect(consoleStore.shellInfo('m2')).toBeUndefined();
  });

  it('a failed connect is said once (toast, onFailed), keeps the machine as failed, and Retry connects it again', async () => {
    const c = pendingConnect();
    const onFailed = vi.fn();
    const settled = vi.fn();
    consoleStore.onShellSettled(settled);
    answerAdd('key:workspace://dead');
    await consoleStore.addMachine(cli, { kind: 'ssh', uri: 'workspace://dead', label: 'dead', detail: 'SSH' }, { onFailed });
    c.reject('Host unreachable');
    await flush();
    expect(consoleStore.statusOf(machine(), cli)).toBe('failed');
    expect(consoleStore.errorOf(machine())).toBe('Host unreachable');
    expect(consoleStore.wasCancelled(machine())).toBe(false);
    expect(showToast).toHaveBeenCalledWith('Connection failed', 'dead: Host unreachable', 'error', expect.anything());
    expect(onFailed).toHaveBeenCalledTimes(1);
    expect(settled).toHaveBeenCalledWith('m2');

    const again = pendingConnect();
    expect(consoleStore.retry(machine())).toBe(true);
    expect(consoleStore.statusOf(machine(), cli)).toBe('connecting');
    again.resolve('sm-3');
    await flush();
    expect(consoleStore.statusOf(machine(), cli)).toBe('ready');
    // The hook was for the first attempt only.
    expect(onFailed).toHaveBeenCalledTimes(1);
  });

  it('Cancel fails the machine at once, asks the transport to stop, and its late answer is not news', async () => {
    const c = pendingConnect();
    const settled = vi.fn();
    consoleStore.onShellSettled(settled);
    answerAdd('key:workspace://slow');
    await consoleStore.addMachine(cli, { kind: 'ssh', uri: 'workspace://slow', label: 'slow', detail: 'SSH' });
    expect(consoleStore.cancelConnect(machine())).toBe(true);
    expect(cancelConnect).toHaveBeenCalledWith('key:workspace://slow');
    expect(consoleStore.statusOf(machine(), cli)).toBe('failed');
    expect(consoleStore.wasCancelled(machine())).toBe(true);
    // Its waiting commands are told now, not when the transport gets round to it.
    expect(settled).toHaveBeenCalledWith('m2');
    c.reject('Cancelled');
    await flush();
    expect(showToast).not.toHaveBeenCalled();
    // A ready or failed machine has no connect to cancel.
    expect(consoleStore.cancelConnect(machine())).toBe(false);
  });

  it('a Cancel from the Connection picker settles the machines connecting on that key', async () => {
    pendingConnect();
    answerAdd('beagle@box:22');
    await consoleStore.addMachine(cli, { kind: 'ssh', uri: 'workspace://box', label: 'box', detail: 'SSH', hostKey: 'beagle@box:22' });
    consoleStore.cancelledOn('other:22');
    expect(consoleStore.statusOf(machine(), cli)).toBe('connecting');
    consoleStore.cancelledOn('beagle@box:22');
    expect(consoleStore.statusOf(machine(), cli)).toBe('failed');
    expect(consoleStore.wasCancelled(machine())).toBe(true);
    // The picker already asked the transport.
    expect(cancelConnect).not.toHaveBeenCalled();
  });

  it('a connect that lands after Cancel is not kept running', async () => {
    const c = pendingConnect();
    answerAdd('key:workspace://late');
    await consoleStore.addMachine(cli, { kind: 'ssh', uri: 'workspace://late', label: 'late', detail: 'SSH' });
    consoleStore.cancelConnect(machine());
    c.resolve('sm-late');
    await flush();
    expect(disconnect).toHaveBeenCalledWith('sm-late', { processId: 'm2', type: 'powershell' });
    expect(consoleStore.statusOf(machine(), cli)).toBe('failed');
  });

  it('adding a machine the console already has, while it is failed, connects it again', async () => {
    const c = pendingConnect();
    answerAdd('key:workspace://flaky');
    await consoleStore.addMachine(cli, { kind: 'ssh', uri: 'workspace://flaky', label: 'flaky', detail: 'SSH' });
    c.reject('nope');
    await flush();
    pendingConnect();
    answerAdd('key:workspace://flaky');
    await consoleStore.addMachine(cli, { kind: 'ssh', uri: 'workspace://flaky', label: 'flaky', detail: 'SSH' });
    expect(createSessionManager).toHaveBeenCalledTimes(2);
    expect(consoleStore.statusOf(machine(), cli)).toBe('connecting');
  });
});

describe('a spare an older daemon could not make the CLI\'s', () => {
  const cli = shell('cli', { cliRole: 'cli', sessionManagerId: 'sm-cli' });
  const own = { hosts: [{ hostKey: 'local', number: 1 }], target: 'local', shell: 'pwsh' };
  const refused = (reason: string) => ({ ok: false, error: { code: 'backend', message: 'no', payload: { reason } } });

  /** Two second shells on this computer, both refused by the daemon: spares of this window alone. */
  async function adoptTwo(): Promise<void> {
    createSessionManager.mockImplementation(async (...args: unknown[]) => ({ sessionManagerId: `sm-${args[3]}` }));
    tryRequest.mockResolvedValue(refused('machine-taken'));
    await consoleStore.adoptExtra(cli, { id: 'x', name: 'x' } as never);
    await consoleStore.adoptExtra(cli, { id: 'y', name: 'y' } as never);
    await flush();
  }
  const shown = () => consoleStore.machineShellsOf('cli').map((s) => s.processId);

  it('stays through every later answer of that daemon, which never names it', async () => {
    await adoptTwo();
    expect(shown()).toEqual(['x', 'y']);
    consoleStore.applyRow('cli', own);
    expect(shown()).toEqual(['x', 'y']);
    expect(consoleStore.shellInfo('x')?.cliId).toBe('cli');
    // Never a second machine to choose.
    expect(consoleStore.machinesOf(cli)).toHaveLength(1);
  });

  it('is taken off as an ordinary row once merged, and the console keeps its machines', async () => {
    await adoptTwo();
    consoleStore.applyRow('cli', own);
    tryRequest.mockReset();
    tryRequest.mockImplementation(async (method: string, p: { sessionManagerId?: string }) =>
      method === 'sm:merge-shell' ? { ok: true, value: { merged: p.sessionManagerId === 'sm-x', busy: p.sessionManagerId !== 'sm-x' } }
        : method === 'desktop:forgetSpareShell' ? refused('unsupported') : { ok: true, value: {} });
    await consoleStore.mergeSpares(cli, 'd1');
    expect(tryRequest).toHaveBeenCalledWith('desktop:removeProcess', { processId: 'x' });
    expect(consoleStore.isUnsupported('cli')).toBe(false);
    consoleStore.applyRow('cli', own);
    expect(shown()).toEqual(['y']);
  });
});
