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
    expect(call).toHaveBeenCalledWith('git:fetch', { prune: true });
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
