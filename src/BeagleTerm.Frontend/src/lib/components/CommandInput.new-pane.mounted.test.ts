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

/** Ctrl+Shift+Enter: the console's line always starts in a new pane, whatever Enter and Ctrl+Enter would do with it. */
const cli = { id: 'p1', type: 'powershell', cliRole: 'cli', sessionManagerId: 'sm-1' };
const shell = { id: 'p2', type: 'powershell', sessionManagerId: 'sm-2' };
const home = { hostKey: 'local', label: 'This PC', number: 1, home: true };
const box = { hostKey: 'dev@box:22', label: 'box', number: 2, home: false, processId: 'm2' };
let host: HTMLElement;
let mounted: Record<string, unknown>;
let line: string;
let front: typeof cli | typeof shell;
let machine: typeof home | typeof box;

const flush = async () => { for (let i = 0; i < 10; i++) await tick(); };
const entry = () => host.querySelector<HTMLTextAreaElement>('textarea.input')!;
async function press(key: string, mods: KeyboardEventInit = {}) {
  const event = new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true, ...mods });
  entry().dispatchEvent(event);
  await flush();
  return event;
}
function type(text: string) {
  line = text;
  entry().value = text;
  entry().setSelectionRange(text.length, text.length);
}
const newPane = () => press('Enter', { ctrlKey: true, shiftKey: true });

beforeEach(async () => {
  line = '';
  front = cli;
  machine = home;
  mockSend.mockReset();
  fetchEnhancedPreview.mockReset().mockResolvedValue(null);
  const desktop = { id: 'd1', processes: [cli, shell], get foregroundProcessId() { return front.id; } };
  vi.spyOn(desktopStore, 'desktops', 'get').mockReturnValue([desktop] as never);
  vi.spyOn(desktopStore, 'activeDesktop', 'get').mockReturnValue(desktop as never);
  vi.spyOn(desktopStore, 'activeDesktopId', 'get').mockReturnValue('d1');
  vi.spyOn(desktopStore, 'activeForegroundProcess', 'get').mockImplementation(() => front as never);
  vi.spyOn(desktopStore, 'isSessionReady', 'get').mockReturnValue(true);
  vi.spyOn(connectionStore, 'bridgeStatus', 'get').mockReturnValue('connected');
  vi.spyOn(desktopStore, 'inputBuffer', 'get').mockImplementation(() => line);
  vi.spyOn(desktopStore, 'setInput').mockImplementation((v: string) => { line = v; });
  vi.spyOn(desktopStore, 'captureExecutionTarget').mockImplementation(() => ({ desktopId: 'd1', processId: front.id }));
  vi.spyOn(desktopStore, 'executeOn').mockReturnValue(true);
  vi.spyOn(desktopStore, 'createPtyProcess').mockReturnValue('new');
  vi.spyOn(consoleStore, 'isUnsupported').mockReturnValue(false);
  vi.spyOn(consoleStore, 'settingsOf').mockReturnValue({ hosts: [], target: null, shell: 'pwsh' } as never);
  vi.spyOn(consoleStore, 'machinesOf').mockReturnValue([home, box] as never);
  vi.spyOn(consoleStore, 'targetOf').mockImplementation(() => machine as never);
  vi.spyOn(consoleStore, 'shellOf').mockReturnValue('pwsh');
  vi.spyOn(consoleStore, 'statusOf').mockReturnValue('ready');
  vi.spyOn(consoleStore, 'shellInfo').mockReturnValue(undefined);
  vi.spyOn(consoleStore, 'sessionManagerOf').mockImplementation((m) => (m?.home ? 'sm-1' : 'sm-box'));
  vi.spyOn(consoleStore, 'accept').mockResolvedValue({ seq: 1, acceptId: 'a1' } as never);
  vi.spyOn(consoleStore, 'claimToRun').mockResolvedValue('mine');
  vi.spyOn(sessionManagerStore, 'getCwd').mockImplementation((id) => (id === 'sm-box' ? '/srv/shop' : '/home/dev/shop'));
});

