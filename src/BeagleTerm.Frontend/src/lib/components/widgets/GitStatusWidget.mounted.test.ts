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
import GitStatusWidget from './GitStatusWidget.svelte';
import { HANG_MS } from '../../../test-setup/test-timeouts';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

async function settle() {
  for (let i = 0; i < 5; i++) { await tick(); await Promise.resolve(); }
}

describe('GitStatusWidget commit', () => {
  it('a commit that fails (or times out) gives the form back instead of sitting on "..."', async () => {
    // Every other read the widget makes is answered as aborted (silent); the commit fails.
    const call = vi.fn(async (method: string) => method === 'git:commit'
      ? { ok: false as const, error: { message: 'git:commit: no reply', code: 'timeout' } }
      : { ok: false as const, error: { message: 'aborted', code: 'aborted' } });
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(GitStatusWidget as never, {
      target: host,
      props: {
        data: { Branch: 'main', Staged: [{ Path: 'a.txt', Status: 'Modified' }], Unstaged: [], Untracked: [] },
        client: { call, abortAll: () => {} }
      }
    }) as Record<string, unknown>;
    await settle();

    const input = host.querySelector('.commit-input') as HTMLTextAreaElement;
    expect(input, 'the commit form did not render').toBeTruthy();
    input.value = 'message';
    input.dispatchEvent(new Event('input', { bubbles: true }));
    await settle();
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    await settle();

    expect(call).toHaveBeenCalledWith('git:commit', { message: 'message', amend: false });
    const button = host.querySelector('.commit-btn') as HTMLButtonElement;
    expect(button.textContent?.trim()).toBe('Commit');
    expect(input.disabled).toBe(false);
  });

  it('a fetch that finishes while a commit is in flight does not re-enable Commit', async () => {
    let finishCommit!: (v: unknown) => void;
    const commitPending = new Promise((r) => { finishCommit = r; });
    const call = vi.fn(async (method: string) => {
      if (method === 'git:commit') return commitPending;
      if (method === 'git:fetch') return { ok: true as const, value: { success: true } };
      return { ok: false as const, error: { message: 'aborted', code: 'aborted' } };
    });
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(GitStatusWidget as never, {
      target: host,
      props: {
        data: { Branch: 'main', Staged: [{ Path: 'a.txt', Status: 'Modified' }], Unstaged: [], Untracked: [] },
        client: { call, abortAll: () => {} }
      }
    }) as Record<string, unknown>;
    await settle();

    const input = host.querySelector('.commit-input') as HTMLTextAreaElement;
    input.value = 'message';
    input.dispatchEvent(new Event('input', { bubbles: true }));
    await settle();
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    await settle();
    const button = host.querySelector('.commit-btn') as HTMLButtonElement;
    expect(button.textContent?.trim()).toBe('...');

    // Fetch completes (and refreshes status) while the commit is still outstanding.
    const fetchBtn = [...host.querySelectorAll('.action-btn')].find((b) => b.textContent?.includes('Fetch')) as HTMLButtonElement;
    fetchBtn.click();
    await settle();
    expect(call).toHaveBeenCalledWith('git:fetch', { prune: true }, { signal: expect.any(AbortSignal) });
    expect(call.mock.calls.some(([m]) => m === 'git:statusRefresh')).toBe(true);
    expect(fetchBtn.disabled).toBe(false);
    expect(button.textContent?.trim()).toBe('...');
    expect(button.disabled).toBe(true);
    expect(input.disabled).toBe(true);

    // The commit itself settling is what gives the form back.
    finishCommit({ ok: false as const, error: { message: 'git:commit: no reply', code: 'timeout' } });
    await settle();
    expect(button.textContent?.trim()).toBe('Commit');
    expect(input.disabled).toBe(false);
  });
});

