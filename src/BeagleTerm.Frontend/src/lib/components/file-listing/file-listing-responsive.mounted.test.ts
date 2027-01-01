// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL listing; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

vi.mock('$lib/stores/rpc', () => ({ tryRequest: vi.fn(async () => ({ ok: false, error: { message: 'no backend in this test' } })) }));
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
vi.mock('$lib/stores/keybindings.svelte', () => ({ keybindingsStore: { matchTreeAction: () => null } }));
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: { desktops: [], activeDesktopId: 'd1', activeForegroundProcess: null, captureExecutionTarget: () => null }
}));
vi.mock('$lib/stores/transfer.svelte', () => ({
  transferStore: { get: () => undefined, run: vi.fn() },
  formatBytes: () => '',
  calculateSpeed: () => 0,
  formatSpeed: () => ''
}));
vi.mock('$lib/stores/overlay-manager.svelte', () => ({ getOverlayManager: () => ({}) }));
vi.mock('$lib/stores/session-manager.svelte', () => ({ sessionManagerStore: { getCwd: () => undefined, getSessionManager: () => undefined } }));

import { mount, unmount, tick } from 'svelte';
import ObjectTable from '../ObjectTable.svelte';

/**
 * A ResizeObserver this test drives: happy-dom has no layout, so the listing's width is whatever
 * the test says it is. Without layout one `ch` falls back to 8px, so 8px per ch below.
 */
const observers: FakeObserver[] = [];
class FakeObserver {
  targets: Element[] = [];
  constructor(private cb: ResizeObserverCallback) { observers.push(this); }
  observe(el: Element) { this.targets.push(el); }
  unobserve() {}
  disconnect() { this.targets = []; }
  fire(width: number) {
    for (const t of this.targets) this.cb([{ target: t, contentRect: { width } } as unknown as ResizeObserverEntry], this as unknown as ResizeObserver);
  }
}

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;
const realRO = globalThis.ResizeObserver;

async function settle() {
  for (let i = 0; i < 4; i++) { await tick(); await Promise.resolve(); }
}

beforeEach(() => { (globalThis as { ResizeObserver: unknown }).ResizeObserver = FakeObserver; });
afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
  observers.length = 0;
  (globalThis as { ResizeObserver: unknown }).ResizeObserver = realRO;
});

const action = (actionType: string, label: string) => ({ actionType, label, icon: '', title: label });

function entry(name: string, isDir: boolean, i: number) {
  return {
    id: `f-${i}`, typeName: isDir ? 'System.IO.DirectoryInfo' : 'System.IO.FileInfo', displayName: name,
    kind: isDir ? 'directoryInfo' : 'fileInfo', path: `/home/me/${name}`,
    properties: {
      Name: name, Length: isDir ? undefined : 1900 + i, LastWriteTime: '2026-11-25T10:52:00',
      UnixMode: isDir ? 'drwxrwxrwx' : '-rw-r--r--', Owner: 'beagle', Group: 'beagle'
    },
    actions: isDir ? [] : [action('view', 'View'), action('edit', 'Edit'), action('copy', 'Copy path'), action('download', 'Download')]
  };
}

const LISTING = [
  entry('backups-from-the-old-laptop', true, 1),
  entry('Desktop', true, 2),
  entry('web-push-notification-notes.md', false, 3),
  entry('.gnupg', true, 4)
];

async function mountAt(widthPx: number): Promise<HTMLElement> {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ObjectTable as never, { target: host, props: { objects: LISTING, sessionManagerId: 'sm-1' } }) as Record<string, unknown>;
  await settle();
  for (const o of observers) o.fire(widthPx);
  await settle();
  return host;
}

const columns = (el: HTMLElement) => el.querySelector('.fl-long')?.getAttribute('data-columns');
const headers = (el: HTMLElement) => [...el.querySelectorAll('.row.header .cell')].map((c) => c.textContent?.trim()).filter(Boolean);

