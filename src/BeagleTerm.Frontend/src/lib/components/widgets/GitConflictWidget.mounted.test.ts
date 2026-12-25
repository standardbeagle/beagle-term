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
import GitConflictWidget from './GitConflictWidget.svelte';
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

function render(props: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(GitConflictWidget as never, { target: host, props }) as Record<string, unknown>;
  return host;
}

function button(el: HTMLElement, text: string): HTMLButtonElement {
  const b = [...el.querySelectorAll('button')].find((x) => x.textContent?.trim() === text);
  if (!b) throw new Error(`no button "${text}" in: ${el.textContent}`);
  return b as HTMLButtonElement;
}

const ok = (value: Record<string, unknown>) => ({ ok: true as const, value });
const silent = async (..._args: unknown[]) => ({ ok: false as const, error: { message: 'aborted', code: 'aborted' } });

/** Field names exactly as Get-GitMergeState (GitFunctions.ps1) emits them, after ExtractWidgetProperties. */
function psMerge(extra: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    RepoPath: '/repo',
    IsMerging: true,
    IsRebasing: false,
    IsCherryPicking: false,
    IsReverting: false,
    MergeHead: 'deadbeefcafe0000',
    RebaseHead: null,
    OrigHead: 'feedface',
    Message: "Merge branch 'feature'",
    ConflictedFiles: [{ Path: 'src/a.ts', State: 'Unmerged' }, { Path: 'src/b.ts', State: 'Unmerged' }],
    ConflictCount: 2,
    Rebase: null,
    __BeagleWidget: 'gitConflict',
    ...extra
  };
}

function psRebase(): Record<string, unknown> {
  return psMerge({
    IsMerging: false,
    IsRebasing: true,
    MergeHead: null,
    Message: null,
    ConflictedFiles: [{ Path: 'src/a.ts', State: 'Unmerged' }],
    Rebase: {
      IsInteractive: true,
      CurrentStep: 2,
      TotalSteps: 4,
      CurrentCommit: '2222222',
      OntoCommit: '0000000',
      HeadName: 'refs/heads/topic',
      CurrentSubject: 'second',
      OntoSubject: 'main change',
      OntoName: 'main',
      Done: [{ Action: 'pick', Hash: '1111111aaaa', Subject: 'first' }],
      Todo: [{ Action: 'pick', Hash: '3333333bbbb', Subject: 'third' }, { Action: 'squash', Hash: '4444444cccc', Subject: 'fourth' }]
    }
  });
}

