// @vitest-environment happy-dom
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));
vi.mock('$lib/stores/messages', async (original) => ({
  ...(await original<typeof import('$lib/stores/messages')>()),
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  },
  discardQueued: vi.fn(),
  onConnectionChange: () => () => {}
}));

const fetchEnhancedPreview = vi.hoisted(() => vi.fn());
vi.mock('$lib/stores/enhanced-commands', async (original) => ({
  ...(await original<typeof import('$lib/stores/enhanced-commands')>()), fetchEnhancedPreview
}));

// Mounts the REAL input; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});

import { mount, unmount, tick } from 'svelte';
import CommandInput from './CommandInput.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { connectionStore } from '$lib/stores/connection.svelte';
import { consoleStore } from '$lib/stores/console.svelte';
import { consoleUi } from '$lib/stores/console-ui.svelte';
import { unsentLines } from '$lib/stores/unsent-lines';

/** Ctrl+C between Enter and `sm:exec`: the line is accepted and claimed with the daemon, and no host has it yet. */
const cli = { id: 'p1', type: 'powershell', cliRole: 'cli', sessionManagerId: 'sm-1' };
let machine: Record<string, unknown>;
let host: HTMLElement;
let mounted: Record<string, unknown>;
let line = '';
let settle: ((processId: string) => void) | null;
let sm: string | undefined;
let failed = false;

function deferred<T>() {
  let resolve!: (v: T) => void;
  const promise = new Promise<T>((r) => { resolve = r; });
  return { promise, resolve };
}
const flush = async () => { for (let i = 0; i < 10; i++) await tick(); };
let accept: ReturnType<typeof deferred<{ seq: number; acceptId: string } | null>>;
let claim: ReturnType<typeof deferred<Awaited<ReturnType<typeof consoleStore.claimToRun>>>>;

async function submit(command: string, keys: KeyboardEventInit = {}) {
  line = command;
  const entry = host.querySelector<HTMLTextAreaElement>('textarea.input')!;
  entry.value = command;
  entry.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true, ...keys }));
  await flush();
}

beforeEach(async () => {
  line = '';
  fetchEnhancedPreview.mockReset().mockResolvedValue(null);
  sm = 'sm-1';
  settle = null;
  machine = { hostKey: 'local', label: 'This PC', number: 1, home: true };
  unsentLines._reset();
  accept = deferred();
  claim = deferred();
  vi.spyOn(desktopStore, 'activeDesktop', 'get').mockReturnValue({ id: 'd1', processes: [cli], foregroundProcessId: 'p1' } as never);
  vi.spyOn(desktopStore, 'desktops', 'get').mockReturnValue([{ id: 'd1', processes: [cli], foregroundProcessId: 'p1' }] as never);
  vi.spyOn(desktopStore, 'activeForegroundProcess', 'get').mockReturnValue(cli as never);
  vi.spyOn(desktopStore, 'isSessionReady', 'get').mockReturnValue(true);
  vi.spyOn(connectionStore, 'bridgeStatus', 'get').mockReturnValue('connected');
  vi.spyOn(desktopStore, 'inputBuffer', 'get').mockImplementation(() => line);
  vi.spyOn(desktopStore, 'setInput').mockImplementation((v: string) => { line = v; });
  vi.spyOn(desktopStore, 'captureExecutionTarget').mockReturnValue({ desktopId: 'd1', processId: 'p1' });
  vi.spyOn(desktopStore, 'executeOn').mockReturnValue(true);
  vi.spyOn(desktopStore, 'addWithdrawn').mockImplementation(() => {});
  vi.spyOn(consoleStore, 'isUnsupported').mockReturnValue(false);
  vi.spyOn(consoleStore, 'settingsOf').mockReturnValue({ hosts: [], target: null, shell: 'pwsh' } as never);
  vi.spyOn(consoleStore, 'machinesOf').mockImplementation(() => [machine] as never);
  vi.spyOn(consoleStore, 'targetOf').mockImplementation(() => machine as never);
  vi.spyOn(consoleStore, 'shellOf').mockReturnValue('pwsh');
  failed = false;
  vi.spyOn(consoleStore, 'statusOf').mockImplementation(() => (failed ? 'failed' : sm ? 'ready' : 'connecting'));
  vi.spyOn(consoleStore, 'shellInfo').mockReturnValue({} as never);
  vi.spyOn(consoleStore, 'claim').mockResolvedValue(true);
  vi.spyOn(desktopStore, 'addCommandError').mockImplementation(() => {});
  vi.spyOn(consoleStore, 'sessionManagerOf').mockImplementation(() => sm);
  vi.spyOn(consoleStore, 'onShellSettled').mockImplementation((fn) => { settle = fn; return () => { settle = null; }; });
  vi.spyOn(consoleStore, 'accept').mockImplementation(() => accept.promise);
  vi.spyOn(consoleStore, 'claimToRun').mockImplementation(() => claim.promise);
  vi.spyOn(consoleStore, 'withdraw').mockImplementation(() => {});
  host = document.createElement('div');
  document.body.appendChild(host);
  const overlay = { activeOverlay: null, getOrCreateOverlay: () => ({ bashMode: false }), openOverlay: vi.fn(), closeOverlay: vi.fn() };
  mounted = mount(CommandInput, { target: host, props: { desktopId: 'd1' } as never, context: new Map([['overlay-manager', overlay]]) }) as Record<string, unknown>;
  await flush();
});

