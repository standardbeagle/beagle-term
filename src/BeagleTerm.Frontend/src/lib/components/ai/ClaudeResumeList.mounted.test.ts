// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

type Asked = Record<string, unknown>;
const calls: { type: string; payload: Asked }[] = [];
let answer: (type: string, payload: Asked) => unknown;
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (type: string, payload: Asked) => {
    calls.push({ type, payload });
    try { return { ok: true, value: await answer(type, payload) }; }
    catch (e) { return { ok: false, error: { message: (e as Error).message } }; }
  }
}));

import { mount, unmount, tick, flushSync } from 'svelte';
import ClaudeResumeList from './ClaudeResumeList.svelte';

const A = '11111111-2222-4333-8444-555555555555';
const T = '22222222-2222-4333-8444-555555555555';
const FROM = { sessionManagerId: 'sm-1', cwd: '/home/dev/app', argv: ['claude', '--verbose'] };
const row = (id: string, more: Asked = {}) =>
  ({ id, title: `Title ${id[0]}`, lastActivity: '2026-12-20T10:00:00Z', cwd: '/home/dev/app', folderExists: true, branch: 'main', state: 'closed', ...more });

let host: HTMLElement;
let mounted: Record<string, unknown> | null = null;
const onClose = vi.fn();
const onResumed = vi.fn();
const onShow = vi.fn<(h: unknown) => Promise<string | null>>();
let page: unknown;
let resume: () => unknown;

beforeEach(() => {
  calls.length = 0;
  onClose.mockReset(); onResumed.mockReset(); onShow.mockReset().mockResolvedValue(null);
  page = { project: '/home/dev/app', items: [row(T, { parentId: A, branch: 'thread/x', cwd: '/home/dev/wt/x' }), row(A)], nextCursor: null };
  answer = (type) => (type === 'claudeconv:list' ? page : resume());
});
afterEach(() => { if (mounted) void unmount(mounted); mounted = null; host.remove(); });

async function settle() { for (let i = 0; i < 6; i++) { await tick(); await Promise.resolve(); } flushSync(); }
async function render(props: Asked = {}) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ClaudeResumeList as never, { target: host, props: { from: FROM, onClose, onResumed, onShow, ...props } }) as Record<string, unknown>;
  await settle();
}
const rowOf = (id: string) => host.querySelector<HTMLElement>(`[data-id="${id}"]`)!;
const press = async (el: Element | null | undefined) => { (el as HTMLButtonElement).click(); await settle(); };
const button = (label: RegExp) => [...host.querySelectorAll('button')].find((b) => label.test(b.textContent ?? ''));
const asked = () => calls.filter((c) => c.type === 'process:claude-resume').map((c) => c.payload);