describe('GitStatusWidget fetch, pull and push', () => {
  type Answer = { ok: true; value: { success: boolean } } | { ok: false; error: { message: string; code: string } };
  const fine: Answer = { ok: true, value: { success: true } };

  /** A client whose transfers wait for `answer`, and end as aborted when their own signal says so. */
  function waiting() {
    const open: Array<{ method: string; answer: (a: Answer) => void }> = [];
    const call = vi.fn((method: string, _params?: unknown, options?: { signal?: AbortSignal }) => {
      if (!['git:fetch', 'git:pull', 'git:push'].includes(method)) return silent();
      return new Promise<Answer>((answer) => {
        open.push({ method, answer });
        options?.signal?.addEventListener('abort', () => answer({ ok: false, error: { message: 'aborted', code: 'aborted' } }));
      });
    });
    const asked = () => call.mock.calls.map(([m]) => m).filter((m) => m !== 'git:statusRefresh' && m !== 'git:mergeState');
    return { client: { call, abortAll: () => {} }, open, asked };
  }
  const button = (text: string) => [...host!.querySelectorAll('.action-btn')].find((b) => b.textContent?.includes(text)) as HTMLButtonElement | undefined;
  const toast = () => host!.querySelector('.feedback-toast')?.textContent ?? '';

  it('a pull fetches first, and only that part can be cancelled', async () => {
    const { client, open, asked } = waiting();
    mountStatus({ data: psStatus(), client });
    await settle();
    button('Pull')!.click();
    await settle();
    expect(button('Pull')!.textContent).toMatch(/\ds$/m);
    expect(['Fetch', 'Pull', 'Push'].map((b) => button(b)!.disabled)).toEqual([true, true, true]);
    expect(asked()).toEqual(['git:fetch']);
    expect(button('Cancel')).toBeTruthy();

    open[0].answer(fine);
    await waitFor(() => asked().length === 2, 'the pull');
    await settle();
    expect(asked()).toEqual(['git:fetch', 'git:pull']);
    expect(button('Cancel')).toBeUndefined();

    open[1].answer(fine);
    await waitFor(() => toast().includes('Pulled successfully'), 'the end');
    expect(button('Pull')!.disabled).toBe(false);
  });

  it('a cancelled pull merges nothing', async () => {
    const { client, asked } = waiting();
    mountStatus({ data: psStatus(), client });
    await settle();
    button('Pull')!.click();
    await settle();
    button('Cancel')!.click();
    await waitFor(() => toast().includes('Pull cancelled'), 'the end');
    expect(asked()).toEqual(['git:fetch']);
    expect(button('Cancel')).toBeUndefined();
  });

  it('a cancelled push says that the remote may have it', async () => {
    const { client } = waiting();
    mountStatus({ data: psStatus(), client });
    await settle();
    button('Push')!.click();
    await settle();
    button('Cancel')!.click();
    await waitFor(() => toast().includes('The remote may already have it'), 'the end');
  });

  it('a fetch goes on while the panel is not on screen, and can be cancelled afterwards', async () => {
    const { client, asked } = waiting();
    mountStatus({ data: psStatus(), client });
    await settle();
    button('Fetch')!.click();
    await settle();
    await unmount(mounted!);
    host!.remove();

    mountStatus({ data: psStatus(), client });
    await settle();
    expect(button('Fetch')!.disabled).toBe(true);
    button('Cancel')!.click();
    await waitFor(() => toast().includes('Fetch cancelled'), 'the end');
    expect(asked()).toEqual(['git:fetch']);
  });

  it('a push waits for the commit that is on its way', async () => {
    const call = vi.fn((method: string) => method === 'git:commit' ? new Promise(() => {}) : silent());
    mountStatus({ data: psStatus(), client: { call, abortAll: () => {} } });
    await settle();
    const input = host!.querySelector('.commit-input') as HTMLTextAreaElement;
    input.value = 'message';
    input.dispatchEvent(new Event('input', { bubbles: true }));
    await settle();
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    await settle();
    expect(button('Push')!.disabled).toBe(true);
  });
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

const silent = async (..._args: unknown[]) => ({ ok: false as const, error: { message: 'aborted', code: 'aborted' } });

/** Field names exactly as Get-GitStatus (GitFunctions.ps1) emits them. */
function psStatus(): Record<string, unknown> {
  return {
    RepoPath: '/repo',
    Branch: 'feature/x',
    TrackingBranch: 'origin/feature/x',
    Ahead: 2,
    Behind: 0,
    Staged: [{ Path: 'src/a.ts', State: 'Modified', OldPath: null }],
    Unstaged: [{ Path: 'src/b.ts', State: 'Deleted', OldPath: null }],
    Untracked: [{ Path: 'notes.txt', State: 'Untracked' }],
    HasConflicts: false,
    StagedCount: 1,
    UnstagedCount: 1,
    UntrackedCount: 1
  };
}

function mountStatus(props: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(GitStatusWidget as never, { target: host, props }) as Record<string, unknown>;
  return host;
}

describe('GitStatusWidget rendering', () => {
  it('renders the PowerShell object (PascalCase Path/State) with file names, and Stage sends the path', async () => {
    const call = vi.fn(silent);
    const el = mountStatus({ data: psStatus(), client: { call, abortAll: () => {} } });
    await waitFor(() => !!el.textContent?.includes('src/b.ts'), 'the unstaged file name');

    expect(el.querySelector('.branch-name')?.textContent).toBe('feature/x');
    expect(el.textContent).toContain('src/a.ts');
    expect(el.textContent).toContain('notes.txt');
    expect(el.querySelector('.file-state[title="Deleted"]')?.textContent).toBe('D');

    (el.querySelector('[aria-label="Stage src/b.ts"]') as HTMLButtonElement).click();
    await waitFor(() => call.mock.calls.some(([m]) => m === 'git:stage'), 'git:stage');
    expect(call).toHaveBeenCalledWith('git:stage', { paths: ['src/b.ts'] });
  });

  it('renders the normalised RPC refresh shape the same way', async () => {
    const el = mountStatus({
      data: { Branch: 'main', Staged: [], Unstaged: [{ path: 'x.ts', state: 'Modified' }], Untracked: [] },
      client: { call: vi.fn(silent), abortAll: () => {} }
    });
    await waitFor(() => !!el.textContent?.includes('x.ts'), 'the file name');
    expect(el.querySelector('[aria-label="Stage x.ts"]')).toBeTruthy();
  });

  it('a clean repository shows the clean badge and no file rows', async () => {
    const el = mountStatus({
      data: { Branch: 'main', Ahead: 0, Behind: 0, Staged: [], Unstaged: [], Untracked: [] },
      client: { call: vi.fn(silent), abortAll: () => {} }
    });
    await waitFor(() => !!el.querySelector('.sync-badge.clean'), 'the clean badge');
    expect(el.querySelectorAll('.file-row')).toHaveLength(0);
  });

  it('a stage that succeeds re-reads status and hands the normalised reply to the panel', async () => {
    const call = vi.fn(async (method: string) => {
      if (method === 'git:stage') return { ok: true as const, value: { success: true } };
      if (method === 'git:statusRefresh') {
        return { ok: true as const, value: { branch: 'feature/x', staged: [{ path: 'src/b.ts', state: 2 }], unstaged: [], untracked: [] } };
      }
      return silent();
    });
    const onData = vi.fn();
    const el = mountStatus({ data: psStatus(), client: { call, abortAll: () => {} }, onData });
    await waitFor(() => !!el.querySelector('[aria-label="Stage src/b.ts"]'), 'the stage button');
    (el.querySelector('[aria-label="Stage src/b.ts"]') as HTMLButtonElement).click();
    await waitFor(() => onData.mock.calls.length > 0, 'onData');
    expect(onData.mock.calls[0][0]).toMatchObject({ Branch: 'feature/x', Staged: [{ path: 'src/b.ts', state: 'Deleted' }] });
  });

  /** The panel over a repository whose one change, in src/b.ts, is staged whole or by its first part. */
  function mountRepo(after: { unstaged: object[]; hunks: string[] }) {
    let changed = false;
    const hunk = (line: string) => ({ header: '@@ -1 +1 @@', lines: [{ type: 1, content: line }] });
    const call = vi.fn(async (method: string) => {
      switch (method) {
        case 'git:diff':
          return { ok: true as const, value: { files: [{ path: 'src/b.ts', hunks: (changed ? after.hunks : ['first', 'second']).map(hunk) }] } };
        case 'git:stage': case 'git:stageHunk':
          changed = true;
          return { ok: true as const, value: { success: true } };
        case 'git:statusRefresh':
          return { ok: true as const, value: { branch: 'feature/x', staged: [{ path: 'src/b.ts', state: 1 }], unstaged: after.unstaged, untracked: [] } };
        default: return silent();
      }
    });
    return mountStatus({ data: psStatus(), client: { call, abortAll: () => {} }, onData: vi.fn() });
  }
  const open = async (el: HTMLElement) => {
    await waitFor(() => !!el.querySelector('.unstaged-zone .file-name'), 'the unstaged file');
    (el.querySelector('.unstaged-zone .file-name') as HTMLButtonElement).click();
    await waitFor(() => !!el.textContent?.includes('second'), 'the diff');
  };

  it('a file that leaves its zone takes its diff along', async () => {
    const el = mountRepo({ unstaged: [], hunks: [] });
    await open(el);
    (el.querySelector('[aria-label="Stage src/b.ts"]') as HTMLButtonElement).click();
    await waitFor(() => !el.textContent?.includes('second'), 'the diff of a staged file to go');
    expect([...el.querySelectorAll('button')].some((b) => b.textContent?.includes('Stage hunk'))).toBe(false);
  });

  it('a staged hunk leaves the diff, and the others stay', async () => {
    const el = mountRepo({ unstaged: [{ path: 'src/b.ts', state: 1 }], hunks: ['second'] });
    await open(el);
    const stage = [...el.querySelectorAll('button')].find((b) => b.textContent?.includes('Stage hunk')) as HTMLButtonElement;
    stage.click();
    await waitFor(() => !el.textContent?.includes('first'), 'the staged hunk to go');
    expect(el.textContent).toContain('second');
  });

  it('a frozen panel disables every mutating control but stays browsable', async () => {
    const el = mountStatus({ data: psStatus(), client: { call: vi.fn(silent), abortAll: () => {} }, connected: false });
    await waitFor(() => !!el.textContent?.includes('src/a.ts'), 'the file list');
    const byText = (t: string) => [...el.querySelectorAll('button')].find((b) => b.textContent?.includes(t)) as HTMLButtonElement;
    expect(byText('Fetch').disabled).toBe(true);
    expect(byText('Pull').disabled).toBe(true);
    expect(byText('Push').disabled).toBe(true);
    expect((el.querySelector('[aria-label="Stage src/b.ts"]') as HTMLButtonElement).disabled).toBe(true);
    expect((el.querySelector('[aria-label="Unstage src/a.ts"]') as HTMLButtonElement).disabled).toBe(true);
    expect((el.querySelector('.commit-input') as HTMLTextAreaElement).disabled).toBe(true);
    // Selecting a file is browsing, not mutating.
    expect((el.querySelector('.file-name') as HTMLButtonElement).disabled).toBe(false);
  });

  it('a failed commit keeps the message so it can be retried', async () => {
    const call = vi.fn(async (method: string) => method === 'git:commit'
      ? { ok: true as const, value: { success: false, error: 'nothing to commit' } }
      : silent());
    const el = mountStatus({ data: psStatus(), client: { call, abortAll: () => {} } });
    await waitFor(() => !!el.querySelector('.commit-input'), 'the commit form');
    const input = el.querySelector('.commit-input') as HTMLTextAreaElement;
    input.value = 'fix the thing';
    input.dispatchEvent(new Event('input', { bubbles: true }));
    await settle();
    (el.querySelector('.commit-btn') as HTMLButtonElement).click();
    await waitFor(() => !!el.querySelector('.feedback-toast.error'), 'the error toast');
    expect(el.querySelector('.feedback-toast')?.textContent).toContain('nothing to commit');
    expect(input.value).toBe('fix the thing');
  });
});
