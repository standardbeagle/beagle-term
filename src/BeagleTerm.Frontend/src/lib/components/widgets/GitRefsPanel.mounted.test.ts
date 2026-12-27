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
  const point = {
    name: 'refs/r/1', branch: 'feature', hash: 'a'.repeat(40), subject: 'Old', onlyHere: 2, sameFiles: true, leaving: 3,
    made: '2026-01-02T03:04:05Z'
  };
  const list = { branch: 'feature', head: 'b'.repeat(40), canGoBack: true, total: 1, points: [point] };
  const lists = (p: { call: ReturnType<typeof vi.fn> }) => p.call.mock.calls.filter(([m]) => m === 'git:historyRestorePoints').length;

  /** An answer that is an Error is a call that failed. */
  async function open(reply: unknown, answers: Record<string, unknown> = {}) {
    const call = vi.fn(async (m: string, _params?: Record<string, unknown>) => {
      const value = m === 'git:historyRestorePoints' ? reply : answers[m];
      return value instanceof Error ? { ok: false as const, error: { code: 'x', message: value.message } } : { ok: true as const, value };
    });
    const props = { kind: 'restore', client: { call }, connected: true, onChanged: vi.fn(), onFeedback: vi.fn(), onBranchAt: vi.fn() };
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(GitRefsPanel as never, { target: host, props }) as Record<string, unknown>;
    await vi.waitFor(() => expect(host!.textContent).not.toContain('Loading'));
    const button = (label: string) => [...host!.querySelectorAll('button')].find((b) => b.textContent?.trim() === label)!;
    const press = async (label: string) => {
      button(label).click();
      await vi.waitFor(() => expect(button(`Confirm ${label.toLowerCase()}`)).toBeTruthy());
      const asked = host!.textContent!;
      button(`Confirm ${label.toLowerCase()}`).click();
      return asked;
    };
    return { ...props, call, button, press, alert: () => host!.querySelector('[role=alert]')?.textContent ?? '' };
  }

  it('says that no commit leaves when the restore point is ahead', async () => {
    const p = await open({ ...list, points: [{ ...point, leaving: 0 }] }, { 'git:historyGoBack': { refusal: 'branch-moved' } });
    expect(await p.press('Go back')).toContain('No commit leaves feature. A new restore point keeps where it is now.');
  });

  it('takes the other branches of the same Apply back too, after naming them', async () => {
    const along = [{ name: 'lower', from: 'd'.repeat(40) }];
    const p = await open({ ...list, points: [{ ...point, with: along }] }, { 'git:historyGoBack': { refusal: 'stack-changed', message: 'lower' } });
    expect(await p.press('Go back')).toContain('lower goes back too.');
    await vi.waitFor(() => expect(p.alert()).toContain('another branch that was to move along has moved'));
    expect(p.call).toHaveBeenCalledWith('git:historyGoBack', { restorePoint: 'refs/r/1', head: list.head, stack: along });
  });

  it('says that files change, and names a commit that was made at that moment', async () => {
    const p = await open({ ...list, points: [{ ...point, sameFiles: false }] },
      { 'git:historyGoBack': { branch: 'feature', before: list.head, after: point.hash, restorePoint: 'refs/r/2', leftOut: 'c'.repeat(40), notWritten: ['kept.txt'], message: 'error: kept' } });
    expect(await p.press('Go back')).toContain('git changes the files on disk to that version.');
    await vi.waitFor(() => expect(p.onFeedback).toHaveBeenCalledWith(expect.stringMatching(/kept\.txt.*error: kept.*git cherry-pick bbbbbbbbbb\.\.cccccccccc/), 'error'));
  });

  it('says so when git could not check the files afterwards', async () => {
    const p = await open(list, { 'git:historyGoBack': { branch: 'feature', before: list.head, after: point.hash, restorePoint: 'refs/r/2', notChecked: true } });
    await p.press('Go back');
    await vi.waitFor(() => expect(p.onFeedback).toHaveBeenCalledWith(expect.stringContaining('Look at git status before you go on'), expect.anything()));
  });

  it('goes back from the commit on screen after saying what leaves, and reads everything again', async () => {
    const p = await open(list, { 'git:historyGoBack': { branch: 'feature', before: list.head, after: point.hash, restorePoint: 'refs/r/2' } });
    expect(host!.textContent).toContain('2 commits on no branch or tag here');
    p.button('Go back').click();
    expect(p.call).not.toHaveBeenCalledWith('git:historyGoBack', expect.anything());
    await vi.waitFor(() => expect(host!.textContent).toContain('3 commits will leave feature. A new restore point keeps them.'));
    p.button('Confirm go back').click();
    await vi.waitFor(() => expect(p.onChanged).toHaveBeenCalled());
    expect(p.call).toHaveBeenCalledWith('git:historyGoBack', { restorePoint: 'refs/r/1', head: list.head, stack: [] });
    expect(p.onFeedback).toHaveBeenCalledWith(expect.stringContaining('feature is back on aaaaaaa'), 'success');
    expect(lists(p)).toBe(2);
  });

  it.each([
    [{ refusal: 'branch-moved' }, 'Nothing was changed: the branch has moved'],
    [{ refusal: 'git-refused', message: 'error: a.txt' }, 'error: a.txt'],
    [{ refusal: 'submodule-goes' }, 'a submodule would go'],
    [{ refusal: 'brings-back', message: 'gone.txt' }, 'gone.txt'],
    [{ refusal: 'case-clash', message: 'README' }, 'README'],
    [{ refusal: 'branch-case', message: 'feature' }, 'with its own name first'],
    [{ refusal: 'files-changed' }, 'saved or staged'],
    [{ refusal: 'staged-in-part', message: 'half.txt' }, 'half.txt'],
    [{ refusal: 'filter-changes', message: 'book.ipynb' }, 'book.ipynb'],
    [{ refusal: 'path-too-long', message: 'deep/f.txt' }, 'deep/f.txt'],
    [{ refusal: 'stopped-halfway' }, 'The branch was not moved'],
    [{ refusal: 'outcome-unknown' }, 'did not say whether it moved the branch'],
    [new Error('Timed out.'), 'Timed out. See in the Log tab where the branch is'],
  ])('keeps on screen why a go back did not happen, in words of its own', async (answer, words) => {
    const p = await open(list, { 'git:historyGoBack': answer });
    await p.press('Go back');
    await vi.waitFor(() => expect(p.alert()).toContain(words));
    expect(p.alert()).not.toMatch(/apply/i);
    expect(lists(p)).toBe(2);
  });

  it.each([
    ['another branch', { branch: 'main' }, 'You are not on feature now.'],
    ['a rebase under way', { branch: null, inProgress: true }, 'in progress'],
    ['the same commits', { head: point.hash }, 'is on these commits now'],
    ['a host that cannot', { canGoBack: false }, 'on this host is too old'],
  ])('is grey with the reason beside it for %s', async (_, change, reason) => {
    const p = await open({ ...list, ...change });
    expect(p.button('Go back').disabled).toBe(true);
    expect(host!.querySelector('.blocked')!.textContent).toContain(reason);
    p.button('Branch here').click();
    expect(p.onBranchAt).toHaveBeenCalledWith(point.hash);
  });

  it('says what a delete can lose, and sends the number it showed', async () => {
    const p = await open(list, { 'git:historyForget': { success: true } });
    expect(await p.press('Delete')).toContain('2 commits are on no branch or tag here');
    await vi.waitFor(() => expect(p.call).toHaveBeenCalledWith('git:historyForget', { restorePoint: 'refs/r/1', hash: point.hash, onlyHere: 2 }));
  });

  it.each([[{ success: false, error: 'Nothing was deleted' }], [new Error('Nothing was deleted')]])(
    'reads the list again when a delete did not happen', async (answer) => {
      const p = await open(list, { 'git:historyForget': answer });
      await p.press('Delete');
      await vi.waitFor(() => expect(lists(p)).toBe(2));
      expect(p.onFeedback).toHaveBeenCalledWith('Nothing was deleted', 'error');
    });

  it('does not say commits are safe when the host could not tell', async () => {
    const p = await open({ ...list, points: [{ ...point, onlyHere: undefined }] }, { 'git:historyForget': { success: true } });
    expect(await p.press('Delete')).toContain('git can remove commits that are on no branch or tag');
    await vi.waitFor(() => expect(p.call).toHaveBeenCalledWith('git:historyForget', { restorePoint: 'refs/r/1', hash: point.hash }));
  });

  it.each([[{ refusal: 'failed', points: [] }], [new Error('Method not found')]])('tells a list that failed from an empty one', async (reply) => {
    const p = await open(reply);
    expect(p.alert()).toContain('could not');
    expect(host!.textContent).not.toContain('No restore points');
  });

  it('says so when there are none, and offers nothing for commits git cannot read', async () => {
    await open({ ...list, total: 0, points: [] });
    expect(host!.textContent).toContain('No restore points');
    await unmount(mounted!);
    host!.remove();
    const p = await open({ ...list, points: [{ ...point, broken: true }] });
    expect([p.button('Go back').disabled, p.button('Branch here').disabled]).toEqual([true, true]);
  });
});
