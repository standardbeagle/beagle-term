import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const tryRequest = vi.fn();
vi.mock('./rpc', () => ({ tryRequest: (...args: unknown[]) => tryRequest(...args) }));
const createSessionManager = vi.fn();
vi.mock('./session-manager.svelte', () => ({
  sessionManagerStore: {
    createSessionManager: (...args: unknown[]) => createSessionManager(...args),
    disconnect: async () => ({ retained: false }),
    getSessionManager: () => undefined
  }
}));
vi.mock('./connection.svelte', () => ({
  LOCAL_CONNECTION_KEY: 'local',
  processConnectionKey: (p: { source?: { uri?: string } }) => (p.source?.uri ? p.source.uri.replace(/^\w+:\/\//, '') + install.port : 'local'),
  connectionStore: {
    cancelConnect: vi.fn(),
    isInstalling: () => install.sending,
    canStopInstall: () => install.stage !== 'bootstrap:start',
    getConnectionState: () => ({ stage: install.stage, stageMessage: 'Uploading' })
  }
}));
const install = vi.hoisted(() => ({ sending: false, stage: 'bootstrap:upload', port: '', answers: [] as unknown[][], retry: () => {} }));
vi.mock('../utils/first-install', () => ({
  sendHelper: async (key: string, label: string, retry: () => void) => { install.answers.push(['send', key, label]); install.retry = retry; },
  plainInstead: async (key: string, label: string) => { install.answers.push(['plain', key, label]); }
}));
const showToast = vi.hoisted(() => vi.fn());
vi.mock('./notifications.svelte', () => ({ notificationStore: { showToast } }));
vi.mock('../utils/host-name', () => ({ hostLabelOf: (key: string) => (key === 'local' ? 'This PC' : key) }));
const desk = vi.hoisted(() => ({ cli: null as unknown, input: '', failed: [] as unknown[][], settled: [] as unknown[][], fronted: [] as unknown[][], made: [] as unknown[][],
  desktops: null as null | { id: string; processes: unknown[] }[], active: [] as string[], rebound: [] as string[], shut: [] as string[] }));
vi.mock('./desktop.svelte', () => ({
  desktopStore: {
    get activeDesktop() { return { processes: [desk.cli] }; },
    get desktops() { return desk.desktops ?? [{ id: 'd', processes: [desk.cli] }]; },
    setActiveDesktop: (id: string) => { desk.active.push(id); },
    rebindProcess: async (id: string) => { desk.rebound.push(id); return 'sm'; },
    shutdownDesktop: async (id: string) => { desk.shut.push(id); },
    inputOf: () => desk.input,
    setInputOf: (_id: string, value: string) => { desk.input = value; },
    addConnectFailed: (...args: unknown[]) => { desk.failed.push(args); },
    settleInstallAsked: (...args: unknown[]) => { desk.settled.push(args); },
    foregroundProcess: (...args: unknown[]) => { desk.fronted.push(args); },
    createDesktop: () => 'new',
    createPowerShellProcess: (...args: unknown[]) => { desk.made.push(args); },
    createAndConnectProcess: (...args: unknown[]) => { desk.made.push(args); }
  }
}));

import { addMachineTo, backToMachine, connectFailedActs, connectLineOf, editConnect, firstInstallNow, openInConsole, openPageOnHost, plainInsteadOf, sendHelperTo } from './console-add';
import { consoleStore, KEY_UNKNOWN, type OtherMachine } from './console.svelte';
import type { DesktopProcess } from '../types/desktop';
import type { ConnectFailed } from '../types/terminal';

const cli = {
  id: 'cli', type: 'powershell', name: 'cli', command: 'pwsh', state: 'running', startedAt: '', cliRole: 'cli', sessionManagerId: 'sm'
} as DesktopProcess;
const DEAD: OtherMachine = { kind: 'ssh', uri: 'workspace://me@dead', label: 'me@dead', detail: 'SSH' };
const REASON = 'Connection to dead failed: the host name could not be resolved';

/** The daemon's console ops, as far as these tests need them (LayoutService.Console holds the rule). */
let daemon: { hosts: { hostKey: string; number: number; processId?: string }[]; target: string };
let onTarget: (() => void) | undefined;
const targets = () => tryRequest.mock.calls.filter(([m]) => m === 'desktop:setConsoleTarget').map(([, p]) => p.hostKey);

beforeEach(() => {
  consoleStore._reset();
  desk.cli = cli;
  desk.input = '';
  desk.failed = [];
  desk.settled = [];
  desk.fronted = [];
  desk.made = [];
  Object.assign(desk, { desktops: null, active: [], rebound: [], shut: [] });
  daemon = { hosts: [{ hostKey: 'local', number: 1 }], target: 'local' };
  onTarget = undefined;
  Object.assign(install, { sending: false, stage: 'bootstrap:upload', port: '', answers: [] });
  showToast.mockReset();
  createSessionManager.mockReset();
  tryRequest.mockReset();
  tryRequest.mockImplementation(async (method: string, p: Record<string, any>) => {
    const answer = (extra: object = {}) => ({ ok: true, value: { ...extra, console: { hosts: [...daemon.hosts], target: daemon.target, shell: 'pwsh' } } });
    if (method === 'desktop:addMachineShell') {
      let host = daemon.hosts.find((h) => h.hostKey === p.hostKey);
      if (!host) daemon.hosts.push(host = { hostKey: p.hostKey, number: daemon.hosts.length + 1, processId: p.process.id });
      daemon.target = p.hostKey;
      return answer({ host });
    }
    if (method === 'desktop:setConsoleTarget') {
      if (p.ifTarget && p.ifTarget !== daemon.target) return { ok: false, error: { message: 'moved', reason: 'target-moved' } };
      daemon.target = p.hostKey;
      const said = answer();
      onTarget?.();
      return said;
    }
    if (method === 'desktop:closeMachineShell') {
      const removed = daemon.hosts.find((h) => h.hostKey === p.hostKey);
      daemon.hosts = daemon.hosts.filter((h) => h !== removed);
      daemon.target = 'local';
      return answer({ removed: { id: removed?.processId } });
    }
    throw new Error(method);
  });
});

const settled = () => new Promise((r) => setTimeout(r, 0));

/** Adds the unreachable machine; the returned call makes its connect fail. */
async function addDead(): Promise<() => Promise<void>> {
  let reject!: (e: Error) => void;
  createSessionManager.mockImplementationOnce(() => new Promise((_, no) => { reject = no; }));
  await addMachineTo(cli, DEAD);
  expect(consoleStore.targetOf(cli)?.hostKey).toBe('me@dead');
  return async () => { reject(new Error(REASON)); await settled(); };
}
const entry = () => desk.failed[0]?.[2] as string;
const failure = () => desk.failed[0]?.[3] as ConnectFailed;

describe('a machine without the session server', () => {
  const SETUP = { kind: 'firstinstall', reason: 'r', sizeMb: 71 };
  const refused = () => Object.assign(new Error('needs setup'), { payload: { setup: SETUP } });

  it('is asked about in its entry, as a question and not as a failure', async () => {
    const onFailed = vi.fn();
    createSessionManager.mockRejectedValueOnce(refused());
    await addMachineTo(cli, DEAD, { onFailed });
    await settled();
    expect(onFailed).not.toHaveBeenCalled(); // the Host box would open the connection test
    expect(showToast).not.toHaveBeenCalled();
    expect(entry()).toBe('Not connected: helper not installed. The next command runs on This PC.');
    expect(firstInstallNow(failure())).toEqual({ asks: SETUP });
  });

  it('shows the sending after a yes, offers plain SSH until the helper is placed, and then asks again', async () => {
    createSessionManager.mockRejectedValueOnce(refused());
    await addMachineTo(cli, DEAD);
    await settled();
    await sendHelperTo(failure());
    createSessionManager.mockImplementationOnce(() => new Promise(() => {}));
    install.sending = true;
    install.retry();
    await settled();
    expect(firstInstallNow(failure())).toEqual({ sending: 'Uploading', canSwitch: true });
    install.stage = 'bootstrap:start';
    expect(firstInstallNow(failure())).toMatchObject({ canSwitch: false });

    await plainInsteadOf(failure());
    expect(install.answers).toEqual([['send', 'me@dead', 'me@dead'], ['plain', 'me@dead', 'me@dead']]);
    expect(showToast).not.toHaveBeenCalled(); // the user ended that connect
    expect(firstInstallNow(failure())).toEqual({ asks: SETUP });
  });

  it('stays one machine when the refusal taught the page its full key', async () => {
    createSessionManager.mockRejectedValueOnce(refused());
    await addMachineTo(cli, DEAD);
    await settled();
    install.port = ':22'; // what learnConnectionKey does with the backend's answer
    await sendHelperTo(failure());
    createSessionManager.mockImplementationOnce(() => new Promise(() => {}));
    install.sending = true;
    install.retry();
    await settled();
    expect(install.answers).toEqual([['send', 'me@dead:22', 'me@dead']]);
    expect(consoleStore.machinesOf(cli).map((m) => m.hostKey)).toEqual(['local', 'me@dead']);
    expect(firstInstallNow(failure())).toEqual({ sending: 'Uploading', canSwitch: true });
  });

  it('says it is connected in the entry that asked, once the helper is there', async () => {
    createSessionManager.mockRejectedValueOnce(refused());
    await addMachineTo(cli, DEAD);
    await settled();
    await sendHelperTo(failure());
    expect(desk.settled).toEqual([]);
    createSessionManager.mockResolvedValueOnce({ id: 'sm2', connectionKey: 'me@dead' });
    install.retry();
    await settled();
    expect(desk.settled).toEqual([['cli', 'me@dead', 'Connected. The helper is installed on me@dead.']]);
  });

  it('leaves a connect that broke off after the yes to its own entry', async () => {
    createSessionManager.mockRejectedValueOnce(refused());
    await addMachineTo(cli, DEAD);
    await settled();
    await sendHelperTo(failure());
    createSessionManager.mockRejectedValueOnce(new Error(REASON));
    install.retry();
    await settled();
    expect(firstInstallNow(failure())).toBeNull();
    expect(desk.failed).toHaveLength(2);
    expect(showToast).toHaveBeenCalledOnce();
  });
});

describe('a machine that could not be connected', () => {
  it('gives the line back to the machine it was on and says the reason', async () => {
    const fail = await addDead();
    await fail();
    expect(consoleStore.targetOf(cli)?.hostKey).toBe('local');
    expect(entry()).toBe(`${REASON}. The next command runs on This PC.`);
    expect(connectFailedActs(failure())).toEqual({ back: null, edit: '/workspace me@dead' });
  });

  it('keeps the line where it is while something is typed on it, and offers the way back', async () => {
    const fail = await addDead();
    desk.input = 'rm build.log';
    await fail();
    expect(targets()).toEqual([]);
    expect(consoleStore.targetOf(cli)?.hostKey).toBe('me@dead');
    expect(connectFailedActs(failure())?.back?.hostKey).toBe('local');
    await backToMachine(failure(), 'local');
    expect(consoleStore.targetOf(cli)?.hostKey).toBe('local');
    expect(desk.input).toBe('rm build.log');
  });

  it('puts the line back when something was typed while the daemon answered', async () => {
    const fail = await addDead();
    onTarget = () => { desk.input = 'rm build.log'; };
    await fail();
    expect(targets()).toEqual(['local', 'me@dead']);
    expect(consoleStore.targetOf(cli)?.hostKey).toBe('me@dead');
  });

  it('never undoes a machine chosen meanwhile, here or in another window', async () => {
    const fail = await addDead();
    daemon.hosts.push({ hostKey: 'b3', number: 3, processId: 'm3' });
    daemon.target = 'b3';
    await fail();
    expect(daemon.target).toBe('b3');
    expect(desk.failed).toHaveLength(1);
  });

  it('Edit closes the machine and puts its command on the line, but never over typed text', async () => {
    const fail = await addDead();
    await fail();
    desk.input = 'half a command';
    expect((await editConnect(failure()))?.message).toContain('Something is typed');
    expect(desk.input).toBe('half a command');
    desk.input = '';
    expect(await editConnect(failure())).toBeNull();
    expect(desk.input).toBe('/workspace me@dead');
    expect(connectFailedActs(failure())).toBeNull();
  });
});

describe('connectLineOf', () => {
  it('writes the command for an address, and none for a saved connection or this computer', () => {
    expect(connectLineOf(DEAD)).toBe('/workspace me@dead');
    expect(connectLineOf({ ...DEAD, kind: 'wsl', uri: 'wsl://Ubuntu' })).toBe('/wsl Ubuntu');
    expect(connectLineOf({ ...DEAD, kind: 'wsl', uri: 'wsl://' })).toBe('/wsl');
    expect(connectLineOf({ ...DEAD, profileId: 'p' })).toBeNull();
    expect(connectLineOf({ ...DEAD, kind: 'local', uri: '' })).toBeNull();
  });
});

describe('a shell asked for on a desktop that has its console', () => {
  afterEach(() => { vi.restoreAllMocks(); });

  it('is a machine of that console, which comes to the front', async () => {
    createSessionManager.mockReturnValue(new Promise(() => {}));
    await openInConsole('d', cli, DEAD);
    expect(tryRequest.mock.calls.filter(([m]) => m === 'desktop:addMachineShell')).toHaveLength(1);
    expect(desk.fronted).toEqual([['d', 'cli']]);
    expect(desk.made).toEqual([]);
  });

  it('says why when the daemon refuses, and opens nothing', async () => {
    vi.spyOn(consoleStore, 'addMachine').mockResolvedValueOnce({ message: 'The console has too many machines.' });
    await openInConsole('d', cli, DEAD);
    expect(showToast).toHaveBeenCalledWith('Could not add the machine', 'me@dead: The console has too many machines.', 'error', expect.anything());
    expect(desk.made).toEqual([]);
  });

  it('gets a desktop of its own from a daemon without console ops, never a second command window', async () => {
    vi.spyOn(consoleStore, 'isUnsupported').mockReturnValue(true);
    await openInConsole('d', cli, DEAD);
    expect(desk.made).toHaveLength(1);
  });

  it('gets a desktop of its own while its key is not known, never this computer\'s shell', async () => {
    vi.spyOn(consoleStore, 'addMachine').mockResolvedValueOnce({ message: 'x', reason: KEY_UNKNOWN });
    await openInConsole('d', cli, { kind: 'psremote', uri: 'psremote://me@far', label: 'far', detail: '' });
    expect(desk.made).toEqual([['new', 'psremote', 'psremote://me@far', 'far', expect.anything()]]);
    expect(showToast).not.toHaveBeenCalled();
  });
});

describe('a page opened for a host', () => {
  const HOST = 'workspace://me@box';
  const onHost = { ...cli, id: 'there', sessionManagerId: undefined, source: { kind: 'ssh', uri: HOST } } as unknown as DesktopProcess;
  const optsOf = () => desk.made[0][4] as { onFailed?: () => void };

  it('makes a desktop on the host when the active one has its console, and never a machine of that console', () => {
    openPageOnHost('d', 'ssh', HOST);
    expect(desk.made).toEqual([['new', 'ssh', HOST, '', expect.objectContaining({ removeOnFailure: true })]]);
    expect(tryRequest).not.toHaveBeenCalled();
  });

  it('uses the active desktop while it has no console, and keeps it when the connect fails', () => {
    desk.desktops = [{ id: 'd', processes: [] }];
    openPageOnHost('d', 'ssh', HOST);
    expect(desk.made[0][0]).toBe('d');
    expect(optsOf().onFailed).toBeUndefined();
  });

  it('finds the host\'s desktop again after a reload', () => {
    desk.desktops = [{ id: 'd', processes: [cli] }, { id: 'h', processes: [onHost] }];
    openPageOnHost('d', 'ssh', HOST);
    expect(desk.made).toEqual([]);
    expect([desk.active, desk.fronted, desk.rebound]).toEqual([['h'], [['h', 'there']], ['there']]);
  });

  it.each([['empty', [], ['new']], ['in use', [cli], []]])('a new desktop whose connect fails goes only while it is %s', async (_n, processes, shut) => {
    openPageOnHost('d', 'ssh', HOST);
    desk.desktops = [{ id: 'd', processes: [cli] }, { id: 'new', processes }];
    optsOf().onFailed!();
    await Promise.resolve();
    expect(desk.shut).toEqual(shut);
  });
});
