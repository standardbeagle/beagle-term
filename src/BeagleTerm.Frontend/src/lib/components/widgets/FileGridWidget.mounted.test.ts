// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL widget; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

import { mount, unmount, tick } from 'svelte';
import Widget from './FileGridWidget.svelte';
import { HANG_MS } from '../../../test-setup/test-timeouts';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

function render(data: Record<string, unknown>): HTMLElement {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(Widget as never, { target: host, props: { data } }) as Record<string, unknown>;
  return host;
}

function text(el: HTMLElement = host!): string {
  return (el.textContent ?? '').replace(/\s+/g, ' ').trim();
}

/** Bounded poll: textContent is empty right after mount, and a missed render must fail, not hang. */
async function until(pred: () => boolean, what: string, ms = HANG_MS): Promise<void> {
  const deadline = Date.now() + ms;
  while (!pred()) {
    if (Date.now() > deadline) throw new Error(`timed out waiting for ${what}; rendered: "${host ? text(host) : ''}"`);
    await tick();
    await new Promise((r) => setTimeout(r, 5));
  }
}

const bodyRows = (el: HTMLElement) => Array.from(el.querySelectorAll('tbody tr')) as HTMLElement[];
const cells = (row: HTMLElement) => Array.from(row.querySelectorAll('td')).map((td) => text(td));
const headers = (el: HTMLElement) => Array.from(el.querySelectorAll('th')).map((th) => text(th));

// Field names of FileSystemFunctions.ps1's BeagleFileEntry rows.
function entry(name: string, extra: Record<string, unknown> = {}) {
  return {
    Name: name, FullPath: `/srv/${name}`, Size: 10, SizeHuman: '10 B', Modified: 'not-a-date',
    Extension: '.txt', IsDirectory: false, IsHidden: false, Permissions: '-rw-r--r--', ...extra
  };
}

describe('FileGridWidget', () => {
  it('a listing: path header, directory marker, hidden class', async () => {
    const el = render({
      Path: '/srv',
      Items: [entry('docs', { IsDirectory: true, Extension: null, SizeHuman: '-' }), entry('.env', { IsHidden: true })]
    });
    await until(() => bodyRows(el).length === 2, 'the rows');
    expect(el.querySelector('.path-text')?.textContent).toBe('/srv');
    expect(headers(el)).toEqual(['Name', 'Size', 'Modified', 'Ext', 'Perms']);
    expect(cells(bodyRows(el)[0])).toEqual(['/docs', '-', 'not-a-date', '', '-rw-r--r--']);
    expect(bodyRows(el)[1].querySelector('td.hidden-entry')).not.toBeNull();
    expect(text(el)).toContain('2 items');
  });

  it('search results add the line and match columns', async () => {
    const el = render({ Items: [entry('a.ts', { MatchLineNumber: 12, MatchLine: 'const x = 1;' })] });
    await until(() => bodyRows(el).length === 1, 'the row');
    expect(headers(el)).toEqual(['Name', 'Size', 'Modified', 'Ext', 'Line', 'Match']);
    expect(cells(bodyRows(el)[0]).slice(4)).toEqual(['12', 'const x = 1;']);
  });

  it('disk usage counts entries', async () => {
    const el = render({ Items: [entry('src', { IsDirectory: true, FileCount: 40, DirectoryCount: 3 })] });
    await until(() => bodyRows(el).length === 1, 'the row');
    expect(headers(el)).toEqual(['Name', 'Size', 'Files', 'Dirs']);
    expect(text(el)).toContain('1 entries');
  });

  it('sorting by name restarts on page 1 of a 120-entry listing', async () => {
    const items = Array.from({ length: 120 }, (_, i) => entry(`f${String(i).padStart(3, '0')}`));
    const el = render({ Items: items });
    await until(() => bodyRows(el).length === 50, 'the first page');
    expect(text(el)).toContain('Page 1 of 3');
    (el.querySelector('button[aria-label="Last page"]') as HTMLButtonElement).click();
    await until(() => bodyRows(el).length === 20, 'the last page');
    const nameHeader = Array.from(el.querySelectorAll('th')).find((th) => th.textContent?.startsWith('Name'))!;
    nameHeader.click(); nameHeader.click();
    await until(() => cells(bodyRows(el)[0])[0] === 'f119', 'descending order on page 1');
    expect(text(el)).toContain('Page 1 of 3');
  });

  it('error and empty payloads draw no table', async () => {
    let el = render({ Error: 'Path not found' });
    await until(() => text(el).includes('Path not found'), 'the error');
    expect(el.querySelector('table')).toBeNull();
    await unmount(mounted!); mounted = null; host!.remove();

    el = render({});
    await until(() => text(el).includes('0 items'), 'the count');
    expect(el.querySelector('table')).toBeNull();
  });
});
