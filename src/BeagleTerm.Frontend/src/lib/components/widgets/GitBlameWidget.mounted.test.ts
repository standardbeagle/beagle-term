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
import GitBlameWidget from './GitBlameWidget.svelte';
import { HANG_MS } from '../../../test-setup/test-timeouts';

if (typeof globalThis.ResizeObserver === 'undefined') {
  globalThis.ResizeObserver = class { observe() {} unobserve() {} disconnect() {} } as unknown as typeof ResizeObserver;
}

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

/** Bounded poll: a render that never comes fails the test with what it was waiting for. */
async function waitFor(cond: () => boolean, what: string, ms = HANG_MS) {
  const end = Date.now() + ms;
  while (!cond()) {
    if (Date.now() > end) throw new Error(`timed out waiting for ${what}`);
    await tick();
    await new Promise((r) => setTimeout(r, 5));
  }
}

function render(props: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(GitBlameWidget as never, { target: host, props }) as Record<string, unknown>;
  return host;
}

const silent = async (..._args: unknown[]) => ({ ok: false as const, error: { message: 'aborted', code: 'aborted' } });

const HA = 'a'.repeat(40);
const HB = 'b'.repeat(40);
const ZERO = '0'.repeat(40);

function line(n: number, hash: string, author: string, content: string, date = '2020-03-01T00:00:00.0000000Z') {
  return {
    Hash: hash, ShortHash: hash.slice(0, 8), Author: author, AuthorEmail: `${author.toLowerCase()}@example.com`,
    AuthorDate: date, LineNumber: n, Content: content, OriginalPath: 'src/x.ts', OriginalLineNumber: n, IsRepeated: false
  };
}

/** Field names exactly as Get-GitBlame (GitFunctions.ps1) emits them, after ExtractWidgetProperties. */
function psBlame(): Record<string, unknown> {
  return {
    RepoPath: '/repo',
    Path: 'src/x.ts',
    Lines: [
      line(1, HA, 'Ann', 'import x;'),
      line(2, HA, 'Ann', 'const a = 1;'),
      line(3, HB, 'Bob', 'const b = 2;', '2021-03-01T00:00:00.0000000Z'),
      line(4, ZERO, 'Not Committed Yet', 'const c = 3;', '2026-11-25T00:00:00.0000000Z')
    ],
    Authors: { Ann: 2, Bob: 1, 'Not Committed Yet': 1 }
  };
}

const gutter = (el: HTMLElement, n: number) =>
  el.querySelector(`.blame-gutter[aria-label^="Line ${n}:"]`) as HTMLButtonElement;

describe('GitBlameWidget', () => {
  it('renders the PowerShell object: path, counts, one annotation per commit block', async () => {
    const el = render({ data: psBlame(), client: { call: vi.fn(silent) } });
    await waitFor(() => !!el.textContent?.includes('const c = 3;'), 'the last line');
    expect(el.querySelector('.blame-path')?.textContent).toBe('src/x.ts');
    expect(el.querySelector('.blame-stats')?.textContent?.replace(/\s+/g, ' ').trim()).toBe('4 lines, 3 authors');
    expect(el.querySelectorAll('.blame-line')).toHaveLength(4);
    // Lines 1-2 are one block: only the first carries the author.
    expect([...el.querySelectorAll('.blame-author')].map((a) => a.textContent?.trim())).toEqual(['Ann', 'Bob', 'Not Committed Yet']);
    expect(gutter(el, 2).getAttribute('aria-label')).toBe(`Line 2: commit ${HA.slice(0, 8)} by Ann`);
  });

  it('clicking a block loads git:commitDetail and shows its date and file changes', async () => {
    const call = vi.fn(async (method: string) => method === 'git:commitDetail'
      ? {
          ok: true as const,
          value: {
            hash: HB, shortHash: 'bbbbbbb', author: 'Bob', authorEmail: 'bob@example.com',
            authorDate: '2021-03-01T00:00:00.0000000Z', subject: 'Add b', body: null,
            parents: [], refs: [], tags: [], branches: [],
            files: [{ path: 'src/x.ts', insertions: 1, deletions: 0, isBinary: false }],
            totalInsertions: 1, totalDeletions: 0, filesChanged: 1
          }
        }
      : silent());
    const el = render({ data: psBlame(), client: { call } });
    await waitFor(() => !!gutter(el, 3), 'line 3');
    gutter(el, 3).click();
    await waitFor(() => !!el.querySelector('.blame-detail-content'), 'the detail panel');
    expect(call).toHaveBeenCalledWith('git:commitDetail', { hash: HB });
    expect(el.querySelector('.blame-detail-subject')?.textContent).toBe('Add b');
    expect(el.querySelector('.blame-detail-date')?.textContent).toMatch(/2021/);
    expect(el.querySelector('.blame-detail-stat')?.textContent).toBe('1 file, +1 -0');
    expect(el.querySelector('.blame-detail-file-state')?.textContent).toBe('+1 -0');
  });

  it('an uncommitted line says so without asking for a commit that does not exist', async () => {
    const call = vi.fn(silent);
    const el = render({ data: psBlame(), client: { call } });
    await waitFor(() => !!gutter(el, 4), 'line 4');
    gutter(el, 4).click();
    await waitFor(() => !!el.querySelector('.blame-detail-error'), 'the notice');
    expect(el.querySelector('.blame-detail-error')?.textContent).toContain('Not committed yet');
    expect(call).not.toHaveBeenCalled();
  });

  it('a failed detail read is reported, not replaced by the placeholder', async () => {
    const call = vi.fn(async () => ({ ok: false as const, error: { message: 'git:commitDetail: no reply', code: 'timeout' } }));
    const el = render({ data: psBlame(), client: { call } });
    await waitFor(() => !!gutter(el, 1), 'line 1');
    gutter(el, 1).click();
    await waitFor(() => !!el.querySelector('.blame-detail-error'), 'the error');
    expect(el.querySelector('.blame-detail-error')?.textContent).toContain('no reply');
  });

  it('a line without an author renders instead of throwing; an empty payload shows zero lines', async () => {
    let el = render({ data: { Path: 'a', Lines: [{ Hash: HA, LineNumber: 1, Content: 'only' }] }, client: { call: vi.fn(silent) } });
    await waitFor(() => !!el.textContent?.includes('only'), 'the line');
    await unmount(mounted!); mounted = null; host?.remove();

    el = render({ data: {}, client: { call: vi.fn(silent) } });
    await waitFor(() => !!el.querySelector('.blame-stats'), 'the header');
    expect(el.querySelector('.blame-stats')?.textContent?.replace(/\s+/g, ' ').trim()).toBe('0 lines, 0 authors');
  });
});