afterEach(() => {
  unmount(mounted);
  host.remove();
  vi.restoreAllMocks();
});

describe('Ctrl+C before the line was sent', () => {
  it('while it is accepted: the block says so at once, the row is given back, nothing runs', async () => {
    await submit('Start-Sleep 60');
    expect(consoleStore.accept).toHaveBeenCalled();
    expect(unsentLines.withdrawNewest('p1')).toBe(true);
    expect(desktopStore.addWithdrawn).toHaveBeenCalledWith(expect.objectContaining({ processId: 'p1' }), 'Start-Sleep 60', undefined, 'Start-Sleep 60');
    accept.resolve({ seq: 3, acceptId: 'a1' });
    await flush();
    expect(consoleStore.withdraw).toHaveBeenCalledWith(cli, 'a1', expect.any(Function));
    expect(consoleStore.claimToRun).not.toHaveBeenCalled();
    expect(desktopStore.executeOn).not.toHaveBeenCalled();
  });

  it('while it is claimed: nothing runs, though the claim is this window\'s', async () => {
    await submit('Start-Sleep 60');
    accept.resolve({ seq: 3, acceptId: 'a1' });
    await flush();
    expect(unsentLines.withdrawNewest('p1')).toBe(true);
    claim.resolve('mine');
    await flush();
    expect(desktopStore.executeOn).not.toHaveBeenCalled();
    expect(desktopStore.addWithdrawn).toHaveBeenCalledTimes(1);
  });

  it('while it is claimed, and another window has it: the block is followed by a word that it runs there', async () => {
    await submit('Start-Sleep 60');
    accept.resolve({ seq: 3, acceptId: 'a1' });
    await flush();
    unsentLines.withdrawNewest('p1');
    claim.resolve('taken');
    await flush();
    expect(consoleStore.withdraw).not.toHaveBeenCalled();
    expect(desktopStore.addCommandError).toHaveBeenCalledWith('Start-Sleep 60', expect.stringContaining('another window'), expect.objectContaining({ desktopId: 'd1' }));
  });

  it.each([
    ['its machine was closed meanwhile: nobody runs it, and nothing is claimed about another window', 'gone' as const, 0],
    ['the answer is lost: the row is given back once the link is up', { reason: 'no-answer', message: '' } as never, 1]
  ])('while it is claimed, and %s', async (_what, answer, given) => {
    await submit('Start-Sleep 60');
    accept.resolve({ seq: 3, acceptId: 'a1' });
    await flush();
    unsentLines.withdrawNewest('p1');
    claim.resolve(answer);
    await flush();
    expect(consoleStore.withdraw).toHaveBeenCalledTimes(given);
    expect(desktopStore.addCommandError).not.toHaveBeenCalled();
    expect(desktopStore.executeOn).not.toHaveBeenCalled();
  });

  it('while its host is asked for the enhanced view (Ctrl+Enter): it is not even accepted', async () => {
    const preview = deferred<null>();
    fetchEnhancedPreview.mockImplementation(() => preview.promise);
    await submit('Start-Sleep 60', { ctrlKey: true });
    expect(fetchEnhancedPreview).toHaveBeenCalled();
    expect(line).toBe('');
    expect(unsentLines.withdrawNewest('p1')).toBe(true);
    preview.resolve(null);
    await flush();
    expect(consoleStore.accept).not.toHaveBeenCalled();
    expect(desktopStore.addWithdrawn).toHaveBeenCalledTimes(1);
  });

  it('with a daemon that keeps no console rows: nothing runs', async () => {
    await submit('Start-Sleep 60');
    expect(unsentLines.withdrawNewest('p1')).toBe(true);
    accept.resolve(null);
    await flush();
    expect(desktopStore.executeOn).not.toHaveBeenCalled();
  });

  it('while its machine is connecting: it no longer waits, and does not start when the machine is up', async () => {
    sm = undefined;
    machine = { hostKey: 'box', label: 'box', number: 2, home: false, processId: 'm2' };
    // The same command waits for another machine: its row stays.
    const other = consoleUi.noteWaiting('p1', 'other', 'Start-Sleep 60');
    await submit('Start-Sleep 60');
    accept.resolve({ seq: 3, acceptId: 'a1' });
    await flush();
    expect(consoleUi.waitingOf('p1').map((r) => r.machine)).toEqual(['other', 'box']);
    expect(settle).not.toBeNull();
    expect(unsentLines.withdrawNewest('p1')).toBe(true);
    expect(consoleUi.waitingOf('p1').map((r) => r.machine)).toEqual(['other']);
    other();
    expect(consoleUi.waitingOf('p1')).toEqual([]);
    expect(consoleStore.withdraw).toHaveBeenCalledWith(cli, 'a1', expect.any(Function));
    expect(desktopStore.addWithdrawn).toHaveBeenCalledWith(expect.anything(), 'Start-Sleep 60', 'box', 'Start-Sleep 60');
    expect(settle).toBeNull();
    expect(desktopStore.executeOn).not.toHaveBeenCalled();
  });

  it('says so when another window had already started it', async () => {
    await submit('Start-Sleep 60');
    unsentLines.withdrawNewest('p1');
    accept.resolve({ seq: 3, acceptId: 'a1' });
    await flush();
    vi.mocked(consoleStore.withdraw).mock.calls[0][2]!();
    expect(desktopStore.addCommandError).toHaveBeenCalledWith('Start-Sleep 60', expect.stringContaining('another window'), expect.objectContaining({ desktopId: 'd1' }));
  });

  it('a machine that failed while the line was accepted is not waited for', async () => {
    sm = undefined;
    machine = { hostKey: 'box', label: 'box', number: 2, home: false, processId: 'm2' };
    await submit('ls');
    failed = true;
    accept.resolve({ seq: 3, acceptId: 'a1' });
    await flush();
    expect(settle).toBeNull();
    expect(consoleStore.claim).toHaveBeenCalledWith(cli, 'a1', 'failed', 'never-connected');
    expect(desktopStore.addCommandError).toHaveBeenCalledWith('ls', 'failed · box never connected', expect.objectContaining({ desktopId: 'd1' }));
    expect(unsentLines.withdrawNewest('p1')).toBe(false);
  });

  it('a line that waited and was sent is no longer there to take back', async () => {
    sm = undefined;
    machine = { hostKey: 'box', label: 'box', number: 2, home: false, processId: 'm2' };
    await submit('ls');
    accept.resolve({ seq: 3, acceptId: 'a1' });
    await flush();
    sm = 'sm-2';
    settle!('m2');
    claim.resolve('mine');
    await flush();
    expect(desktopStore.executeOn).toHaveBeenCalledTimes(1);
    expect(unsentLines.withdrawNewest('p1')).toBe(false);
  });

  it('a line that was sent is the running command\'s to stop', async () => {
    await submit('ls');
    accept.resolve({ seq: 3, acceptId: 'a1' });
    claim.resolve('mine');
    await flush();
    expect(desktopStore.executeOn).toHaveBeenCalledTimes(1);
    expect(unsentLines.withdrawNewest('p1')).toBe(false);
  });
});