afterEach(() => {
  unmount(mounted);
  host.remove();
  vi.restoreAllMocks();
});

async function render() {
  host = document.body.appendChild(document.createElement('div'));
  const overlay = { activeOverlay: null, getOrCreateOverlay: () => ({ bashMode: false }), openOverlay: vi.fn(), closeOverlay: vi.fn() };
  mounted = mount(CommandInput, { target: host, props: { desktopId: 'd1' } as never, context: new Map([['overlay-manager', overlay]]) }) as Record<string, unknown>;
  await flush();
}

/** One pane, running `argv` beside the console, and nothing run in the console itself. */
function openedPane(argv: [string, string[]], cwd: string) {
  expect(desktopStore.createPtyProcess).toHaveBeenCalledTimes(1);
  const call = vi.mocked(desktopStore.createPtyProcess).mock.calls[0];
  expect(call.slice(0, 3)).toEqual(['d1', ...argv]);
  expect(call[4]).toMatchObject({ cwd, beside: 'p1', split: { dir: 'h' }, byUser: true });
  expect(desktopStore.executeOn).not.toHaveBeenCalled();
  expect(line).toBe('');
}

describe('Ctrl+Shift+Enter in the console', () => {
  it.each([
    ['its own machine', home, 'local', '/home/dev/shop'],
    ['another machine', box, 'dev@box:22', '/srv/shop']
  ])('runs the line in a new pane on %s', async (_, on, hostKey, cwd) => {
    machine = on;
    await render();
    type('vim notes.md');
    expect((await newPane()).defaultPrevented).toBe(true);
    expect(consoleStore.accept).toHaveBeenCalledWith(cli, hostKey, 'vim notes.md', 'pane-right');
    openedPane(['vim', ['notes.md']], cwd);
  });

  it('does so for a line with an enhanced view too, without asking for one', async () => {
    fetchEnhancedPreview.mockResolvedValue({ title: 'Status', enter: 'enhanced', other: 'standard' });
    await render();
    type('git status');
    await newPane();
    openedPane(['git', ['status']], '/home/dev/shop');
    expect(fetchEnhancedPreview).not.toHaveBeenCalled();
  });

  it('runs the line as typed while a completion is selected', async () => {
    mockSend.mockImplementation((type: string, payload: Record<string, unknown>) => {
      if (type !== 'sm:completions') return;
      const completions = ['status', 'stash'].map((t) => ({ completionText: t, listItemText: t, resultType: 'command', toolTip: t }));
      queueMicrotask(() => handlers.get('completions:result')?.forEach((h) => h({
        correlationId: payload.correlationId, requestId: payload.requestId, result: { replacementIndex: 4, replacementLength: 2, completions }
      })));
    });
    await render();
    type('git st');
    await press(' ', { ctrlKey: true });
    await press('ArrowDown');
    expect(host.querySelector('[role="option"][aria-selected="true"]')?.textContent).toContain('status');
    await newPane();
    openedPane(['git', ['st']], '/home/dev/shop');
    expect(host.querySelector('[role="option"]')).toBeNull();
  });

  it('does nothing on an empty line', async () => {
    await render();
    type('  ');
    expect((await newPane()).defaultPrevented).toBe(true);
    expect(consoleStore.accept).not.toHaveBeenCalled();
    expect(desktopStore.createPtyProcess).not.toHaveBeenCalled();
    expect(line).toBe('  ');
  });

  it('keeps the line while the link is down', async () => {
    vi.spyOn(connectionStore, 'bridgeStatus', 'get').mockReturnValue('disconnected');
    await render();
    type('vim');
    await newPane();
    expect(consoleStore.accept).not.toHaveBeenCalled();
    expect(line).toBe('vim');
  });
});

it('is not a key of a shell that is not the console', async () => {
  front = shell;
  await render();
  type('vim');
  expect((await newPane()).defaultPrevented).toBe(false);
  expect(desktopStore.createPtyProcess).not.toHaveBeenCalled();
  expect(line).toBe('vim');
});
