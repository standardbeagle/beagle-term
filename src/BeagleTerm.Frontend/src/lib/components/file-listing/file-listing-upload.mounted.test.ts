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

const { handlers, run } = vi.hoisted(() => ({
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
vi.mock('$lib/utils/pick-local-paths', () => ({ pickLocalPaths: async () => ({ ok: true, paths: ['C:\\tmp\\new.txt'] }) }));
vi.mock('$lib/utils/source', async (original) => ({
  ...(await original<typeof import('$lib/utils/source')>()),
  isTransferEligible: () => true,
  isUploadEligible: () => true
}));

import { mount, unmount, tick } from 'svelte';
import FileListing from './FileListing.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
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
  const file = {
    id: 'f1', typeName: 'System.IO.FileInfo', displayName: 'a.txt', kind: 'fileInfo', path: '/home/me/a.txt',
    properties: { Name: 'a.txt', Length: 1 }, actions: []
  };
  mounted = mount(FileListing, { target: host, props: { objects: [file] as never, sessionManagerId: 'sm-1' } }) as Record<string, unknown>;
  await settle();
});

afterEach(async () => {
  await unmount(mounted);
  host.remove();
});

const messages = () => rows().slice(1).flatMap((e) => e.outputs.map((o) => ('message' in o ? o.message : '')));
const uploadButton = () => [...host.querySelectorAll<HTMLButtonElement>('button')].find((b) => b.textContent!.includes('Upload files'))!;

describe('uploading from a listing', () => {
  it('keeps the listing open while the upload runs and after it', async () => {
    run.mockResolvedValue({ ok: true });
    uploadButton().click();
    await settle();

    expect(run).toHaveBeenCalledWith('transfer:uploadTree', { localPaths: ['C:\\tmp\\new.txt'], targetDir: '/home/me', sessionManagerId: 'sm-1' });
    expect(messages()).toEqual(['Uploading 1 item to /home/me: new.txt']);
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
