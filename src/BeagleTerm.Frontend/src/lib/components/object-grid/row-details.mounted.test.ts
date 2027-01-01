// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL table and file listing; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { tryRequest } = vi.hoisted(() => ({ tryRequest: vi.fn() }));
vi.mock('$lib/stores/rpc', () => ({ tryRequest }));
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(), on: () => () => {}, onConnectionChange: () => () => {}, discardQueued: () => {}
}));
vi.mock('$lib/stores/keybindings.svelte', () => ({ keybindingsStore: { matchTreeAction: () => null } }));
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: { desktops: [], activeDesktopId: 'd1', activeForegroundProcess: null, captureExecutionTarget: () => null }
}));
vi.mock('$lib/stores/transfer.svelte', () => ({
  transferStore: { get: () => undefined, run: vi.fn() }, formatBytes: () => '', calculateSpeed: () => 0, formatSpeed: () => ''
}));
vi.mock('$lib/stores/overlay-manager.svelte', () => ({ getOverlayManager: () => ({}) }));
vi.mock('$lib/stores/session-manager.svelte', () => ({ sessionManagerStore: { getCwd: () => undefined, getSessionManager: () => undefined } }));

import { mount, unmount, tick } from 'svelte';
import ObjectTable from '../ObjectTable.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

async function settle() {
  for (let i = 0; i < 6; i++) { await tick(); await Promise.resolve(); }
}

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
  tryRequest.mockReset();
});

const columns = [{ name: 'Mode', label: 'Mode' }, { name: 'Name', label: 'Name' }];
const file = (over: Record<string, unknown> = {}) => ({
  id: 'f1', typeName: 'System.IO.FileInfo', displayName: 'a.txt', kind: 'fileInfo', path: 'C:\\w\\a.txt', partial: true,
  properties: { Name: 'a.txt', FullName: 'C:\\w\\a.txt' }, columns, columnValues: ['-a----', 'a.txt'], actions: [], ...over
});
const other = {
  id: 'p1', typeName: 'X', displayName: 'x', kind: 'generic', properties: { Name: 'x' }, columns, columnValues: ['', 'x'], actions: []
};
const whole = { Name: 'a.txt', FullName: 'C:\\w\\a.txt', VersionInfo: 'File: C:\\w\\a.txt', CreationTime: '2026-12-31T10:00:00Z' };
const asked = ['sm:grid-details', { sessionManagerId: 'sm-1', rowId: 'f1', path: 'C:\\w\\a.txt' }, expect.anything()];

async function open(objects: unknown[]) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ObjectTable as never, { target: host, props: { objects, sessionManagerId: 'sm-1' } }) as Record<string, unknown>;
  await settle();
  (host.querySelector('.info-btn') as HTMLButtonElement).click();
  await settle();
}
const names = () => [...host!.querySelectorAll('.property-key')].map((k) => k.textContent);

// The file listing draws rows that are all files; a mixed result is drawn by the table itself.
describe.each([['the file listing', [file()]], ['the table', [file(), other]]])('the info panel of %s', (_name, objects) => {
  it('asks for the members a listing leaves out and shows them all', async () => {
    tryRequest.mockResolvedValue({ ok: true, value: { properties: whole } });
    await open(objects);
    expect(tryRequest).toHaveBeenCalledWith(...asked);
    expect(names()).toEqual(Object.keys(whole));
    expect(host!.querySelector('[role="status"]')).toBeNull();
  });

  it('shows what the row has while it asks, and offers a retry when the shell is busy', async () => {
    let answer: (v: unknown) => void = () => {};
    tryRequest.mockReturnValueOnce(new Promise((r) => { answer = r; }));
    await open(objects);
    expect(names()).toEqual(['Name', 'FullName']);

    answer({ ok: false, error: { message: 'The session is busy running a command' } });
    await settle();
    const note = host!.querySelector('[data-testid="row-details-error"]')!;
    expect(note.textContent).toContain('busy');
    expect(names()).toEqual(['Name', 'FullName']);

    tryRequest.mockResolvedValue({ ok: true, value: { properties: whole } });
    note.querySelector('button')!.click();
    await settle();
    expect(names()).toEqual(Object.keys(whole));
    expect(host!.querySelector('[data-testid="row-details-error"]')).toBeNull();
  });
});

it('asks nothing for a whole row', async () => {
  await open([file({ partial: undefined, properties: whole })]);
  expect(names()).toEqual(Object.keys(whole));
  expect(tryRequest).not.toHaveBeenCalled();
});
