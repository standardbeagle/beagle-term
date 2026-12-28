// @vitest-environment happy-dom
// Uploading from a listing puts messages under it, and the listing stays open: the real listing, row actions, desktop
// store and list rule. The picker, the transfer and the backend are stand-ins.
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL listing; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

// The same for its reactive map: the server build's is a plain Map, and the listing would not follow it.
vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});

const { handlers, run, tryRequest, picked } = vi.hoisted(() => ({
  tryRequest: vi.fn(),
  picked: { wait: Promise.resolve() as Promise<void> },
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  run: vi.fn()
}));
vi.mock('$lib/stores/messages', async (original) => ({
  ...(await original<typeof import('$lib/stores/messages')>()),
  send: vi.fn(),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  },
  discardQueued: vi.fn(),
  onConnectionChange: () => () => {}
}));
vi.mock('$lib/stores/transfer.svelte', async (original) => {
  const actual = await original<typeof import('$lib/stores/transfer.svelte')>();
  return { ...actual, transferStore: { get: () => undefined, run } };
});
vi.mock('$lib/stores/rpc', async (original) => ({ ...(await original<typeof import('$lib/stores/rpc')>()), tryRequest }));
vi.mock('$lib/utils/pick-local-paths', () => ({
  pickLocalPaths: async () => { await picked.wait; return { ok: true, paths: ['C:\\tmp\\new.txt'] }; }
}));
vi.mock('$lib/utils/source', async (original) => ({
  ...(await original<typeof import('$lib/utils/source')>()),
  isTransferEligible: () => true,
  isUploadEligible: () => true
}));

import { mount, unmount, tick } from 'svelte';
import FileListing from './FileListing.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { consoleStore } from '$lib/stores/console.svelte';
import { forgetUploaded } from './uploaded-rows.svelte';
import { planList } from '$lib/utils/console-list';

let host: HTMLElement;
let mounted: Record<string, unknown>;

async function settle() {
  for (let i = 0; i < 6; i++) { await tick(); await new Promise((r) => setTimeout(r, 2)); }
}
const rows = () => desktopStore.executionsForDesktop('d1');
const collapsed = () => [...planList(rows().map((execution) => ({ execution }))).collapsed];

beforeEach(async () => {
  run.mockReset();
  picked.wait = Promise.resolve();
  forgetUploaded('ls-1');
  tryRequest.mockReset();
  tryRequest.mockImplementation(async (type: string) => type === 'sm:children'
    ? { ok: true, value: { children: [onHost('b-old.txt', 5), onHost('new.txt', 2048)] } }
    : { ok: false, error: { code: 'x', message: 'not here' } });
  desktopStore.cleanup();
  desktopStore.initialize();
  for (const handler of handlers.get('desktop:restored') ?? []) handler({
    desktops: [{
      id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true,
      processes: [{ id: 'p1', type: 'powershell', name: 'PowerShell', isForeground: true }]
    }]
  });
  // The listing's own row: the typed `ls`.
  desktopStore.addCommandInfo('ls', 'listing');
  await new Promise((r) => setTimeout(r, 2));
  host = document.createElement('div');
  document.body.appendChild(host);
  await show([onHost('a.txt', 1)]);
});

/** A file as the host lists it. */
function onHost(name: string, length: number) {
  return {
    id: `h-${name}-${length}`, typeName: 'System.IO.FileInfo', displayName: name, kind: 'fileInfo', path: `/home/me/${name}`,
    properties: { Name: name, Length: length }, actions: []
  };
}

async function show(objects: unknown[]) {
  mounted = mount(FileListing, { target: host, props: { objects: objects as never, sessionManagerId: 'sm-1', viewKey: 'ls-1' } }) as Record<string, unknown>;
  await settle();
}

afterEach(async () => {
  await unmount(mounted);
  host.remove();
});

const messages = () => rows().slice(1).flatMap((e) => e.outputs.map((o) => ('message' in o ? o.message : '')));
const uploadButton = () => [...host.querySelectorAll<HTMLButtonElement>('button')].find((b) => b.textContent!.includes('Upload files'))!;

const DONE = { ok: true, transferId: 't1', localPath: '/home/me', filesTransferred: 1, entry: { filename: 'new.txt', bytesTransferred: 2048 } };
const listed = () => [...host.querySelectorAll('[data-tree-row]')].map((r) => /[\w-]+\.txt/.exec(r.textContent!)?.[0]);

