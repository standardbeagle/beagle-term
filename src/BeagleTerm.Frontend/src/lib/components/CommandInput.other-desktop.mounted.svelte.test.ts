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
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { requestSmartCdJump, SMART_CD_JUMP_TYPE } from '$lib/stores/smart-cd-jumps';
import type { ObjectData } from '$lib/types/terminal';

/**
 * Every desktop keeps its command bar mounted. A line belongs to the bar it was typed in, whatever desktop is in front
 * by the time its host has answered.
 */
const cli1 = { id: 'p1', type: 'powershell', cliRole: 'cli', sessionManagerId: 'sm-1' };
const cli2 = { id: 'p2', type: 'powershell', cliRole: 'cli', sessionManagerId: 'sm-2' };
const home = { hostKey: 'local', label: 'This PC', number: 1, home: true };
const box = { hostKey: 'dev@box:22', label: 'box', number: 2, home: false, processId: 'm2' };
let front = $state('d1');
let host: HTMLElement;
let mounted: Record<string, unknown>[];
let line = '';
let target1: Record<string, unknown>;

const jump = {
  id: 'o1', typeName: SMART_CD_JUMP_TYPE, displayName: 'jump', kind: 'object',
  properties: { Host: 'dev@box:22', HostKind: 'workspace', HostUri: 'workspace://dev@box', HostLabel: 'box', Path: '/work/agnt', Label: 'box:/work/agnt' }
} as unknown as ObjectData;

function deferred<T>() {
  let resolve!: (v: T) => void;
  const promise = new Promise<T>((r) => { resolve = r; });
  return { promise, resolve };
}
const flush = async () => { for (let i = 0; i < 10; i++) await tick(); };

beforeEach(async () => {
  line = '';
  front = 'd1';
  target1 = home;
  fetchEnhancedPreview.mockReset().mockResolvedValue(null);
  const desktops = [
    { id: 'd1', processes: [cli1], foregroundProcessId: 'p1' },
    { id: 'd2', processes: [cli2], foregroundProcessId: 'p2' }
  ];
  const active = () => desktops.find((d) => d.id === front)!;
  vi.spyOn(desktopStore, 'desktops', 'get').mockReturnValue(desktops as never);
  vi.spyOn(desktopStore, 'activeDesktop', 'get').mockImplementation(() => active() as never);
  vi.spyOn(desktopStore, 'activeDesktopId', 'get').mockImplementation(() => front);
  vi.spyOn(desktopStore, 'activeForegroundProcess', 'get').mockImplementation(() => active().processes[0] as never);
  vi.spyOn(desktopStore, 'isSessionReady', 'get').mockReturnValue(true);
  vi.spyOn(connectionStore, 'bridgeStatus', 'get').mockReturnValue('connected');
  vi.spyOn(desktopStore, 'inputBuffer', 'get').mockImplementation(() => line);
  vi.spyOn(desktopStore, 'setInput').mockImplementation((v: string) => { line = v; });
  vi.spyOn(desktopStore, 'captureExecutionTarget').mockImplementation(() => ({ desktopId: front, processId: active().processes[0].id }));
  vi.spyOn(desktopStore, 'executeOn').mockReturnValue(true);
  vi.spyOn(desktopStore, 'addCommandError').mockImplementation(() => {});
  vi.spyOn(consoleStore, 'isUnsupported').mockReturnValue(false);
  vi.spyOn(consoleStore, 'settingsOf').mockReturnValue({ hosts: [], target: null, shell: 'pwsh' } as never);
  vi.spyOn(consoleStore, 'machinesOf').mockImplementation(() => [home, box] as never);
  vi.spyOn(consoleStore, 'targetOf').mockImplementation((c) => (c?.id === 'p1' ? target1 : home) as never);
  vi.spyOn(consoleStore, 'setTarget').mockResolvedValue(null);
  vi.spyOn(consoleStore, 'shellOf').mockReturnValue('pwsh');
  vi.spyOn(consoleStore, 'statusOf').mockReturnValue('ready');
  vi.spyOn(consoleStore, 'shellInfo').mockReturnValue(undefined);
  vi.spyOn(consoleStore, 'sessionManagerOf').mockImplementation((m) => (m?.home ? 'sm-1' : 'sm-box'));
  vi.spyOn(consoleStore, 'accept').mockResolvedValue({ seq: 1, acceptId: 'a1' } as never);
  vi.spyOn(consoleStore, 'claimToRun').mockResolvedValue('mine');
  host = document.createElement('div');
  document.body.appendChild(host);
  const overlay = { activeOverlay: null, getOrCreateOverlay: () => ({ bashMode: false }), openOverlay: vi.fn(), closeOverlay: vi.fn() };
  mounted = ['d1', 'd2'].map((desktopId) => {
    const slot = host.appendChild(document.createElement('div'));
    return mount(CommandInput, { target: slot, props: { desktopId } as never, context: new Map([['overlay-manager', overlay]]) }) as Record<string, unknown>;
  });
  await flush();
});

afterEach(() => {
  for (const m of mounted) unmount(m);
  host.remove();
  vi.restoreAllMocks();
});

const ranOnBox = () => {
  expect(consoleStore.accept).toHaveBeenCalledTimes(1);
  expect(vi.mocked(consoleStore.accept).mock.calls[0].slice(0, 2)).toEqual([cli1, 'dev@box:22']);
  expect(desktopStore.executeOn).toHaveBeenCalledTimes(1);
  expect(vi.mocked(desktopStore.executeOn).mock.calls[0][0]).toMatchObject({
    desktopId: 'd1', processId: 'p1', shell: { sessionManagerId: 'sm-box', hostKey: 'dev@box:22' }
  });
};

