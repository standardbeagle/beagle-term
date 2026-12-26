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

const status = (more: Record<string, unknown>): Record<string, unknown> =>
  ({ RepoPath: '/repo', Branch: 'feature/x', Ahead: 0, Behind: 0, Staged: [], Unstaged: [], Untracked: [], HasConflicts: false, ...more });

describe('GitStatusWidget and an Apply that was cut off', () => {
  it('does not take a git status typed in a terminal for a look at it', async () => {
    const props = $state({
      data: status({ Recovered: { outcome: 'busy' } }),
      client: { call: vi.fn(async () => ({ ok: false as const, error: { message: 'aborted', code: 'aborted' } })), abortAll: () => {} }
    });
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(GitStatusWidget as never, { target: host, props: props as never }) as Record<string, unknown>;
    const text = async (): Promise<string> => { for (let i = 0; i < 5; i++) await tick(); return host!.textContent ?? ''; };
    expect(await text()).toContain('git is busy here');
    props.data = status({ Branch: 'typed' });
    const typed = await text();
    expect(typed).toContain('typed');
    expect(typed).toContain('git is busy here');
    props.data = status({ Recovered: null });
    expect(await text()).not.toContain('git is busy here');
  });
});