describe('the long listing fits its container, not the window', { timeout: 20_000 }, () => {
  it('owner and group are two words, and their column and the mode\'s have a character to spare', async () => {
    const el = await mountAt(1400);
    expect(el.querySelector('[data-tree-row="f-1"] .col-owner')?.textContent).toBe('beagle beagle');
    const grid = el.querySelector('.fl-long') as HTMLElement;
    expect(grid.style.getPropertyValue('--w-perms')).toBe(`${'drwxrwxrwx'.length + 1 + 2}ch`);
    expect(grid.style.getPropertyValue('--w-owner')).toBe(`${'beagle beagle'.length + 1 + 2}ch`);
  });

  it('a wide tile keeps today\'s full layout', async () => {
    const el = await mountAt(1400);
    expect(columns(el)).toBe('name actions size date mode owner');
    expect(headers(el)).toEqual(['Name', 'Size', 'Modified', 'mode', 'owner']);
    expect(el.querySelector('[data-tree-row="f-3"] button[title="View"]')).not.toBeNull();
  });

  it('owner and group are two words', async () => {
    const el = await mountAt(1400);
    expect(el.querySelector('[data-tree-row="f-3"] .col-owner')?.textContent).toBe('beagle beagle');
  });

  it('a ~620px tile folds the actions into ⋯ and drops owner, and the name keeps its room', async () => {
    const el = await mountAt(620);
    expect(columns(el)).toBe('name menu size date mode');
    expect(headers(el)).toEqual(['Name', 'Size', 'Modified', 'mode']);
    const row = el.querySelector('[data-tree-row="f-3"]')!;
    expect(row.querySelector('button[title="View"]')).toBeNull();
    expect(row.querySelector('.more-btn')).not.toBeNull();
    const grid = el.querySelector<HTMLElement>('.fl-long')!;
    expect(grid.style.getPropertyValue('--w-name-min')).toBe('20ch');
    expect(grid.style.getPropertyValue('--w-owner')).toBe('0ch');
  });

  it('a dock card keeps size and a short date, and no mode', async () => {
    const el = await mountAt(380);
    expect(columns(el)).toBe('name menu size date-short');
    expect(headers(el)).toEqual(['Name', 'Size', 'Date']);
    expect(el.querySelector('[data-tree-row="f-1"] .col-perms')).toBeNull();
    expect(el.querySelector('[data-tree-row="f-1"] .col-date')?.textContent?.trim()).toMatch(/^(\d+[mhd]|now|[A-Z][a-z]{2} \d{1,2}|\d{4})$/);
    // The whole name is still in the row; only CSS ellipsis can cut it, and its floor is 20ch.
    expect(el.querySelector('[data-tree-row="f-1"] .fname')?.textContent).toBe('backups-from-the-old-laptop/');
  });

  it('a column is never narrower than its heading, so the whole sort button can be reached', async () => {
    for (const width of [1400, 380]) {
      const el = await mountAt(width);
      const grid = el.querySelector<HTMLElement>('.fl-long')!;
      for (const [column, track] of [['.col-size', '--w-size'], ['.col-date', '--w-date']]) {
        const button = el.querySelector(`.row.header ${column} .fl-sort`)!;
        const word = button.firstChild!.textContent!.length;
        // The word, 1ch for the arrow and the column's 2ch of padding.
        expect(parseInt(grid.style.getPropertyValue(track)), `${column} at ${width}px`).toBeGreaterThanOrEqual(word + 3);
      }
      await unmount(mounted!);
      mounted = null;
      host!.remove();
      observers.length = 0;
    }
  });

  it('too narrow for size or modified: they leave the header and sorting moves to the toolbar menu', async () => {
    const el = await mountAt(230);
    expect(columns(el)).toBe('name menu');
    expect(headers(el)).toEqual(['Name']);
    const select = el.querySelector<HTMLSelectElement>('select[aria-label="Sort files"]');
    expect(select).not.toBeNull();
    select!.value = 'size';
    select!.dispatchEvent(new Event('change', { bubbles: true }));
    await settle();
    // Biggest first: the file with a size leads, the folders (no size) follow.
    expect(el.querySelectorAll('[data-tree-row]')[0].getAttribute('data-tree-row')).toBe('f-3');
  });

  it('widening again brings the columns back', async () => {
    const el = await mountAt(230);
    expect(el.querySelector('select[aria-label="Sort files"]')).not.toBeNull();
    for (const o of observers) o.fire(1400);
    await settle();
    expect(columns(el)).toBe('name actions size date mode owner');
    expect(el.querySelector('select[aria-label="Sort files"]')).toBeNull();
  });
});
