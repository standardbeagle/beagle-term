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

describe('GitRefsPanel restore points', () => {
  const point = { name: 'refs/r/1', branch: 'feature', hash: 'a'.repeat(40), subject: 'Old', onlyHere: 2, sameFiles: true, made: '2026-01-02T03:04:05Z' };
  const list = { branch: 'feature', head: 'b'.repeat(40), canGoBack: true, total: 1, points: [point] };

  async function open(reply: unknown, answers: Record<string, unknown> = {}) {
    const call = vi.fn(async (m: string, _params?: Record<string, unknown>) =>
      ({ ok: true as const, value: m === 'git:historyRestorePoints' ? reply : answers[m] }));
    const props = { kind: 'restore', client: { call }, connected: true, onChanged: vi.fn(), onFeedback: vi.fn(), onBranchAt: vi.fn() };
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(GitRefsPanel as never, { target: host, props }) as Record<string, unknown>;
    await vi.waitFor(() => expect(host!.textContent).not.toContain('Loading'));
    const button = (label: string) => [...host!.querySelectorAll('button')].find((b) => b.textContent?.trim() === label)!;
    return { ...props, call, button };
  }

  it('goes back from the commit on screen, and reads the list and the status again', async () => {
    const p = await open(list, { 'git:historyGoBack': { branch: 'feature', before: list.head, after: point.hash, restorePoint: 'refs/r/2' } });
    expect(host!.textContent).toContain('2 commits kept only here');
    p.button('Go back').click();
    await vi.waitFor(() => expect(p.onChanged).toHaveBeenCalled());
    expect(p.call).toHaveBeenCalledWith('git:historyGoBack', { restorePoint: 'refs/r/1', head: list.head });
    expect(p.onFeedback).toHaveBeenCalledWith(expect.stringContaining('feature is back on aaaaaaa'), 'success');
    expect(p.call.mock.calls.filter(([m]) => m === 'git:historyRestorePoints')).toHaveLength(2);
  });

  it('says why a refused one did not happen', async () => {
    const p = await open(list, { 'git:historyGoBack': { refusal: 'branch-moved' } });
    p.button('Go back').click();
    await vi.waitFor(() => expect(p.onFeedback).toHaveBeenCalledWith(expect.stringContaining('has changed'), 'error'));
  });

  it.each([
    ['another branch', { branch: 'main' }, 'Check out feature first.'],
    ['the same commits', { head: point.hash }, 'is on these commits now'],
    ['other files', { points: [{ ...point, sameFiles: false }] }, 'would change files on disk'],
    ['a host that cannot', { canGoBack: false }, 'on this host yet'],
  ])('is grey with the reason for %s', async (_, change, reason) => {
    const p = await open({ ...list, ...change });
    expect(p.button('Go back').disabled).toBe(true);
    expect(p.button('Go back').title).toContain(reason);
    p.button('Branch here').click();
    expect(p.onBranchAt).toHaveBeenCalledWith(point.hash);
  });

  it('says what a delete loses, and deletes only on the second press', async () => {
    const p = await open(list, { 'git:historyForget': { success: true } });
    p.button('Delete').click();
    await vi.waitFor(() => expect(host!.textContent).toContain('2 commits are on no branch or tag'));
    expect(p.call).not.toHaveBeenCalledWith('git:historyForget', expect.anything());
    p.button('Confirm delete').click();
    await vi.waitFor(() => expect(p.call).toHaveBeenCalledWith('git:historyForget', { restorePoint: 'refs/r/1', hash: point.hash }));
  });

  it('tells a list that failed from an empty one, and never says nothing is lost when it does not know', async () => {
    await open({ refusal: 'failed', points: [] });
    expect(host!.textContent).toContain('could not list');
    await unmount(mounted!);
    host!.remove();
    await open({ ...list, total: 0, points: [] });
    expect(host!.textContent).toContain('No restore points');
    await unmount(mounted!);
    host!.remove();
    const p = await open({ ...list, points: [{ ...point, onlyHere: undefined }] });
    expect(p.button('Delete').title).not.toContain('nothing is lost');
  });
});