describe('a smart cd to another host, with two desktops open', () => {
  it('runs once, on the console it was typed in', async () => {
    requestSmartCdJump('p1', jump);
    await flush();
    ranOnBox();
  });

  it('runs there when another desktop is in front by the time the place is known', async () => {
    front = 'd2';
    await flush();
    requestSmartCdJump('p1', jump);
    await flush();
    ranOnBox();
  });

  it('runs there when the user goes to another desktop while the machine is chosen', async () => {
    const chosen = deferred<null>();
    vi.mocked(consoleStore.setTarget).mockImplementation(() => chosen.promise);
    requestSmartCdJump('p1', jump);
    await flush();
    front = 'd2';
    await flush();
    chosen.resolve(null);
    await flush();
    ranOnBox();
  });
});

describe('Ctrl+Enter, while its host is asked for the enhanced view', () => {
  async function askThenAnswer(meanwhile: () => void) {
    target1 = box;
    const preview = deferred<unknown>();
    fetchEnhancedPreview.mockImplementation(() => preview.promise);
    line = 'df';
    const entry = host.querySelector<HTMLTextAreaElement>('textarea.input')!;
    entry.value = line;
    entry.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', ctrlKey: true, bubbles: true, cancelable: true }));
    await flush();
    expect(consoleStore.accept).not.toHaveBeenCalled();
    meanwhile();
    await flush();
    preview.resolve({ title: 'Disks', enter: 'enhanced', other: 'standard' });
    await flush();
  }

  it('the line runs on its own machine after the user goes to another desktop', async () => {
    await askThenAnswer(() => { front = 'd2'; });
    ranOnBox();
  });

  it('the line runs on the machine it was sent to after the console is pointed at another', async () => {
    await askThenAnswer(() => { target1 = home; });
    ranOnBox();
  });
});

describe('Ctrl+Enter on a line without an enhanced view', () => {
  it.each([
    ['the console\'s own machine', () => home, '/home/dev/shop'],
    ['another machine', () => box, '/srv/shop']
  ])('opens its pane in the folder of %s', async (_, machine, folder) => {
    target1 = machine();
    vi.spyOn(sessionManagerStore, 'getCwd').mockImplementation((id) => (id === 'sm-1' ? '/home/dev/shop' : id === 'sm-box' ? '/srv/shop' : undefined));
    const open = vi.spyOn(desktopStore, 'createPtyProcess').mockReturnValue('new');
    line = 'vim notes.md';
    const entry = host.querySelector<HTMLTextAreaElement>('textarea.input')!;
    entry.value = line;
    entry.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', ctrlKey: true, bubbles: true, cancelable: true }));
    await flush();
    expect(open).toHaveBeenCalledTimes(1);
    expect(open.mock.calls[0].slice(0, 3)).toEqual(['d1', 'vim', ['notes.md']]);
    expect(open.mock.calls[0][4]).toMatchObject({ cwd: folder, beside: 'p1' });
  });
});

describe('a slash command after a jump', () => {
  async function enter(text: string) {
    line = text;
    const entry = host.querySelector<HTMLTextAreaElement>('textarea.input')!;
    entry.value = text;
    entry.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
    await flush();
  }
  let handler: ReturnType<typeof vi.fn>;
  beforeEach(async () => {
    handler = vi.fn().mockResolvedValue(true);
    unmount(mounted[0]);
    const overlay = { activeOverlay: null, getOrCreateOverlay: () => ({ bashMode: false }), openOverlay: vi.fn(), closeOverlay: vi.fn() };
    const slot = host.insertBefore(document.createElement('div'), host.firstChild);
    mounted[0] = mount(CommandInput, { target: slot, props: { desktopId: 'd1' } as never, context: new Map<string, unknown>([['overlay-manager', overlay], ['terminal-execute-handler', handler]]) }) as Record<string, unknown>;
    await flush();
  });

  it('is handed the machine captured with it', async () => {
    const shell = { sessionManagerId: 'sm-box', hostKey: 'dev@box:22', processId: 'm2' };
    vi.mocked(desktopStore.captureExecutionTarget).mockReturnValue({ desktopId: 'd1', processId: 'p1', shell });
    await enter('/claude');
    expect(handler).toHaveBeenCalledWith('/claude', expect.objectContaining({ processId: 'p1', shell }));
  });

  it('with @machine goes to that machine, without the word', async () => {
    await enter('@box /claude fix it');
    expect(handler).toHaveBeenCalledWith('/claude fix it', expect.objectContaining({
      shell: { sessionManagerId: 'sm-box', hostKey: 'dev@box:22', processId: 'm2' }
    }));
  });

  it('a line sent to the tab\'s own machine takes no other machine along', async () => {
    handler.mockResolvedValue(false);
    vi.mocked(desktopStore.captureExecutionTarget).mockReturnValue({
      desktopId: 'd1', processId: 'p1', shell: { sessionManagerId: 'sm-box', hostKey: 'dev@box:22', processId: 'm2' }
    });
    await enter('@1 ls');
    expect(vi.mocked(desktopStore.executeOn).mock.calls[0][0].shell).toBeUndefined();
  });
});