describe('ClaudeResumeList', () => {
  it('shows folder, branch and state, with a thread under its chat', async () => {
    await render();
    expect([...host.querySelectorAll<HTMLElement>('[data-testid="resume-row"]')].map((r) => [r.dataset.id, r.dataset.depth])).toEqual([[A, '0'], [T, '1']]);
    expect(rowOf(T).textContent).toMatch(/Title 2[\s\S]*x[\s\S]*thread\/x[\s\S]*Closed/);
  });

  it('resumes the picked one and hands over the chat', async () => {
    resume = () => ({ status: 'resumed', chatProcessId: 'chat-2', conversationId: A, cwd: '/home/dev/app' });
    await render();
    await press(rowOf(A).querySelector('.row'));
    expect(asked()).toEqual([{ sessionManagerId: 'sm-1', cwd: '/home/dev/app', conversationId: A, command: 'claude', args: ['--verbose'] }]);
    expect(onResumed).toHaveBeenCalledWith(expect.objectContaining({ chatProcessId: 'chat-2' }));
    expect(onClose).toHaveBeenCalledOnce();
  });

  it('stays open with the host\'s words when it was refused', async () => {
    resume = () => { throw new Error('Claude could not resume this conversation.'); };
    await render();
    await press(rowOf(A).querySelector('.row'));
    expect(rowOf(A).querySelector('[role="alert"]')?.textContent).toBe('Claude could not resume this conversation.');
    expect(onResumed).not.toHaveBeenCalled();
    expect(onClose).not.toHaveBeenCalled();
    expect(rowOf(A).querySelector<HTMLButtonElement>('.row')!.disabled).toBe(false);
  });

  it('keeps the keyboard while it opens one and after a refusal, so Escape closes it', async () => {
    let refuse = (_: Error) => {};
    resume = () => new Promise((_, no) => { refuse = no; });
    await render();
    rowOf(A).querySelector<HTMLElement>('.row')!.focus();
    await press(rowOf(A).querySelector('.row'));
    expect(host.querySelector('[role="dialog"]')).toBe(document.activeElement);
    refuse(new Error('Claude could not resume this conversation.'));
    await settle();
    expect(document.activeElement).toBe(rowOf(A).querySelector('.row'));
    document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    expect(onClose).toHaveBeenCalledOnce();
  });

  it('asks where to go on when the folder is gone, and sends only what the user chose', async () => {
    resume = () => ({ status: 'folder-gone', cwd: '/home/dev/wt/x', branch: 'thread/x', canRecreate: true, project: '/home/dev/app' });
    await render();
    await press(rowOf(T).querySelector('.row'));
    expect(host.querySelector('[data-testid="resume-gone"]')?.textContent).toContain('/home/dev/wt/x');
    expect(asked()).toHaveLength(1);
    expect(asked()[0].folder).toBeUndefined();
    resume = () => ({ status: 'resumed', chatProcessId: 'chat-3', conversationId: T, cwd: '/home/dev/wt/x' });
    await press(button(/Make the worktree again on thread\/x/));
    expect(asked()[1].folder).toBe('recreate');
    expect(onResumed).toHaveBeenCalledOnce();
  });

  it('offers no worktree when its branch cannot be used', async () => {
    resume = () => ({ status: 'folder-gone', cwd: '/home/dev/wt/x', branch: 'thread/x', canRecreate: false, project: '/home/dev/app' });
    await render();
    await press(rowOf(T).querySelector('.row'));
    expect(button(/Make the worktree again/)).toBeUndefined();
    expect(button(/In the project folder/)).toBeDefined();
  });

  it('goes to the one that has it, and says why when it cannot', async () => {
    resume = () => ({ status: 'elsewhere', state: 'terminal', processId: 'term-1' });
    onShow.mockResolvedValueOnce('It is on no desktop open in this window.');
    await render();
    await press(rowOf(A).querySelector('.row'));
    expect(onShow).toHaveBeenCalledWith({ processId: 'term-1', sessionManagerId: undefined, state: 'terminal', title: 'Title 1' });
    expect(rowOf(A).textContent).toContain('on no desktop open');
    expect(onClose).not.toHaveBeenCalled();
    await press(rowOf(A).querySelector('.row'));
    expect(onClose).toHaveBeenCalledOnce();
    expect(onResumed).not.toHaveBeenCalled();
  });

  it('takes the user nowhere once it was closed, and still hands over a chat that was started', async () => {
    for (const status of ['elsewhere', 'resumed']) {
      let late = (_: unknown) => {};
      resume = () => new Promise((r) => { late = r; });
      await render();
      await press(rowOf(A).querySelector('.row'));
      await unmount(mounted!);
      mounted = null;
      late({ status, processId: 'chat-9', state: 'open', chatProcessId: 'chat-2', conversationId: A, cwd: '/home/dev/app' });
      await settle();
    }
    expect(onShow).not.toHaveBeenCalled();
    expect(onClose).not.toHaveBeenCalled();
    expect(onResumed).toHaveBeenCalledOnce();
  });

  it('asks for a copy in a new worktree', async () => {
    resume = () => ({ status: 'resumed', chatProcessId: 'chat-4', conversationId: 'new', cwd: '/home/dev/wt/y' });
    await render();
    await press(rowOf(A).querySelector('[data-testid="resume-copy"]'));
    expect(asked()[0]).toMatchObject({ conversationId: A, folder: 'copy' });
  });

  it('shows how large each is, and nothing when the host does not say', async () => {
    page = { project: '/', items: [row(A, { size: 1536 }), row(T)], nextCursor: null };
    await render();
    expect(rowOf(A).textContent).toMatch(/1[.,]5 KB/);
    expect(rowOf(T).textContent).not.toMatch(/KB| B/);
  });

  it('shows the last messages of one, and closes them again', async () => {
    answer = (type) => (type === 'claudeconv:list' ? page
      : { items: [{ role: 'user', text: 'fix the parser' }, { role: 'assistant', text: 'Done.', at: '2026-12-20T10:00:00Z' }], earlier: true });
    await render();
    const open = () => rowOf(A).querySelector('[data-testid="resume-details"]');
    await press(open());
    expect(calls.at(-1)).toEqual({ type: 'claudeconv:preview', payload: { sessionManagerId: 'sm-1', id: A } });
    expect(rowOf(A).querySelector('[data-testid="resume-preview"]')?.textContent).toMatch(/You[\s\S]*fix the parser[\s\S]*Claude[\s\S]*Done\./);
    expect(asked()).toEqual([]);
    await press(open());
    expect(host.querySelector('[data-testid="resume-detail"]')).toBeNull();
  });

  it('renames one, and Escape while typing leaves only the name', async () => {
    answer = (type, payload) => {
      if (type === 'claudeconv:list') return page;
      if (type === 'claudeconv:rename') return { title: payload.name || 'Title 1', renamed: !!payload.name };
      return { items: [], earlier: false };
    };
    await render();
    await press(rowOf(A).querySelector('[data-testid="resume-details"]'));
    const input = () => host.querySelector<HTMLInputElement>('[data-testid="resume-name"]');
    const key = async (key: string) => { input()!.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true })); await settle(); };
    await press(host.querySelector('[data-testid="resume-rename"]'));
    await key('Escape');
    expect(input()).toBeNull();
    expect(onClose).not.toHaveBeenCalled();

    await press(host.querySelector('[data-testid="resume-rename"]'));
    input()!.value = 'Parser';
    input()!.dispatchEvent(new Event('input', { bubbles: true }));
    await key('Enter');
    expect(calls.at(-1)).toEqual({ type: 'claudeconv:rename', payload: { sessionManagerId: 'sm-1', cwd: '/home/dev/app', id: A, name: 'Parser' } });
    expect(rowOf(A).querySelector('.title')?.textContent).toBe('Parser');
  });

  it('keeps the name being typed when it could not be saved', async () => {
    answer = (type) => {
      if (type === 'claudeconv:rename') throw new Error('The conversation could not be renamed.');
      return type === 'claudeconv:list' ? page : { items: [], earlier: false };
    };
    await render();
    await press(rowOf(A).querySelector('[data-testid="resume-details"]'));
    await press(host.querySelector('[data-testid="resume-rename"]'));
    await press(button(/Save name/));
    expect(host.querySelector('[data-testid="resume-name"]')).not.toBeNull();
    expect(rowOf(A).textContent).toContain('could not be renamed');
  });

  it('asks for a copy in the same folder, unless that folder is gone', async () => {
    page = { project: '/', items: [row(A), row(T, { folderExists: false })], nextCursor: null };
    answer = (type) => (type === 'claudeconv:list' ? page : type === 'claudeconv:preview' ? { items: [], earlier: false }
      : { status: 'resumed', chatProcessId: 'chat-5', conversationId: 'new', cwd: '/home/dev/app' });
    await render();
    const fork = () => host.querySelector<HTMLButtonElement>('[data-testid="resume-fork"]')!;
    await press(rowOf(T).querySelector('[data-testid="resume-details"]'));
    expect(fork().disabled).toBe(true);
    await press(rowOf(A).querySelector('[data-testid="resume-details"]'));
    await press(fork());
    expect(asked()[0]).toMatchObject({ conversationId: A, folder: 'fork' });
    expect(onResumed).toHaveBeenCalledOnce();
  });

  it('goes on with the newest of the folder by itself, and says when there is none', async () => {
    resume = () => ({ status: 'resumed', chatProcessId: 'chat-6', conversationId: A, cwd: '/home/dev/app' });
    answer = (type, payload) => (type !== 'claudeconv:list' ? resume() : payload.here ? { project: '/', items: [row(A)], nextCursor: 'x' } : page);
    await render({ latest: true });
    expect(asked().map((a) => a.conversationId)).toEqual([A]);
    expect(onClose).toHaveBeenCalledOnce();
    await unmount(mounted!);

    calls.length = 0;
    answer = (_type, payload) => (payload.here ? { project: '/', items: [], nextCursor: payload.cursor ? null : 'more' } : page);
    await render({ latest: true });
    expect(asked()).toEqual([]);
    expect(host.querySelector('[data-testid="resume-no-latest"]')?.textContent).toContain('/home/dev/app');
    expect(host.querySelectorAll('[data-testid="resume-row"]').length).toBe(2);
  });

  it('does not go on with another folder\'s conversation when an older host does not know what "here" is', async () => {
    resume = () => ({ status: 'resumed', chatProcessId: 'chat-6', conversationId: A, cwd: '/home/dev/app' });
    answer = (type, payload) => (type !== 'claudeconv:list' ? resume()
      : payload.limit !== 1 ? page
      : payload.cursor ? { project: '/', items: [row(A)], nextCursor: null } : { project: '/', items: [row(T, { cwd: '/home/dev/other' })], nextCursor: 'x' });
    await render({ latest: true });
    expect(asked().map((a) => a.conversationId)).toEqual([A]);
  });

  it('opens the one named by /resume at once, and says so when the host does not have it', async () => {
    resume = () => { throw new Error('This computer has no such Claude conversation.'); };
    const unknown = '99999999-2222-4333-8444-555555555555';
    await render({ pick: unknown });
    expect(asked()[0]).toMatchObject({ conversationId: unknown });
    expect(host.querySelector('[data-testid="resume-failure"]')?.textContent).toContain('no such Claude conversation');
    expect(host.querySelectorAll('[data-testid="resume-row"]').length).toBe(2);
  });

  it('reads on past an empty page, and older ones when asked', async () => {
    const pages: Record<string, unknown> = {
      '': { project: '/', items: [], nextCursor: 'c1' }, c1: { project: '/', items: [row(A)], nextCursor: 'c2' }, c2: { project: '/', items: [row(T)], nextCursor: null }
    };
    answer = (_type, payload) => pages[(payload.cursor as string) ?? ''];
    await render({ query: 'title' });
    expect(host.querySelectorAll('[data-testid="resume-row"]').length).toBe(1);
    await press(host.querySelector('[data-testid="resume-more"]'));
    expect(host.querySelectorAll('[data-testid="resume-row"]').length).toBe(2);
    expect(calls.map((c) => [c.payload.query, c.payload.cursor])).toEqual([['title', undefined], ['title', 'c1'], ['title', 'c2']]);
    expect(host.querySelector('[data-testid="resume-more"]')).toBeNull();
  });
});
