// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL widgets; force Svelte's client build (see file-editor.test.ts).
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

import { flushSync, mount, unmount, type Component } from 'svelte';
import GitConflictWidget from './GitConflictWidget.svelte';
import GitStatusWidget from './GitStatusWidget.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;
/** What the panel would do when a fresh status or state arrives. */
let handData: (next: Record<string, unknown>) => void = () => {};

afterEach(async () => {
  if (mounted) await unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

/** Mounts a widget the way its panel does: what it hands to `onData` comes back as `data`. */
function render(component: unknown, data: Record<string, unknown>, call: unknown): HTMLElement {
  host = document.createElement('div');
  document.body.appendChild(host);
  const props = $state({
    data,
    client: { call, abortAll: () => {} },
    onData: (next: Record<string, unknown>) => { props.data = next; }
  });
  handData = props.onData;
  mounted = mount(component as Component<Record<string, unknown>>, { target: host, props });
  return host;
}

const find = (el: HTMLElement, text: string) =>
  [...el.querySelectorAll('button')].find((b) => b.textContent?.trim() === text) as HTMLButtonElement | undefined;
const ok = (value: Record<string, unknown>) => ({ ok: true as const, value });
const aborted = { ok: false as const, error: { message: 'aborted', code: 'aborted' } };

/** A rebase of two commits stopped at `step`, as git.mergeState answers it. */
const stoppedAt = (step: number, files: string[]) => ({
  isMerging: false, isRebasing: true, isCherryPicking: false, isReverting: false,
  conflictedFiles: files.map((path) => ({ path, state: 'Unmerged' })),
  rebase: { isInteractive: false, currentStep: step, totalSteps: 2, currentCommit: `${step}`.repeat(40), ontoCommit: 'a'.repeat(40), done: [], todo: [] }
});
const nothingGoingOn = { isMerging: false, isRebasing: false, isCherryPicking: false, isReverting: false, conflictedFiles: [], rebase: null };

/** A repository whose rebase conflicts in the same file at both of its commits. */
function repository() {
  let state: Record<string, unknown> = stoppedAt(1, ['src/a.ts']);
  let step = 1;
  return vi.fn(async (method: string) => {
    if (method === 'git:mergeState') return ok(state);
    // The checkout leaves the index unmerged; only resolveFile takes the file off the list.
    if (method === 'git:checkoutConflict') return ok({ success: true });
    if (method === 'git:resolveFile') { state = stoppedAt(step, []); return ok({ success: true }); }
    if (method === 'git:rebase:continue') {
      if (step === 1) {
        step = 2;
        state = stoppedAt(2, ['src/a.ts']);
        return ok({ success: false, error: 'Git command failed' });
      }
      state = nothingGoingOn;
      return ok({ success: true });
    }
    return aborted;
  });
}

describe('answering a rebase one commit after another', () => {
  it('Continue works after the last file, and the same file conflicting again has to be answered again', async () => {
    const call = repository();
    const el = render(GitConflictWidget, stoppedAt(1, ['src/a.ts']), call);
    const useMine = () => el.querySelector('.quick-resolve-btn.theirs') as HTMLButtonElement | null;
    await vi.waitFor(() => expect(useMine()).toBeTruthy());
    expect(find(el, 'Continue')?.disabled).toBe(true);

    useMine()!.click();
    await vi.waitFor(() => expect(find(el, 'Continue')?.disabled).toBe(false));

    find(el, 'Continue')!.click();
    await vi.waitFor(() => expect(el.textContent).toContain('2/2'));
    expect(el.textContent).toContain('Stopped at the next commit that conflicts');
    await vi.waitFor(() => expect(useMine()).toBeTruthy());
    expect(find(el, 'Continue')?.disabled).toBe(true);

    useMine()!.click();
    await vi.waitFor(() => expect(find(el, 'Continue')?.disabled).toBe(false));
    find(el, 'Continue')!.click();
    await vi.waitFor(() => expect(el.textContent).not.toContain('2/2'));
    expect(call.mock.calls.filter(([m]) => m === 'git:rebase:continue')).toHaveLength(2);
  });
});

describe('the status panel during a rebase', () => {
  const status = (conflicts: boolean) => ({
    RepoPath: '/repo', Branch: 'topic', Staged: [], Untracked: [],
    Unstaged: conflicts ? [{ Path: 'src/a.ts', State: 'Unmerged' }] : [], HasConflicts: conflicts
  });

  it('keeps the conflict view after the last file is resolved, so Continue can be pressed', async () => {
    const call = repository();
    const el = render(GitStatusWidget, status(true), call);
    await vi.waitFor(() => expect(el.querySelector('.quick-resolve-btn.theirs')).toBeTruthy());
    (el.querySelector('.quick-resolve-btn.theirs') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(find(el, 'Continue')?.disabled).toBe(false));

    handData(status(false));
    flushSync();
    expect(find(el, 'Continue')?.disabled).toBe(false);
  });
});