describe('GitConflictWidget', () => {
  it('renders a merge from the PowerShell object', async () => {
    const el = render({ data: psMerge(), client: { call: vi.fn(silent) } });
    await waitFor(() => !!el.textContent?.includes('src/b.ts'), 'the conflicted files');
    expect(el.querySelector('.operation-badge')?.textContent?.trim()).toBe('Merge');
    expect(el.querySelector('.merge-head')?.textContent).toBe('deadbeef');
    expect(el.querySelector('.conflict-count')?.textContent).toBe('2 conflicts');
    expect(el.querySelector('.merge-message')?.textContent).toBe("Merge branch 'feature'");
    expect(button(el, 'Continue').disabled).toBe(true);
  });

  it('renders a rebase\'s progress and plan from the PowerShell object (PascalCase Rebase block)', async () => {
    const el = render({ data: psRebase(), client: { call: vi.fn(silent) } });
    await waitFor(() => !!el.querySelector('.rebase-progress'), 'the rebase progress');
    expect(el.querySelector('.rebase-progress')?.textContent).toBe('2/4');
    expect(el.querySelector('.rebase-bar-fill')?.getAttribute('style')).toContain('50%');
    expect([...el.querySelectorAll('.todo-entry .todo-subject')].map((s) => s.textContent)).toEqual(['first', 'third', 'fourth']);
    expect(el.querySelector('.todo-entry.done .todo-hash')?.textContent).toBe('1111111');
    expect(button(el, 'Skip')).toBeTruthy();
  });

  it('renders the camelCase git:mergeState reply (restore refill / nested in the status panel)', async () => {
    const el = render({
      data: {
        isMerging: false, isRebasing: true, isCherryPicking: false, isReverting: false,
        conflictedFiles: [{ path: 'x.ts', state: 'Unmerged' }],
        rebase: { isInteractive: false, currentStep: 1, totalSteps: 3, done: [], todo: [] }
      },
      client: { call: vi.fn(silent) }
    });
    await waitFor(() => !!el.querySelector('.rebase-progress'), 'the rebase progress');
    expect(el.querySelector('.rebase-progress')?.textContent).toBe('1/3');
    expect(el.textContent).toContain('x.ts');
  });

  it('Abort refreshes and REPLACES the state, so the old PascalCase "merging" is not read again', async () => {
    const call = vi.fn(async (method: string) => {
      if (method === 'git:merge:abort') return ok({ success: true, output: '' });
      if (method === 'git:mergeState') {
        return ok({ isMerging: false, isRebasing: false, isCherryPicking: false, isReverting: false, conflictedFiles: [], rebase: null });
      }
      return silent();
    });
    const onData = vi.fn();
    const el = render({ data: psMerge(), client: { call }, onData });
    await waitFor(() => !!el.querySelector('.abort-btn'), 'the Abort button');
    button(el, 'Abort').click();
    await waitFor(() => !!el.textContent?.includes('Confirm abort'), 'the second press to be asked for');
    expect(call).not.toHaveBeenCalled();
    button(el, 'Confirm abort').click();
    await waitFor(() => onData.mock.calls.length === 1, 'onData');
    expect(call).toHaveBeenCalledWith('git:merge:abort', {});
    const next = onData.mock.calls[0][0] as Record<string, unknown>;
    expect(next.IsMerging).toBeUndefined();
    expect(next.RepoPath).toBe('/repo');

    await unmount(mounted!); mounted = null; host?.remove();
    const el2 = render({ data: next, client: { call: vi.fn(silent) } });
    await waitFor(() => !!el2.querySelector('.operation-badge'), 'the header');
    expect(el2.querySelector('.operation-badge')?.textContent?.trim()).toBe('Conflict');
    expect(el2.querySelector('.conflict-count')?.textContent).toBe('0 conflicts');
  });

  it('Skip needs a second press, and a press on Abort in between does not count as one', async () => {
    const call = vi.fn(async (method: string) => method === 'git:rebase:skip' ? ok({ success: true }) : silent());
    const el = render({ data: psRebase(), client: { call } });
    await waitFor(() => !!el.querySelector('.abort-btn'), 'the header');
    button(el, 'Skip').click();
    await tick();
    button(el, 'Abort').click();
    await tick();
    button(el, 'Skip').click();
    await tick();
    expect(call).not.toHaveBeenCalled();
    button(el, 'Confirm skip').click();
    await waitFor(() => call.mock.calls.length > 0, 'the skip');
    expect(call.mock.calls[0][0]).toBe('git:rebase:skip');
  });

  it('in a rebase the sides say which commit they are, and "your commit" takes --theirs', async () => {
    const content = '<<<<<<< HEAD\nmain line\n=======\nmy line\n>>>>>>> 2222222 (second)\n';
    const call = vi.fn(async (method: string) => method === 'git:conflictFile' ? ok({ path: 'src/a.ts', content }) : ok({ success: true }));
    const el = render({ data: psRebase(), client: { call } });
    await waitFor(() => !!el.querySelector('.conflict-file-btn'), 'the file button');
    (el.querySelector('.conflict-file-btn') as HTMLButtonElement).click();
    await waitFor(() => !!el.querySelector('.conflict-region'), 'the region');
    expect(el.querySelector('.ours-tag')?.textContent).toBe('From main');
    expect(el.querySelector('.ours-side .side-ref')?.textContent).toBe('0000000 "main change" + your commits moved so far');
    expect(el.querySelector('.ours-side .side-code')?.textContent).toBe('main line');
    expect(el.querySelector('.theirs-tag')?.textContent).toBe('From your commit');
    expect(el.querySelector('.theirs-side .side-ref')?.textContent).toBe('2222222 "second"');
    expect(el.querySelector('.theirs-side .side-code')?.textContent).toBe('my line');
    expect(el.textContent).not.toMatch(/\b(ours|theirs|incoming)\b/i);

    const mine = el.querySelector('.quick-resolve-btn.theirs') as HTMLButtonElement;
    expect(mine.textContent?.trim()).toBe('Use your commit');
    mine.click();
    await waitFor(() => call.mock.calls.some(([m]) => m === 'git:checkoutConflict'), 'the checkout');
    expect(call).toHaveBeenCalledWith('git:checkoutConflict', { path: 'src/a.ts', side: '--theirs' });
  });

  it('Ours checks the side out AND marks the file resolved, so Continue can work', async () => {
    const call = vi.fn(async (method: string) => {
      if (method === 'git:checkoutConflict' || method === 'git:resolveFile') return ok({ success: true });
      if (method === 'git:mergeState') return ok({ isMerging: true, conflictedFiles: [] });
      return silent();
    });
    const el = render({ data: psMerge({ ConflictedFiles: [{ Path: 'src/a.ts', State: 'Unmerged' }] }), client: { call } });
    await waitFor(() => !!el.querySelector('.quick-resolve-btn.ours'), 'the Ours button');
    (el.querySelector('.quick-resolve-btn.ours') as HTMLButtonElement).click();
    await waitFor(() => !button(el, 'Continue').disabled, 'Continue to enable');
    const methods = call.mock.calls.map(([m]) => m);
    expect(methods.slice(0, 2)).toEqual(['git:checkoutConflict', 'git:resolveFile']);
    expect(call).toHaveBeenCalledWith('git:checkoutConflict', { path: 'src/a.ts', side: '--ours' });
    expect(call).toHaveBeenCalledWith('git:resolveFile', { path: 'src/a.ts' });
    expect(el.querySelector('.conflict-file-row.resolved')).toBeTruthy();
  });

  it('a checkout that fails is reported and the file stays unresolved', async () => {
    const call = vi.fn(async (method: string) => method === 'git:checkoutConflict'
      ? ok({ success: false, error: 'Git command failed' })
      : silent());
    const el = render({ data: psMerge(), client: { call } });
    await waitFor(() => !!el.querySelector('.quick-resolve-btn.theirs'), 'the Theirs button');
    (el.querySelector('.quick-resolve-btn.theirs') as HTMLButtonElement).click();
    await waitFor(() => !!el.querySelector('.feedback-toast.error'), 'the error');
    expect(el.querySelector('.feedback-toast')?.textContent).toContain('Git command failed');
    expect(call.mock.calls.map(([m]) => m)).not.toContain('git:resolveFile');
    expect(el.querySelector('.conflict-file-row.resolved')).toBeNull();
    expect((el.querySelector('.quick-resolve-btn.theirs') as HTMLButtonElement).disabled).toBe(false);
  });

  it('selecting a file loads git:conflictFile and renders its regions', async () => {
    const content = 'top\n<<<<<<< HEAD\nours line\n=======\ntheirs line\n>>>>>>> feature\nbottom\n';
    const call = vi.fn(async (method: string) => method === 'git:conflictFile' ? ok({ path: 'src/a.ts', content }) : silent());
    const el = render({ data: psMerge(), client: { call } });
    await waitFor(() => !!el.querySelector('.conflict-file-btn'), 'the file button');
    (el.querySelector('.conflict-file-btn') as HTMLButtonElement).click();
    await waitFor(() => !!el.querySelector('.conflict-region'), 'the region');
    expect(call).toHaveBeenCalledWith('git:conflictFile', { path: 'src/a.ts' });
    expect(el.querySelector('.ours-side .side-code')?.textContent).toContain('ours line');
    expect(el.querySelector('.theirs-side .side-code')?.textContent).toContain('theirs line');
  });

  it('a revert has no abort/continue route: its buttons are disabled, not dead', async () => {
    const el = render({ data: psMerge({ IsMerging: false, IsReverting: true }), client: { call: vi.fn(silent) } });
    await waitFor(() => !!el.querySelector('.operation-badge'), 'the header');
    expect(el.querySelector('.operation-badge')?.textContent?.trim()).toBe('Revert');
    expect(button(el, 'Abort').disabled).toBe(true);
  });

  it('a frozen panel disables every repository action', async () => {
    const el = render({ data: psMerge(), client: { call: vi.fn(silent) }, connected: false });
    await waitFor(() => !!el.querySelector('.abort-btn'), 'the header');
    expect(button(el, 'Abort').disabled).toBe(true);
    for (const b of el.querySelectorAll('.quick-resolve-btn')) expect((b as HTMLButtonElement).disabled).toBe(true);
  });
});
