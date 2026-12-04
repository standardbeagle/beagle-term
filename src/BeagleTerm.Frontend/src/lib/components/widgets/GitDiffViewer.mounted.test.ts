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
import GitDiffViewer from './GitDiffViewer.svelte';
import GitStatusWidget from './GitStatusWidget.svelte';
import type { DiffHunk } from './git-status';
import { HANG_MS } from '../../../test-setup/test-timeouts';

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

function render(component: unknown, props: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(component as never, { target: host, props }) as Record<string, unknown>;
  return host;
}

const hunk = (selected = true): DiffHunk => ({
  header: '@@ -1,2 +1,2 @@',
  lines: [' keep', '-old', '+new'],
  selected
});

function props(extra: Record<string, unknown> = {}) {
  return {
    selectedFile: { path: 'src/a.ts', zone: 'unstaged' },
    diffLoading: false,
    diffHunks: [hunk()],
    diffContent: '@@ -1,2 +1,2 @@\n keep\n-old\n+new',
    onToggleHunkSelection: vi.fn(),
    onStageHunk: vi.fn(),
    ...extra
  };
}

describe('GitDiffViewer', () => {
  it('renders each hunk line with its add/del/context class', async () => {
    const el = render(GitDiffViewer, props());
    await waitFor(() => !!el.querySelector('.hunk-lines'), 'the hunk');
    expect(el.querySelector('.diff-file-path')?.textContent).toBe('src/a.ts');
    expect(el.querySelector('.diff-zone-label')?.textContent).toBe('working tree');
    const kinds = [...el.querySelectorAll('.hunk-lines span')].map((s) =>
      ['diff-ctx', 'diff-del', 'diff-add'].find((c) => s.classList.contains(c)));
    expect(kinds).toEqual(['diff-ctx', 'diff-del', 'diff-add']);
  });

  it('Stage hunk and the checkbox call back with the hunk', async () => {
    const p = props();
    const el = render(GitDiffViewer, p);
    await waitFor(() => !!el.querySelector('.hunk-stage-btn'), 'the Stage hunk button');
    (el.querySelector('.hunk-stage-btn') as HTMLButtonElement).click();
    expect(p.onStageHunk).toHaveBeenCalledWith(expect.objectContaining({ header: '@@ -1,2 +1,2 @@' }));
    (el.querySelector('.hunk-checkbox input') as HTMLInputElement).click();
    expect(p.onToggleHunkSelection).toHaveBeenCalledWith(0);
  });

  it('a staged file offers no Stage hunk', async () => {
    const el = render(GitDiffViewer, props({ selectedFile: { path: 'src/a.ts', zone: 'staged' } }));
    await waitFor(() => !!el.querySelector('.hunk-lines'), 'the hunk');
    expect(el.querySelector('.hunk-stage-btn')).toBeNull();
    expect(el.querySelector('.diff-zone-label')?.textContent).toBe('staged');
  });

  it('loading, empty and untracked states', async () => {
    let el = render(GitDiffViewer, props({ diffLoading: true }));
    await waitFor(() => !!el.textContent?.includes('Loading diff'), 'the loading state');
    await unmount(mounted!); mounted = null; host?.remove();

    el = render(GitDiffViewer, props({ diffHunks: [], diffContent: '' }));
    await waitFor(() => !!el.textContent?.includes('No diff available'), 'the empty state');
    await unmount(mounted!); mounted = null; host?.remove();

    el = render(GitDiffViewer, props({ selectedFile: { path: 'new.txt', zone: 'untracked' } }));
    await tick();
    expect(el.querySelector('.diff-panel')).toBeNull();
  });
});

describe('GitDiffViewer inside GitStatusWidget (git:diff RPC reply, ordinal line types)', () => {
  it('selecting a file fetches its diff and Stage hunk sends a patch with the file header', async () => {
    const call = vi.fn(async (method: string) => {
      if (method === 'git:diff') {
        return {
          ok: true as const,
          value: {
            files: [{
              path: 'src/b.ts', oldPath: null,
              hunks: [{ header: '@@ -1 +1 @@', lines: [{ type: 2, content: 'old' }, { type: 1, content: 'new' }] }]
            }]
          }
        };
      }
      if (method === 'git:stageHunk') return { ok: true as const, value: { success: true } };
      return { ok: false as const, error: { message: 'aborted', code: 'aborted' } };
    });
    const el = render(GitStatusWidget, {
      data: { Branch: 'main', Staged: [], Unstaged: [{ Path: 'src/b.ts', State: 'Modified' }], Untracked: [] },
      client: { call, abortAll: () => {} }
    });
    await waitFor(() => !!el.querySelector('.file-name'), 'the file row');
    (el.querySelector('.file-name') as HTMLButtonElement).click();
    await waitFor(() => !!el.querySelector('.hunk-stage-btn'), 'the diff');
    expect(call).toHaveBeenCalledWith('git:diff', { path: 'src/b.ts', staged: false });
    expect([...el.querySelectorAll('.hunk-lines span')].map((s) => s.textContent)).toEqual(['-old', '+new']);

    (el.querySelector('.hunk-stage-btn') as HTMLButtonElement).click();
    await waitFor(() => call.mock.calls.some(([m]) => m === 'git:stageHunk'), 'git:stageHunk');
    expect(call).toHaveBeenCalledWith('git:stageHunk', {
      patch: '--- a/src/b.ts\n+++ b/src/b.ts\n@@ -1 +1 @@\n-old\n+new\n'
    });
  });
});