describe('uploading from a listing', () => {
  it('shows the file that was sent, and nothing else that is new there', async () => {
    run.mockResolvedValue(DONE);
    uploadButton().click();
    await settle();
    expect(listed()).toEqual(['a.txt', 'new.txt']);

    // A desktop switch builds the listing again.
    await unmount(mounted);
    await show([onHost('a.txt', 1)]);
    expect(listed()).toEqual(['a.txt', 'new.txt']);
  });

  it('sends to the session it was started on, also when another tab is in front when the picker closes', async () => {
    await unmount(mounted);
    let choose = () => {};
    picked.wait = new Promise((r) => { choose = r; });
    run.mockResolvedValue(DONE);
    const front = vi.spyOn(desktopStore, 'activeForegroundProcess', 'get').mockReturnValue({ id: 'p1', type: 'powershell', name: 'x', sessionManagerId: 'sm-a' } as never);
    mounted = mount(FileListing, { target: host, props: { objects: [onHost('a.txt', 1)] as never, viewKey: 'ls-1' } }) as Record<string, unknown>;
    await settle();
    uploadButton().click();
    await settle();
    front.mockReturnValue({ id: 'p2', type: 'powershell', name: 'y', sessionManagerId: 'sm-b' } as never);
    choose();
    await settle();
    front.mockRestore();
    expect(run).toHaveBeenCalledWith('transfer:uploadTree', expect.objectContaining({ sessionManagerId: 'sm-a' }));
    expect(tryRequest).toHaveBeenCalledWith('sm:children', expect.objectContaining({ sessionManagerId: 'sm-a' }), expect.anything());
  });

  it('puts a file that replaced one in its row', async () => {
    await unmount(mounted);
    await show([onHost('new.txt', 1), onHost('z.txt', 1)]);
    run.mockResolvedValue(DONE);
    uploadButton().click();
    await settle();
    expect(listed()).toEqual(['new.txt', 'z.txt']);
    expect(host.querySelector('[data-testid="file-listing-summary"]')!.textContent).toMatch(/2 files \(2\.0k\)/);
  });

  it('adds nothing when the upload failed', async () => {
    run.mockResolvedValue({ ok: false, error: 'disk full' });
    uploadButton().click();
    await settle();
    expect(listed()).toEqual(['a.txt']);
    expect(tryRequest).not.toHaveBeenCalledWith('sm:children', expect.anything(), expect.anything());
  });

  it('says how it ended in the console it was started from, also when another is in front by then', async () => {
    let choose = () => {};
    picked.wait = new Promise((r) => { choose = r; });
    run.mockResolvedValue(DONE);
    uploadButton().click();
    await settle();
    const inFront = vi.spyOn(desktopStore, 'captureExecutionTarget').mockReturnValue({ desktopId: 'd1', processId: 'other' });
    choose();
    await settle();
    inFront.mockRestore();
    expect(messages()).toContain('Upload complete: new.txt (2.0 KB) -> /home/me');
  });

  it.each([
    ['the console\'s own session', undefined],
    ['another machine of the console', [{ processId: 'shell', sessionManagerId: 'sm-1', hostKey: 'h' }]]
  ])('says it in the console, not in a terminal tile with the same session: %s', async (_name, shells) => {
    // The tile comes first, and another tab is in front.
    for (const handler of handlers.get('desktop:restored') ?? []) handler({
      desktops: [{
        id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true,
        processes: [
          { id: 'tile', type: 'pty', name: 'top', sessionManagerId: 'sm-1' },
          { id: 'folder', type: 'viewer', name: 'me', sessionManagerId: 'sm-1' },
          { id: 'p1', type: 'powershell', name: 'PowerShell', ...(shells ? {} : { sessionManagerId: 'sm-1' }) },
          { id: 'p2', type: 'powershell', name: 'Other', isForeground: true }
        ]
      }]
    });
    const machines = vi.spyOn(consoleStore, 'machineShellsOf').mockImplementation((id) => (id === 'p1' ? shells ?? [] : []));
    const said = vi.spyOn(desktopStore, 'addSystemInfo');
    run.mockResolvedValue(DONE);
    uploadButton().click();
    await settle();
    expect(said.mock.calls.map((c) => c[2])).toEqual([{ desktopId: 'd1', processId: 'p1' }, { desktopId: 'd1', processId: 'p1' }]);
    machines.mockRestore();
    said.mockRestore();
  });

  it('keeps the listing open while the upload runs and after it', async () => {
    run.mockResolvedValue(DONE);
    uploadButton().click();
    await settle();

    expect(run).toHaveBeenCalledWith('transfer:uploadTree', { localPaths: ['C:\\tmp\\new.txt'], targetDir: '/home/me', sessionManagerId: 'sm-1' });
    expect(messages()).toEqual(['Uploading 1 item to /home/me: new.txt', 'Upload complete: new.txt (2.0 KB) -> /home/me']);
    expect(collapsed()).toEqual([]);
  });

  it.each([
    ['Cancelled', 'Upload to /home/me cancelled'],
    ['disk full', 'Upload to /home/me failed: disk full']
  ])('keeps it open when the upload ends with %s', async (error, message) => {
    run.mockImplementation(() => new Promise((r) => setTimeout(() => r({ ok: false, error }), 5)));
    uploadButton().click();
    await settle();

    expect(messages()).toContain(message);
    expect(collapsed()).toEqual([]);
  });

  it('keeps it open when a drop is refused', async () => {
    const drop = new Event('drop', { bubbles: true, cancelable: true });
    Object.defineProperty(drop, 'dataTransfer', { value: { files: [], types: ['Files'] } });
    host.querySelector('[data-testid="file-listing"]')!.dispatchEvent(drop);
    await settle();

    expect(messages()).toEqual(['No files dropped']);
    expect(collapsed()).toEqual([]);
  });
});
