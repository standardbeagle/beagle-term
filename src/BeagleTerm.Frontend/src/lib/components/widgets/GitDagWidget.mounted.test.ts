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
import GitDagWidget from './GitDagWidget.svelte';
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
  mounted = mount(GitDagWidget as never, { target: host, props }) as Record<string, unknown>;
  return host;
}

const silent = async (..._args: unknown[]) => ({ ok: false as const, error: { message: 'aborted', code: 'aborted' } });

const H1 = 'a1'.repeat(20);
const H2 = 'b2'.repeat(20);
const H3 = 'c3'.repeat(20);

/** Field names exactly as Show-GitDag (GitFunctions.ps1) emits them, after ExtractWidgetProperties. */
function psDag(): Record<string, unknown> {
  return {
    RepoPath: '/repo',
    Nodes: [
      { Hash: H1, ShortHash: 'a1a1a1a', Subject: 'Merge branch feature', Author: 'Ann', AuthorDate: '2026-11-20T10:00:00.0000000Z', Parents: [H2, H3], Refs: ['HEAD -> main', 'tag: v1.0'], Column: 0 },
      { Hash: H2, ShortHash: 'b2b2b2b', Subject: 'Second', Author: 'Bob', AuthorDate: '2026-11-19T10:00:00.0000000Z', Parents: [H3], Refs: [], Column: 0 },
      { Hash: H3, ShortHash: 'c3c3c3c', Subject: 'First', Author: 'Ann', AuthorDate: '2026-11-18T10:00:00.0000000Z', Parents: [], Refs: ['origin/main'], Column: 1 }
    ],
    Edges: [{ From: H1, To: H2 }, { From: H1, To: H3 }, { From: H2, To: H3 }],
    MaxColumns: 2,
    __BeagleWidget: 'gitDag'
  };
}

/** `git:commitDetail` exactly as GitRpcHandler.CommitDetail answers, camelCased. */
const detailReply = {
  hash: H2, shortHash: 'b2b2b2b', author: 'Bob', authorEmail: 'bob@example.com',
  authorDate: '2020-01-02T10:00:00.0000000Z', subject: 'Second', body: 'Longer body',
  parents: [H3], refs: [], tags: [], branches: [],
  files: [{ path: 'src/x.ts', insertions: 3, deletions: 1, isBinary: false }, { path: 'img.png', insertions: 0, deletions: 0, isBinary: true }],
  totalInsertions: 3, totalDeletions: 1, filesChanged: 2
};

const rowButton = (el: HTMLElement, shortHash: string) =>
  [...el.querySelectorAll('.dag-row-btn')].find((b) => b.textContent?.includes(shortHash)) as HTMLButtonElement;

describe('GitDagWidget', () => {
  it('renders every node of the PowerShell object with refs, subject and author', async () => {
    const el = render({ data: psDag(), client: { call: vi.fn(silent) } });
    await waitFor(() => !!el.textContent?.includes('First'), 'the last node');
    expect(el.querySelector('.dag-count')?.textContent).toBe('3 commits');
    expect(el.querySelectorAll('.dag-row')).toHaveLength(3);
    expect(el.querySelectorAll('circle.dag-node')).toHaveLength(3);
    expect(el.querySelector('.dag-ref-tag')?.textContent).toBe('v1.0');
    // A merge commit gets the collapse control, with an accessible name.
    expect(el.querySelectorAll('.dag-collapse-btn')).toHaveLength(1);
    expect(el.querySelector('.dag-collapse-btn')?.getAttribute('aria-label')).toBe('Collapse merge');
  });

  it('clicking a commit loads git:commitDetail and shows its date and per-file changes', async () => {
    const call = vi.fn(async (method: string) => method === 'git:commitDetail'
      ? { ok: true as const, value: detailReply }
      : silent());
    const el = render({ data: psDag(), client: { call } });
    await waitFor(() => !!rowButton(el, 'b2b2b2b'), 'the row');
    rowButton(el, 'b2b2b2b').click();
    await waitFor(() => !!el.querySelector('.dag-detail-content'), 'the detail panel');

    expect(call).toHaveBeenCalledWith('git:commitDetail', { hash: H2 });
    expect(rowButton(el, 'b2b2b2b').getAttribute('aria-pressed')).toBe('true');
    expect(el.querySelector('.dag-detail-email')?.textContent).toContain('bob@example.com');
    // The reply carries authorDate; the widget used to read `date` and showed nothing.
    expect(el.querySelector('.dag-detail-date')?.textContent?.trim()).not.toBe('');
    expect(el.querySelector('.dag-detail-date')?.textContent).toMatch(/2020/);
    expect(el.querySelector('.dag-detail-stat')?.textContent).toBe('2 files, +3 -1');
    expect([...el.querySelectorAll('.dag-detail-file-state')].map((s) => s.textContent)).toEqual(['+3 -1', 'binary']);

    (el.querySelector('[aria-label="Close commit details"]') as HTMLButtonElement).click();
    await waitFor(() => !el.querySelector('.dag-detail-panel'), 'the panel to close');
  });

  it('a failed detail read says so instead of the "click a commit" placeholder', async () => {
    const call = vi.fn(async (method: string) => method === 'git:commitDetail'
      ? { ok: false as const, error: { message: 'Commit not found', code: 'backend' } }
      : silent());
    const el = render({ data: psDag(), client: { call } });
    await waitFor(() => !!rowButton(el, 'a1a1a1a'), 'the row');
    rowButton(el, 'a1a1a1a').click();
    await waitFor(() => !!el.querySelector('.dag-detail-error'), 'the error');
    expect(el.querySelector('.dag-detail-error')?.textContent).toContain('Commit not found');
    expect(el.textContent).not.toContain('Click a commit to view details');
  });

  it('a frozen panel does not fetch details', async () => {
    const call = vi.fn(silent);
    const el = render({ data: psDag(), client: { call }, connected: false });
    await waitFor(() => !!rowButton(el, 'a1a1a1a'), 'the row');
    rowButton(el, 'a1a1a1a').click();
    await waitFor(() => !!el.querySelector('.dag-detail-error'), 'the disconnected notice');
    expect(call).not.toHaveBeenCalled();
  });

  it('a node missing Refs/Parents (or a flattened string node) renders instead of throwing', async () => {
    const el = render({
      data: { Nodes: [{ Hash: H1, ShortHash: 'a1a1a1a', Subject: 'Lonely', Author: 'Ann', AuthorDate: '', Column: 0 }, '@{Hash=xyz}'], Edges: [] },
      client: { call: vi.fn(silent) }
    });
    await waitFor(() => !!el.textContent?.includes('Lonely'), 'the node');
    expect(el.querySelector('.dag-count')?.textContent).toBe('1 commits');
  });

  it('an empty graph renders a zero count', async () => {
    const el = render({ data: {}, client: { call: vi.fn(silent) } });
    await waitFor(() => !!el.querySelector('.dag-count'), 'the header');
    expect(el.querySelector('.dag-count')?.textContent).toBe('0 commits');
    expect(el.querySelectorAll('.dag-row')).toHaveLength(0);
  });
});
