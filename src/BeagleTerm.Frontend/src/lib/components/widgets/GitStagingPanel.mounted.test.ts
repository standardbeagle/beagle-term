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
import GitStagingPanel from './GitStagingPanel.svelte';
import { extractFileLists } from './git-status';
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

function render(props: Record<string, unknown>): HTMLElement {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(GitStagingPanel as never, { target: host, props }) as Record<string, unknown>;
  return host;
}

function handlers() {
  return {
    onSelectFile: vi.fn(),
    onStageFile: vi.fn(),
    onUnstageFile: vi.fn(),
    onStageAll: vi.fn(),
    onUnstageAll: vi.fn()
  };
}

/** The lists exactly as GitStatusWidget derives them from a Get-GitStatus object. */
function psLists() {
  return extractFileLists({
    Staged: [{ Path: 'src/a.ts', State: 'Added', OldPath: null }],
    Unstaged: [{ Path: 'src/b.ts', State: 'Modified', OldPath: null }, { Path: 'src/c.ts', State: 'Deleted', OldPath: null }],
    Untracked: [{ Path: 'notes.txt', State: 'Untracked' }]
  });
}

function props(extra: Record<string, unknown> = {}) {
  const files = psLists();
  return {
    stagedFiles: files.staged,
    unstagedFiles: files.unstaged,
    untrackedFiles: files.untracked,
    stagedCount: files.staged.length,
    unstagedCount: files.unstaged.length,
    untrackedCount: files.untracked.length,
    selectedFile: null,
    ...handlers(),
    ...extra
  };
}

describe('GitStagingPanel', () => {
  it('renders each zone with names, states and counts from the PowerShell object', async () => {
    const el = render(props());
    await waitFor(() => !!el.textContent?.includes('notes.txt'), 'the untracked file');

    expect([...el.querySelectorAll('.zone-badge')].map((b) => b.textContent)).toEqual(['1', '2', '1']);
    expect(el.textContent).toContain('src/a.ts');
    expect(el.textContent).toContain('src/c.ts');
    // The column holds one character: git's letter, with the word on hover.
    expect([...el.querySelectorAll<HTMLElement>('.file-state')].map((s) => [s.textContent, s.title]))
      .toEqual([['A', 'Added'], ['M', 'Modified'], ['D', 'Deleted'], ['?', '']]);
  });

  it('per-file and bulk actions call back with the file path', async () => {
    const p = props();
    const el = render(p);
    await waitFor(() => !!el.querySelector('[aria-label="Stage src/b.ts"]'), 'the stage button');

    (el.querySelector('[aria-label="Stage src/b.ts"]') as HTMLButtonElement).click();
    (el.querySelector('[aria-label="Unstage src/a.ts"]') as HTMLButtonElement).click();
    (el.querySelector('[aria-label="Stage notes.txt"]') as HTMLButtonElement).click();
    (el.querySelector('[title="Stage all changes"]') as HTMLButtonElement).click();
    (el.querySelector('[title="Unstage all"]') as HTMLButtonElement).click();
    (el.querySelector('.file-name') as HTMLButtonElement).click();

    expect(p.onStageFile.mock.calls).toEqual([['src/b.ts'], ['notes.txt']]);
    expect(p.onUnstageFile).toHaveBeenCalledWith('src/a.ts');
    expect(p.onStageAll).toHaveBeenCalledOnce();
    expect(p.onUnstageAll).toHaveBeenCalledOnce();
    expect(p.onSelectFile).toHaveBeenCalledWith('src/a.ts', 'staged');
  });

  it('collapsing a zone hides its rows and reports aria-expanded', async () => {
    const el = render(props());
    await waitFor(() => !!el.textContent?.includes('src/b.ts'), 'the unstaged file');
    const header = [...el.querySelectorAll('.zone-header')].find((h) => h.textContent?.includes('Unstaged')) as HTMLButtonElement;
    expect(header.getAttribute('aria-expanded')).toBe('true');
    header.click();
    await waitFor(() => !el.textContent?.includes('src/b.ts'), 'the zone to collapse');
    expect(header.getAttribute('aria-expanded')).toBe('false');
  });

  it('disabled (a frozen panel) blocks staging but not selecting', async () => {
    const p = props({ disabled: true });
    const el = render(p);
    await waitFor(() => !!el.querySelector('[aria-label="Stage src/b.ts"]'), 'the stage button');
    for (const b of el.querySelectorAll('.file-action, .zone-action')) {
      expect((b as HTMLButtonElement).disabled).toBe(true);
    }
    (el.querySelector('.file-name') as HTMLButtonElement).click();
    expect(p.onSelectFile).toHaveBeenCalled();
  });

  it('an empty repository shows zero counts, no rows and no bulk actions', async () => {
    const el = render({
      ...props(),
      stagedFiles: [], unstagedFiles: [], untrackedFiles: [],
      stagedCount: 0, unstagedCount: 0, untrackedCount: 0
    });
    await waitFor(() => el.querySelectorAll('.zone-badge').length === 3, 'the zone badges');
    expect([...el.querySelectorAll('.zone-badge')].map((b) => b.textContent)).toEqual(['0', '0', '0']);
    expect(el.querySelectorAll('.file-row')).toHaveLength(0);
    expect(el.querySelectorAll('.zone-action')).toHaveLength(0);
  });
});
