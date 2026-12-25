// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL panel; force Svelte's client build (see file-editor.test.ts).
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

import { mount, unmount } from 'svelte';
import GitRefsPanel from './GitRefsPanel.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) await unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

describe('GitRefsPanel stashes', () => {
  it.each([['Pop', 'git:stash:pop', 1], ['Apply', 'git:stash:apply', 1], ['Drop', 'git:stash:drop', 2]] as const)(
    '%s names the stash that is shown, not only its position',
    async (label, method, presses) => {
      const call = vi.fn(async (m: string, _params?: Record<string, unknown>) => ({
        ok: true as const,
        value: m === 'git:stash:list'
          ? { entries: [{ index: 0, message: 'mine', branch: 'main', date: '2026-01-02T03:04:05Z', hash: 'abc123' }] }
          : { success: true }
      }));
      host = document.createElement('div');
      document.body.appendChild(host);
      mounted = mount(GitRefsPanel as never, {
        target: host,
        props: { kind: 'stash', client: { call }, connected: true, onChanged: () => {}, onFeedback: () => {} }
      }) as Record<string, unknown>;
      const button = () => [...host!.querySelectorAll<HTMLButtonElement>('.ref-row button')]
        .find((b) => b.textContent?.trim().toLowerCase().includes(label.toLowerCase()));
      await vi.waitFor(() => expect(button()).toBeTruthy());

      for (let i = 0; i < presses; i++) button()!.click();

      await vi.waitFor(() => expect(call).toHaveBeenCalledWith(method, { index: 0, hash: 'abc123' }));
    });
});
