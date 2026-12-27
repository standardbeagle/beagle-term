// @vitest-environment happy-dom
/**
 * The Serve menu in a mounted listing (docs/features/serve.md): a page row and a web-app folder row get "Serve ▸",
 * other rows do not; the listing's own folder gets a Serve button; the submenu shows each command it will run, and a
 * command already running there as "go to terminal" / "open in browser" — never a second start.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const answers = vi.hoisted(() => new Map<string, unknown>());
const tryRequest = vi.hoisted(() => vi.fn(async (method: string, payload: Record<string, unknown>) => {
  if (method === 'serve:detect') {
    const a = answers.get(payload.path as string);
    return a ? { ok: true, value: a } : { ok: false, error: { message: 'No such file or folder' } };
  }
  return { ok: false, error: { message: 'no backend in this test' } };
}));
vi.mock('$lib/stores/rpc', () => ({ tryRequest }));
vi.mock('$lib/stores/messages', () => ({ send: vi.fn(), on: () => () => {}, onConnectionChange: () => () => {}, discardQueued: () => {} }));
vi.mock('$lib/stores/keybindings.svelte', () => ({ keybindingsStore: { matchTreeAction: () => null } }));
const desktop = vi.hoisted(() => ({
  desktops: [{ id: 'd1', processes: [{ id: 'tab-1', daemonProcessId: 'p-run' }] }],
  activeDesktopId: 'd1',
  activeDesktop: { id: 'd1', foregroundProcessId: 'tab-1' },
  activeForegroundProcess: null,
  captureExecutionTarget: () => null,
  placeOfSession: () => null,
  createPtyProcess: vi.fn(() => 'tile-1'),
  setActiveDesktop: vi.fn(),
  foregroundProcess: vi.fn()
}));
vi.mock('$lib/stores/desktop.svelte', () => ({ desktopStore: desktop }));
vi.mock('$lib/stores/transfer.svelte', () => ({
  transferStore: { get: () => undefined, run: vi.fn() }, formatBytes: () => '', calculateSpeed: () => 0, formatSpeed: () => ''
}));
vi.mock('$lib/stores/overlay-manager.svelte', () => ({ getOverlayManager: () => ({}) }));
vi.mock('$lib/stores/session-manager.svelte', () => ({ sessionManagerStore: { getCwd: () => undefined, getSessionManager: () => undefined } }));
vi.mock('$lib/stores/notifications.svelte', () => ({ notificationStore: { showToast: vi.fn(), toasts: [] } }));
const openPage = vi.hoisted(() => vi.fn(async () => {}));
vi.mock('$lib/stores/browser-open', () => ({ openPage }));

import { mount, unmount, tick } from 'svelte';
import ObjectTable from '../ObjectTable.svelte';
import { serveStore } from '$lib/stores/serve.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

async function settle() {
  for (let i = 0; i < 6; i++) { await tick(); await Promise.resolve(); }
}

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
  answers.clear();
  // The store is the app's one cache: each test starts from what its own host answers.
  for (const p of ['/home/me', '/home/me/site', '/home/me/index.html', '/home/me/notes.md']) serveStore.invalidate('sm-1', p);
  document.body.innerHTML = '';
  vi.clearAllMocks();
});

function entry(name: string, isDir: boolean, i: number) {
  return {
    id: `f-${i}`, typeName: isDir ? 'System.IO.DirectoryInfo' : 'System.IO.FileInfo', displayName: name,
    kind: isDir ? 'directoryInfo' : 'fileInfo', path: `/home/me/${name}`,
    properties: { Name: name, Length: isDir ? undefined : 100 + i, LastWriteTime: '2026-11-25T10:52:00' },
    actions: []
  };
}

const LISTING = [entry('site', true, 1), entry('index.html', false, 2), entry('notes.md', false, 3)];

const staticEntry = (port: number, url: string, running: unknown = null) => ({
  id: 'static', label: 'Serve', command: 'python3', args: ['-m', 'http.server', String(port), '--bind', '127.0.0.1'],
  display: `python3 -m http.server ${port} --bind 127.0.0.1`, title: 'static · me', port, url, running
});

function webRoot(path: string) {
  return {
    path, directory: path, isDirectory: true, static: null, notes: [],
    commands: [
      { id: 'package.json:dev', label: 'dev', source: 'package.json', command: 'pnpm', args: ['dev'], display: 'pnpm dev',
        title: 'pnpm dev · site', serveLike: true, running: null },
      { id: 'package.json:start', label: 'start', source: 'package.json', command: 'pnpm', args: ['start'], display: 'pnpm start',
        title: 'pnpm start · site', serveLike: true, running: { processId: 'p-run', name: 'pnpm start · site', ports: [3000] } }
    ]
  };
}

async function mountListing(): Promise<HTMLElement> {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ObjectTable as never, { target: host, props: { objects: LISTING, sessionManagerId: 'sm-1' } }) as Record<string, unknown>;
  await settle();
  return host;
}

async function rightClick(el: HTMLElement, rowId: string) {
  el.querySelector<HTMLElement>(`[data-tree-row="${rowId}"]`)!
    .dispatchEvent(new MouseEvent('contextmenu', { clientX: 20, clientY: 30, bubbles: true, cancelable: true }));
  await settle();
}

const menuLabels = () => [...document.querySelectorAll('[data-testid="file-action-menu"] .fl-menu-label')].map((e) => e.textContent?.trim());
const serveItems = () => [...document.querySelectorAll('.context-menu[aria-label="Serve"] .context-menu-item')] as HTMLButtonElement[];

async function openServeFrom(el: HTMLElement, rowId: string) {
  await rightClick(el, rowId);
  const item = [...document.querySelectorAll<HTMLButtonElement>('[data-testid="file-action-menu"] [role="menuitem"]')]
    .find((b) => b.textContent?.includes('Serve ▸'));
  expect(item).toBeDefined();
  item!.click();
  await settle();
}

describe('Serve in the file listing', { timeout: 20_000 }, () => {
  it('a page file offers Serve; a file the host cannot serve does not', async () => {
    answers.set('/home/me/index.html', {
      path: '/home/me/index.html', directory: '/home/me', isDirectory: false, commands: [], notes: [],
      static: staticEntry(8123, 'http://127.0.0.1:8123/index.html')
    });
    answers.set('/home/me/notes.md', { path: '/home/me/notes.md', directory: '/home/me', isDirectory: false, static: null, commands: [], notes: [] });
    const el = await mountListing();

    await rightClick(el, 'f-2');
    expect(menuLabels()).toContain('Serve ▸');
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await settle();

    await rightClick(el, 'f-3');
    expect(menuLabels()).not.toContain('Serve ▸');
    // The host was asked about each — the page holds no list of servable extensions.
    expect(tryRequest).toHaveBeenCalledWith('serve:detect', { sessionManagerId: 'sm-1', path: '/home/me/notes.md' });
  });

  it('serving a page starts the static server in a terminal in its folder, named for it', async () => {
    answers.set('/home/me/index.html', {
      path: '/home/me/index.html', directory: '/home/me', isDirectory: false, commands: [], notes: [],
      static: staticEntry(8123, 'http://127.0.0.1:8123/index.html')
    });
    const el = await mountListing();
    await openServeFrom(el, 'f-2');

    const items = serveItems();
    expect(items.map((b) => b.textContent?.trim())).toEqual(['Serve  —  python3 -m http.server 8123 --bind 127.0.0.1']);
    items[0].click();
    await settle();

    expect(desktop.createPtyProcess).toHaveBeenCalledWith('d1', 'python3', ['-m', 'http.server', '8123', '--bind', '127.0.0.1'], undefined,
      { name: 'static · me', byUser: true, cwd: '/home/me', rerun: true });
    expect(tryRequest).toHaveBeenCalledWith('serve:waitListening',
      expect.objectContaining({ sessionManagerId: 'sm-1', path: '/home/me/index.html', entryId: 'static', port: 8123 }), expect.anything());
  });

  it('a web-app folder lists its commands, and one already running is offered as go-to / open, not started again', async () => {
    answers.set('/home/me/site', webRoot('/home/me/site'));
    const el = await mountListing();
    await openServeFrom(el, 'f-1');

    expect(serveItems().map((b) => b.textContent?.trim())).toEqual([
      'dev  —  pnpm dev',
      'start: running — go to terminal',
      'start: open in browser'
    ]);

    serveItems()[1].click();
    await settle();
    expect(desktop.setActiveDesktop).toHaveBeenCalledWith('d1');
    expect(desktop.foregroundProcess).toHaveBeenCalledWith('d1', 'tab-1');
    expect(desktop.createPtyProcess).not.toHaveBeenCalled();
  });

  it('open in browser goes to the port the running terminal listens on, in a panel', async () => {
    answers.set('/home/me/site', webRoot('/home/me/site'));
    const el = await mountListing();
    await openServeFrom(el, 'f-1');

    serveItems()[2].click();
    await settle();
    expect(openPage).toHaveBeenCalledWith({ url: 'http://localhost:3000/', sessionManagerId: 'sm-1', target: 'panel' });
  });

  it('the listing\'s own folder gets a Serve button once the host says it can be served', async () => {
    answers.set('/home/me', webRoot('/home/me'));
    const el = await mountListing();
    expect(el.querySelector('[data-testid="file-listing-serve"]')).toBeNull();

    el.querySelector<HTMLElement>('[data-testid="file-listing"]')!.dispatchEvent(new PointerEvent('pointerenter'));
    await settle();
    const button = el.querySelector<HTMLButtonElement>('[data-testid="file-listing-serve"]');
    expect(button).not.toBeNull();

    button!.click();
    await settle();
    expect(serveItems()[0].textContent?.trim()).toBe('dev  —  pnpm dev');
  });

  it('a folder that is no web root gets no Serve button', async () => {
    answers.set('/home/me', { path: '/home/me', directory: '/home/me', isDirectory: true, static: null, commands: [], notes: [] });
    const el = await mountListing();
    el.querySelector<HTMLElement>('[data-testid="file-listing"]')!.dispatchEvent(new PointerEvent('pointerenter'));
    await settle();
    expect(el.querySelector('[data-testid="file-listing-serve"]')).toBeNull();
  });
});
