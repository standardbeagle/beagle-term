// @vitest-environment happy-dom
import { SvelteMap } from 'svelte/reactivity';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { flushSync, mount, tick, unmount } from 'svelte';
import { EditorView, runScopeHandlers } from '@codemirror/view';
import { openSearchPanel, searchPanelOpen } from '@codemirror/search';
import FileEditor from './FileEditor.svelte';
import { transferStore } from '$lib/stores/transfer.svelte';

// This file needs the real client lifecycle; the repo's Node tests resolve Svelte's server entry.
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(
    resolve(dirname(packagePath), pkg.module)
  );
});

vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});

const { request, unsubscribeTheme, linkListeners } = vi.hoisted(() => ({
  request: vi.fn(),
  linkListeners: new Set<(change: { status: string; reconnected: boolean }) => void>(),
  unsubscribeTheme: vi.fn()
}));
vi.mock('$lib/stores/rpc', () => ({ tryRequest: request }));
vi.mock('$lib/stores/messages', async (original) => ({
  ...await original<typeof import('$lib/stores/messages')>(),
  onConnectionChange: (listener: (change: { status: string; reconnected: boolean }) => void) => {
    linkListeners.add(listener);
    return () => linkListeners.delete(listener);
  }
}));
vi.mock('$lib/theme/theme.svelte', () => ({
  themeStore: { current: {}, onChange: () => unsubscribeTheme }
}));
vi.mock('$lib/theme/codemirror-theme', () => ({ editorThemeFor: () => [] }));

type Reply = { ok: true; value: Record<string, unknown> & { content?: string; success?: boolean } }
  | { ok: false; error: { message: string; code?: string; payload?: unknown } };

function deferredReply() {
  let resolve!: (reply: Reply) => void;
  const promise = new Promise<Reply>((done) => { resolve = done; });
  return { promise, resolve };
}

let target: HTMLDivElement;
let component: ReturnType<typeof mount> | undefined;
const onBufferChange = vi.fn();
const onClose = vi.fn();
const onSave = vi.fn();
const onIdentity = vi.fn();

async function render(savedContent?: string, extra: Record<string, unknown> = {}) {
  component = mount(FileEditor, {
    target,
    props: {
      filePath: '/draft.txt', sessionId: 'owner-session',
      savedContent, savedDirty: savedContent !== undefined,
      onBufferChange, onClose, onSave, onIdentity,
      ...extra
    }
  });
  await settle();
}

async function settle() {
  flushSync();
  await tick();
  flushSync();
  await tick();
  flushSync();
}

function view() {
  const element = target.querySelector<HTMLElement>('.cm-editor');
  expect(element).not.toBeNull();
  const editor = EditorView.findFromDOM(element!);
  expect(editor).not.toBeNull();
  return editor!;
}

function edit(content: string) {
  const editor = view();
  editor.dispatch({ changes: { from: 0, to: editor.state.doc.length, insert: content } });
  flushSync();
}

function button(selector: string) {
  const element = target.querySelector<HTMLButtonElement>(selector);
  expect(element).not.toBeNull();
  return element!;
}

async function reply(pending: ReturnType<typeof deferredReply>, value: Reply) {
  pending.resolve(value);
  await pending.promise;
  await tick();
  flushSync();
}

beforeEach(() => {
  vi.clearAllMocks();
  request.mockReset();
  request.mockImplementation(() => { throw new Error('Unexpected file RPC'); });
  vi.stubGlobal('confirm', vi.fn(() => false));
  target = document.createElement('div');
  document.body.append(target);
});

afterEach(async () => {
  if (component) await unmount(component);
  component = undefined;
  target.remove();
  vi.unstubAllGlobals();
});

describe('a save asked for while the editor is busy', () => {
  const ctrlS = () => runScopeHandlers(view(), new KeyboardEvent('keydown', { key: 's', ctrlKey: true }), 'editor');
  const writes = () => request.mock.calls.filter((c) => c[0] === 'file:write').map((c) => c[1]);

  it('while a restored draft is still being checked against the disk: it is saved after that', async () => {
    const read = deferredReply();
    request.mockReturnValueOnce(read.promise).mockResolvedValueOnce({ ok: true, value: { success: true } });
    await render('my draft');
    ctrlS();
    expect(writes()).toHaveLength(0);

    await reply(read, { ok: true, value: { content: 'disk' } });
    await settle();

    expect(writes()).toEqual([expect.objectContaining({ path: '/draft.txt', content: 'my draft' })]);
    expect(target.querySelector('.modified-indicator')).toBeNull();
  });

  it('while an earlier save runs: what was typed since is saved after it', async () => {
    const first = deferredReply();
    request.mockResolvedValueOnce({ ok: true, value: { content: 'disk' } })
      .mockReturnValueOnce(first.promise).mockResolvedValueOnce({ ok: true, value: { success: true } });
    await render();
    edit('A');
    ctrlS();
    edit('B');
    ctrlS();
    edit('C, not saved');
    expect(writes()).toHaveLength(1);

    await reply(first, { ok: true, value: { success: true } });
    await settle();

    expect(writes().map((w) => w.content)).toEqual(['A', 'B']);
    expect(view().state.doc.toString()).toBe('C, not saved');
    expect(target.querySelector('.modified-indicator')).not.toBeNull();
  });

  it('creates a new file that is empty', async () => {
    const read = deferredReply();
    request.mockReturnValueOnce(read.promise).mockResolvedValueOnce({ ok: true, value: { success: true } });
    await render('');
    ctrlS();
    await reply(read, { ok: true, value: { content: '', isNew: true, version: 'absent' } });
    await settle();
    expect(writes()).toEqual([expect.objectContaining({ content: '', expectedVersion: 'absent' })]);
  });

  it('is kept when the owner reconnects and the file is read again: only the later read counts', async () => {
    const [first, second] = [deferredReply(), deferredReply()];
    request.mockReturnValueOnce(first.promise).mockReturnValueOnce(second.promise)
      .mockResolvedValue({ ok: true, value: { success: true } });
    const owner = new SvelteMap([['id', 'before']]);
    component = mount(FileEditor, {
      target,
      props: { filePath: '/draft.txt', get sessionId() { return owner.get('id'); }, savedContent: 'my draft', savedDirty: true }
    });
    await settle();
    ctrlS();
    owner.set('id', 'after');
    await settle();
    expect(request).toHaveBeenCalledTimes(2);

    await reply(first, { ok: true, value: { content: 'disk' } });
    await settle();
    expect(writes()).toEqual([]);
    await reply(second, { ok: true, value: { content: 'disk' } });
    await settle();
    expect(writes()).toEqual([expect.objectContaining({ sessionId: 'after', content: 'my draft' })]);
  });

  it('after a failed read: the save checks the file first, then writes the text it was asked for', async () => {
    const check = deferredReply();
    request.mockResolvedValueOnce({ ok: false, error: { message: 'gone' } })
      .mockReturnValueOnce(check.promise).mockResolvedValue({ ok: true, value: { success: true } });
    await render('my draft');
    ctrlS();
    edit('my draft, not saved');
    await reply(check, { ok: true, value: { content: 'disk' } });
    await settle();
    expect(writes().map((w) => w.content)).toEqual(['my draft']);
    expect(view().state.doc.toString()).toBe('my draft, not saved');
  });

  it('writes once when it is asked for again while the save itself checks the file first', async () => {
    const check = deferredReply();
    request.mockResolvedValueOnce({ ok: false, error: { message: 'gone' } })
      .mockReturnValueOnce(check.promise).mockResolvedValue({ ok: true, value: { success: true } });
    await render('my draft');
    ctrlS();
    edit('my draft, more');
    ctrlS();
    edit('my draft, more, not saved');
    await reply(check, { ok: true, value: { content: 'disk' } });
    await settle();
    expect(writes().map((w) => w.content)).toEqual(['my draft, more']);
    expect(target.querySelector('.modified-indicator')).not.toBeNull();
  });

  it('does not write over a file that changed meanwhile, also when the text was then edited to match it', async () => {
    const again = deferredReply();
    request.mockResolvedValueOnce({ ok: true, value: { content: 'one', version: 'v1' } })
      .mockResolvedValueOnce({ ok: false, error: { message: 'gone' } })
      .mockResolvedValueOnce({ ok: false, error: { message: 'gone' } })
      .mockReturnValueOnce(again.promise)
      .mockResolvedValueOnce({ ok: true, value: { content: 'theirs', version: 'v2' } });
    await render();
    edit('mine');
    ctrlS();
    await settle();
    await settle();
    button('.retry-btn').click();
    flushSync();
    ctrlS();
    edit('theirs');
    await reply(again, { ok: true, value: { content: 'theirs', version: 'v2' } });
    await settle();
    expect(writes().map((w) => w.content)).toEqual(['mine']);
    expect(view().state.doc.toString()).toBe('theirs');
  });

  it('a Save As waits for the read: only the new file is written, also by a Ctrl+S pressed meanwhile', async () => {
    const read = deferredReply();
    const saveAs = deferredReply();
    request.mockReturnValueOnce(read.promise)
      .mockResolvedValueOnce({ ok: true, value: { content: '', isNew: true, version: 'absent' } })
      .mockReturnValueOnce(saveAs.promise)
      .mockResolvedValue({ ok: true, value: { success: true, version: 'b2' } });
    await render('my draft');
    runScopeHandlers(view(), new KeyboardEvent('keydown', { key: 'S', keyCode: 83, ctrlKey: true, shiftKey: true }), 'editor');
    flushSync();
    const path = target.querySelector<HTMLInputElement>('#file-editor-save-as')!;
    path.value = '/other.txt';
    path.dispatchEvent(new Event('input', { bubbles: true }));
    flushSync();
    const submit = () => target.querySelector('.save-as-form')!.dispatchEvent(new Event('submit', { cancelable: true }));
    submit();
    flushSync();
    expect(writes()).toEqual([]);
    expect(button('.save-as-confirm').disabled).toBe(true);

    await reply(read, { ok: true, value: { content: 'disk' } });
    await settle();
    expect(button('.save-as-confirm').disabled).toBe(false);
    submit();
    await settle();
    edit('my draft, more');
    ctrlS();
    await reply(saveAs, { ok: true, value: { success: true, path: '/other.txt', version: 'b1' } });
    await settle();
    expect(writes().map((w) => [w.path, w.content, w.expectedVersion])).toEqual([
      ['/other.txt', 'my draft', 'absent'], ['/other.txt', 'my draft, more', 'b1']
    ]);
    expect(view().state.doc.toString()).toBe('my draft, more');
  });

  it('is forgotten when the read fails: a later Retry does not save by itself', async () => {
    const read = deferredReply();
    request.mockReturnValueOnce(read.promise).mockResolvedValueOnce({ ok: true, value: { content: 'disk' } });
    await render('my draft');
    ctrlS();
    await reply(read, { ok: false, error: { message: 'gone' } });
    button('.retry-btn').click();
    await settle();
    expect(writes()).toHaveLength(0);
  });
});

describe('mounted FileEditor draft recovery', () => {
  it('keeps edit B dirty and publishes B when the pending save of A succeeds', async () => {
    const save = deferredReply();
    request.mockResolvedValueOnce({ ok: true, value: { content: 'disk' } })
      .mockReturnValueOnce(save.promise);
    await render();
    edit('A');
    button('.save-btn').click();
    flushSync();
    expect(request).toHaveBeenLastCalledWith('file:write', {
      path: '/draft.txt', sessionId: 'owner-session', content: 'A'
    }, { signal: expect.any(AbortSignal) });
    expect(button('.save-btn').disabled).toBe(true);

    edit('B');
    onBufferChange.mockClear();
    await reply(save, { ok: true, value: { success: true } });

    expect(view().state.doc.toString()).toBe('B');
    expect(onBufferChange).toHaveBeenLastCalledWith('B', true);
    expect(onSave).toHaveBeenCalledWith('/draft.txt');
    expect(target.querySelector('.modified-indicator')).not.toBeNull();
    expect(button('.save-btn').disabled).toBe(false);
    // Close over unsaved B asks nothing: the shell keeps the draft for the next open (panel-close.ts).
    button('.close-btn').click();
    expect(confirm).not.toHaveBeenCalled();
    expect(onClose).toHaveBeenCalledOnce();

    // A is now the disk baseline, not B or the content read before saving.
    edit('A');
    expect(onBufferChange).toHaveBeenLastCalledWith('A', false);
    expect(target.querySelector('.modified-indicator')).toBeNull();
    expect(button('.save-btn').disabled).toBe(true);
  });

  it.each(['restored draft', ''])('retains draft %j after read failure, and closes over it without asking', async (draft) => {
    const read = deferredReply();
    request.mockReturnValueOnce(read.promise);
    await render(draft);
    // The actual editor exists before the read has answered, including for an empty draft.
    expect(view().state.doc.toString()).toBe(draft);
    await reply(read, { ok: false, error: { message: 'Cannot read file' } });

    expect(target.querySelector('.error-message')?.textContent).toBe('Cannot read file');
    expect(target.querySelector('.modified-indicator')).not.toBeNull();
    expect(button('.save-btn').disabled).toBe(false);
    expect(view().state.doc.toString()).toBe(draft);
    expect(onBufferChange).not.toHaveBeenCalled();
    button('.close-btn').click();
    expect(confirm).not.toHaveBeenCalled();
    expect(onClose).toHaveBeenCalledOnce();

    edit('draft after failure');
    expect(onBufferChange).toHaveBeenLastCalledWith('draft after failure', true);
  });

  it.each([
    ['a reply that does not confirm the write', { ok: true, value: {} } as Reply, 'did not confirm the write'],
    ['success: false', { ok: false, error: { message: 'file:write failed' } } as Reply, 'file:write failed']
  ])('shows an error, keeps the draft and keeps Save enabled on %s', async (_label, outcome, shown) => {
    request.mockResolvedValueOnce({ ok: true, value: { content: 'disk' } })
      .mockResolvedValueOnce(outcome)
      .mockResolvedValue({ ok: true, value: { content: 'disk' } });
    await render();
    edit('unsaved');
    await click('.save-btn');
    await settle();

    expect(target.querySelector('.error-message')?.textContent).toContain(shown);
    expect(view().state.doc.toString()).toBe('unsaved');
    expect(target.querySelector('.modified-indicator')).not.toBeNull();
    expect(button('.save-btn').disabled).toBe(false);
    expect(onSave).not.toHaveBeenCalled();
  });

  it('keeps current edits and the same CodeMirror instance when a read retry succeeds', async () => {
    const retry = deferredReply();
    request.mockResolvedValueOnce({ ok: false, error: { message: 'Cannot read file' } })
      .mockReturnValueOnce(retry.promise);
    await render('restored draft');
    const originalView = view();
    edit('edited before retry');
    button('.retry-btn').click();
    flushSync();
    expect(request).toHaveBeenCalledTimes(2);
    expect(request).toHaveBeenLastCalledWith('file:read', {
      path: '/draft.txt', sessionId: 'owner-session'
    }, { signal: expect.any(AbortSignal) });
    edit('edited during retry');
    onBufferChange.mockClear();
    await reply(retry, { ok: true, value: { content: 'disk after retry' } });

    expect(view()).toBe(originalView);
    expect(view().state.doc.toString()).toBe('edited during retry');
    expect(onBufferChange).toHaveBeenLastCalledWith('edited during retry', true);
    expect(target.querySelector('.editor-error')).toBeNull();
    expect(target.querySelector('.modified-indicator')).not.toBeNull();
    expect(button('.save-btn').disabled).toBe(false);
  });
});

// ---------------------------------------------------------------------------------------------
// B03 / B04 / B09: which file a save goes to, whether it is still the file that was read, and
// how it is written back.
// ---------------------------------------------------------------------------------------------

const DISK = {
  content: 'line one\nline two', isNew: false, resolvedPath: '/home/u/a/same.txt',
  version: 'sha256:v1', textEncoding: 'utf-8', newline: 'lf', mixedNewlines: false, editable: true
};

/** What a read of a path with no file says. */
const nothingThere: Reply = { ok: true, value: { content: '', isNew: true, version: 'absent' } };

function ok(value: Record<string, unknown>): Reply {
  return { ok: true, value };
}

function calls(method: string) {
  return request.mock.calls.filter(([m]) => m === method).map(([, payload]) => payload);
}

async function click(selector: string) {
  button(selector).click();
  await settle();
}

describe('FileEditor file identity (B03)', () => {
  it('pins the absolute path the daemon resolved, and saves there after the session has cd-ed away', async () => {
    request.mockResolvedValueOnce(ok(DISK)).mockResolvedValueOnce(ok({ success: true, path: DISK.resolvedPath, version: 'sha256:v2' }));
    await render(undefined, { filePath: 'same.txt' });

    expect(calls('file:read')[0]).toEqual({ path: 'same.txt', sessionId: 'owner-session' });
    expect(onIdentity).toHaveBeenLastCalledWith(expect.objectContaining({
      resolvedPath: '/home/u/a/same.txt', baseVersion: 'sha256:v1'
    }));
    expect(target.querySelector('.file-path-full')?.textContent).toBe('/home/u/a/same.txt');

    // Whatever the session's cwd is now, the save names the file that was opened.
    edit('edited');
    await click('.save-btn');

    expect(calls('file:write')[0]).toEqual({
      path: '/home/u/a/same.txt', content: 'edited', sessionId: 'owner-session',
      expectedVersion: 'sha256:v1', textEncoding: 'utf-8', newline: 'lf'
    });
    expect(onIdentity).toHaveBeenLastCalledWith(expect.objectContaining({ baseVersion: 'sha256:v2' }));
    expect(onSave).toHaveBeenCalledWith('/home/u/a/same.txt');
  });

  it('a restored or remounted draft reads and saves its pinned path, never the relative one', async () => {
    request.mockResolvedValueOnce(ok(DISK)).mockResolvedValueOnce(ok({ success: true, path: DISK.resolvedPath, version: 'sha256:v2' }));
    await render('my draft', {
      filePath: 'same.txt',
      identity: { resolvedPath: '/home/u/a/same.txt', baseVersion: 'sha256:v1', textEncoding: 'utf-8', newline: 'lf' }
    });

    expect(calls('file:read')[0]).toEqual({ path: '/home/u/a/same.txt', sessionId: 'owner-session' });
    expect(target.querySelector('.editor-conflict')).toBeNull();
    await click('.save-btn');
    expect(calls('file:write')[0]).toMatchObject({ path: '/home/u/a/same.txt', expectedVersion: 'sha256:v1', content: 'my draft' });
  });
});

describe('FileEditor external-change protection (B04)', () => {
  it('an agent wrote the file: the save conflicts, the draft is kept, and nothing is overwritten implicitly', async () => {
    request.mockResolvedValueOnce(ok(DISK))
      .mockResolvedValueOnce(ok({ conflict: { reason: 'modified', currentVersion: 'sha256:agent' }, path: DISK.resolvedPath }));
    await render(undefined, { filePath: '/home/u/a/same.txt' });
    edit('my edit');
    await click('.save-btn');

    expect(target.querySelector('.editor-conflict')?.getAttribute('data-reason')).toBe('modified');
    expect(view().state.doc.toString()).toBe('my edit');
    expect(target.querySelector('.modified-indicator')).not.toBeNull();
    expect(button('.save-btn').disabled).toBe(true);
    expect(onSave).not.toHaveBeenCalled();
    expect(target.querySelector('.editor-error')).toBeNull();
  });

  it('Compare reads the disk copy and shows it beside the draft; Overwrite replaces exactly that version', async () => {
    request.mockResolvedValueOnce(ok(DISK))
      .mockResolvedValueOnce(ok({ conflict: { reason: 'modified', currentVersion: 'sha256:agent' } }))
      .mockResolvedValueOnce(ok({ ...DISK, content: 'line one\nagent line', version: 'sha256:agent' }))
      .mockResolvedValueOnce(ok({ success: true, path: DISK.resolvedPath, version: 'sha256:mine' }));
    await render(undefined, { filePath: '/home/u/a/same.txt' });
    edit('line one\nmy line');
    await click('.save-btn');

    await click('.conflict-compare');
    const shown = [...target.querySelectorAll('.diff-line')].map((l) => [['diff-same', 'diff-disk', 'diff-draft'].find((c) => l.classList.contains(c)), l.textContent?.trim()]);
    expect(shown).toEqual([
      ['diff-same', 'line one'],
      ['diff-disk', '− agent line'],
      ['diff-draft', '+ my line']
    ]);

    await click('.conflict-overwrite');
    expect(calls('file:write')[1]).toMatchObject({ content: 'line one\nmy line', expectedVersion: 'sha256:agent' });
    expect(target.querySelector('.editor-conflict')).toBeNull();
    expect(target.querySelector('.modified-indicator')).toBeNull();
    expect(onSave).toHaveBeenCalledOnce();
  });

  it('Discard & reload replaces the draft with the disk copy and its version', async () => {
    request.mockResolvedValueOnce(ok(DISK))
      .mockResolvedValueOnce(ok({ conflict: { reason: 'modified', currentVersion: 'sha256:agent' } }))
      .mockResolvedValueOnce(ok({ ...DISK, content: 'agent version', version: 'sha256:agent' }))
      .mockResolvedValueOnce(ok({ success: true, version: 'sha256:next' }));
    await render(undefined, { filePath: '/home/u/a/same.txt' });
    edit('my edit');
    await click('.save-btn');

    await click('.conflict-reload');

    expect(view().state.doc.toString()).toBe('agent version');
    expect(target.querySelector('.editor-conflict')).toBeNull();
    expect(target.querySelector('.modified-indicator')).toBeNull();
    // The next save is conditional on the version just loaded.
    edit('agent version + mine');
    await click('.save-btn');
    expect(calls('file:write')[1]).toMatchObject({ expectedVersion: 'sha256:agent' });
  });

  it('two editors on one version: the second save conflicts instead of replacing the first', async () => {
    request.mockResolvedValueOnce(ok(DISK)).mockResolvedValueOnce(ok(DISK));
    await render(undefined, { filePath: '/home/u/a/same.txt' });
    const secondTarget = document.createElement('div');
    document.body.append(secondTarget);
    const second = mount(FileEditor, {
      target: secondTarget,
      props: { filePath: '/home/u/a/same.txt', sessionId: 'other-session' }
    });
    await settle();
    try {
      request.mockResolvedValueOnce(ok({ success: true, version: 'sha256:first' }))
        .mockResolvedValueOnce(ok({ conflict: { reason: 'modified', currentVersion: 'sha256:first' } }));
      edit('first editor');
      await click('.save-btn');
      const secondView = EditorView.findFromDOM(secondTarget.querySelector<HTMLElement>('.cm-editor')!)!;
      secondView.dispatch({ changes: { from: 0, to: secondView.state.doc.length, insert: 'second editor' } });
      await settle();
      secondTarget.querySelector<HTMLButtonElement>('.save-btn')!.click();
      await settle();

      const writes = calls('file:write');
      expect(writes.map((w) => (w as { expectedVersion?: string }).expectedVersion)).toEqual(['sha256:v1', 'sha256:v1']);
      expect(target.querySelector('.editor-conflict')).toBeNull();
      expect(secondTarget.querySelector('.editor-conflict')?.getAttribute('data-reason')).toBe('modified');
      expect(secondView.state.doc.toString()).toBe('second editor');
    } finally {
      await unmount(second);
      secondTarget.remove();
    }
  });

  it('a file deleted since open offers Recreate (expects absence) and Save as', async () => {
    request.mockResolvedValueOnce(ok(DISK))
      .mockResolvedValueOnce(ok({ conflict: { reason: 'deleted', currentVersion: 'absent' } }))
      .mockResolvedValueOnce(ok({ success: true, version: 'sha256:recreated' }));
    await render(undefined, { filePath: '/home/u/a/same.txt' });
    edit('rescued');
    await click('.save-btn');

    expect(target.querySelector('.editor-conflict')?.getAttribute('data-reason')).toBe('deleted');
    expect(button('.conflict-overwrite').textContent?.trim()).toBe('Recreate file');
    expect(button('.conflict-reload').disabled).toBe(true);

    await click('.conflict-overwrite');
    expect(calls('file:write')[1]).toMatchObject({ path: '/home/u/a/same.txt', expectedVersion: 'absent', content: 'rescued' });
    expect(target.querySelector('.editor-conflict')).toBeNull();
  });

  it('Save as writes a NEW file, refuses one that exists, and re-pins to the new path', async () => {
    request.mockResolvedValueOnce(ok(DISK))
      .mockResolvedValueOnce(ok({ conflict: { reason: 'deleted', currentVersion: 'absent' } }))
      .mockResolvedValueOnce(nothingThere)
      .mockResolvedValueOnce(ok({ conflict: { reason: 'exists', currentVersion: 'sha256:taken' } }))
      .mockResolvedValueOnce(nothingThere)
      .mockResolvedValueOnce(ok({ success: true, path: '/home/u/b/rescued.txt', version: 'sha256:new' }));
    await render(undefined, { filePath: '/home/u/a/same.txt' });
    edit('rescued');
    await click('.save-btn');
    await click('.conflict-save-as');

    const input = target.querySelector<HTMLInputElement>('.save-as-input')!;
    expect(input.value).toBe('/home/u/a/same.txt');
    input.value = '/home/u/b/taken.txt';
    input.dispatchEvent(new Event('input'));
    await settle();
    await click('.save-as-confirm');
    expect(calls('file:write')[1]).toMatchObject({ path: '/home/u/b/taken.txt', expectedVersion: 'absent' });
    expect(target.querySelector('.save-as-error')?.textContent).toContain('already exists');

    input.value = 'rescued.txt';
    input.dispatchEvent(new Event('input'));
    await settle();
    await click('.save-as-confirm');

    expect(onIdentity).toHaveBeenLastCalledWith(expect.objectContaining({
      resolvedPath: '/home/u/b/rescued.txt', baseVersion: 'sha256:new', savedAs: true
    }));
    expect(target.querySelector('.file-path-full')?.textContent).toBe('/home/u/b/rescued.txt');
    expect(target.querySelector('.editor-conflict')).toBeNull();
    expect(target.querySelector('.save-as-form')).toBeNull();

    const download = vi.spyOn(transferStore, 'run').mockResolvedValue({ ok: false, error: 'cancelled' } as never);
    await click('[data-testid="editor-save-local"]');
    expect(download).toHaveBeenCalledWith('transfer:download', expect.objectContaining({ path: '/home/u/b/rescued.txt' }));
    download.mockRestore();
  });

  it('a restored draft whose file changed while away is held for a choice the moment it loads', async () => {
    request.mockResolvedValueOnce(ok({ ...DISK, content: 'changed while away', version: 'sha256:v9' }));
    await render('my draft', {
      identity: { resolvedPath: '/draft.txt', baseVersion: 'sha256:v1', textEncoding: 'utf-8', newline: 'lf' }
    });

    expect(target.querySelector('.editor-conflict')?.getAttribute('data-reason')).toBe('modified');
    expect(view().state.doc.toString()).toBe('my draft');
    expect(button('.save-btn').disabled).toBe(true);
    // The baseline stays where the draft was made until the user decides.
    expect(onIdentity).toHaveBeenLastCalledWith(expect.objectContaining({ baseVersion: 'sha256:v1' }));
    // Compare needs no second read: the load brought the disk copy.
    await click('.conflict-compare');
    expect(calls('file:read')).toHaveLength(1);
    expect(target.querySelector('.editor-compare')?.textContent).toContain('changed while away');
  });

  it('a legacy draft (kept with no baseline) is not saved without an explicit target', async () => {
    request.mockResolvedValueOnce(ok(DISK))
      .mockResolvedValueOnce(ok({ success: true, version: 'sha256:v2' }));
    await render('legacy draft', { filePath: 'same.txt' });

    expect(target.querySelector('.editor-conflict')?.getAttribute('data-reason')).toBe('unverified');
    expect(button('.save-btn').disabled).toBe(true);
    expect(button('.conflict-overwrite').textContent?.trim()).toBe('Save to /home/u/a/same.txt');

    await click('.conflict-overwrite');
    expect(calls('file:write')[0]).toMatchObject({
      path: '/home/u/a/same.txt', content: 'legacy draft', expectedVersion: 'sha256:v1'
    });
  });

  it('a draft whose read failed is checked against the disk before its first save', async () => {
    request.mockResolvedValueOnce({ ok: false, error: { message: 'Cannot read file' } })
      .mockResolvedValueOnce(ok({ ...DISK, resolvedPath: '/draft.txt', version: 'sha256:other' }));
    await render('restored draft', {
      identity: { resolvedPath: '/draft.txt', baseVersion: 'sha256:v1', textEncoding: 'utf-8', newline: 'lf' }
    });
    expect(target.querySelector('.error-message')?.textContent).toBe('Cannot read file');

    await click('.save-btn');

    expect(calls('file:write')).toHaveLength(0);
    expect(calls('file:read')).toHaveLength(2);
    expect(target.querySelector('.editor-conflict')?.getAttribute('data-reason')).toBe('modified');
  });
});

describe('a save whose answer is lost', () => {
  const lost: Reply = { ok: false, error: { code: 'disconnected', message: 'the connection dropped' } };
  const mine = { ...DISK, content: 'mine', version: 'sha256:mine' };
  const file = { filePath: DISK.resolvedPath };
  const errorText = () => target.querySelector('.error-message')?.textContent;
  const unsaved = () => target.querySelector('.modified-indicator') !== null;
  const linkReturns = async () => {
    for (const listener of linkListeners) listener({ status: 'connected', reconnected: true });
    await settle();
  };

  /** The file is open and `mine` was sent; the host's answer to it is lost. The read after it is held. */
  async function loseTheAnswer() {
    const [write, check] = [deferredReply(), deferredReply()];
    request.mockResolvedValueOnce(ok(DISK)).mockReturnValueOnce(write.promise).mockReturnValueOnce(check.promise);
    await render(undefined, file);
    edit('mine');
    await click('.save-btn');
    await reply(write, lost);
    await settle();
    return check;
  }

  it('is saved when the file has the text that was sent, and the next save builds on it', async () => {
    const check = await loseTheAnswer();
    expect(calls('file:read')[1]).toMatchObject({ path: DISK.resolvedPath });
    expect(unsaved()).toBe(true);
    await reply(check, ok(mine));
    await settle();

    expect(unsaved()).toBe(false);
    expect(errorText()).toBeUndefined();
    expect(onBufferChange).toHaveBeenLastCalledWith('mine', false);
    expect(onIdentity).toHaveBeenLastCalledWith(expect.objectContaining({ baseVersion: 'sha256:mine' }));
    expect(onSave).toHaveBeenCalledOnce();

    request.mockResolvedValueOnce(ok({ success: true, version: 'sha256:v3' }));
    edit('mine, more');
    await click('.save-btn');
    expect(calls('file:write')[1]).toMatchObject({ content: 'mine, more', expectedVersion: 'sha256:mine' });
  });

  it('compares the text, not its line endings', async () => {
    const write = deferredReply();
    request.mockResolvedValueOnce(ok({ ...DISK, content: 'a\r\nb', newline: 'crlf' })).mockReturnValueOnce(write.promise)
      .mockResolvedValueOnce(ok({ ...DISK, content: 'a\r\nmine', newline: 'crlf', version: 'sha256:mine' }));
    await render(undefined, file);
    edit('a\nmine');
    await click('.save-btn');
    await reply(write, lost);
    await settle();
    expect(unsaved()).toBe(false);
  });

  it('what was typed since stays unsaved, and a Ctrl+S pressed meanwhile is written on top', async () => {
    const check = await loseTheAnswer();
    edit('mine, more');
    runScopeHandlers(view(), new KeyboardEvent('keydown', { key: 's', ctrlKey: true }), 'editor');
    edit('mine, more, not saved');
    expect(calls('file:write')).toHaveLength(1);
    request.mockResolvedValueOnce(ok({ success: true, version: 'sha256:v3' }));
    await reply(check, ok(mine));
    await settle();

    expect(calls('file:write')[1]).toMatchObject({ content: 'mine, more', expectedVersion: 'sha256:mine' });
    expect(view().state.doc.toString()).toBe('mine, more, not saved');
    expect(unsaved()).toBe(true);
  });

  it('is not saved when the file has another text: the next save still meets the conflict', async () => {
    const check = await loseTheAnswer();
    await reply(check, ok({ ...DISK, content: 'theirs', version: 'sha256:theirs' }));
    await settle();
    expect(errorText()).toBe('the connection dropped');
    expect(unsaved()).toBe(true);

    request.mockResolvedValueOnce(ok({ conflict: { reason: 'modified', currentVersion: 'sha256:theirs' } }));
    await click('.save-btn');
    expect(calls('file:write')[1]).toMatchObject({ content: 'mine', expectedVersion: 'sha256:v1' });
    expect(target.querySelector('.editor-conflict')?.getAttribute('data-reason')).toBe('modified');
  });

  it('a file still as it was is read once more before the next save: the write may have arrived since', async () => {
    const check = await loseTheAnswer();
    await reply(check, ok(DISK));
    await settle();
    expect(errorText()).toBe('the connection dropped');

    request.mockResolvedValueOnce(ok(mine));
    await click('.save-btn');
    expect(calls('file:write')).toHaveLength(1);
    expect(unsaved()).toBe(false);
  });

  it('is checked when the link returns, if the file could not be read before', async () => {
    const check = await loseTheAnswer();
    await reply(check, lost);
    await settle();
    expect(errorText()).toBe('the connection dropped');

    request.mockResolvedValueOnce(ok(mine));
    await linkReturns();
    expect(unsaved()).toBe(false);
    expect(errorText()).toBeUndefined();

    await linkReturns();
    expect(calls('file:read')).toHaveLength(3);
  });

  it('nothing is written while the file still cannot be read', async () => {
    const check = await loseTheAnswer();
    await reply(check, lost);
    await settle();
    request.mockResolvedValueOnce({ ok: false, error: { message: 'still away' } });
    await click('.save-btn');
    expect(errorText()).toBe('still away');
    expect(calls('file:write')).toHaveLength(1);
  });

  it('Retry, after more typing, does not ask about the text this editor wrote', async () => {
    const check = await loseTheAnswer();
    await reply(check, lost);
    await settle();
    edit('mine, more');
    request.mockResolvedValueOnce({ ok: false, error: { message: 'still away' } });
    await click('.retry-btn');
    expect(errorText()).toBe('still away');
    expect(calls('file:read')).toHaveLength(3);
    request.mockResolvedValueOnce(ok(mine));
    await click('.retry-btn');
    expect(target.querySelector('.editor-conflict')).toBeNull();
    expect(onIdentity).toHaveBeenLastCalledWith(expect.objectContaining({ baseVersion: 'sha256:mine' }));
    expect(unsaved()).toBe(true);
  });

  const ctrlS = () => runScopeHandlers(view(), new KeyboardEvent('keydown', { key: 's', ctrlKey: true }), 'editor');

  it('a save said to have failed is not written later, when the link returns', async () => {
    const check = await loseTheAnswer();
    await reply(check, lost);
    await settle();
    edit('abandoned');
    request.mockResolvedValueOnce(lost);
    ctrlS();
    await settle();
    edit('mine');
    request.mockResolvedValueOnce(ok(mine));
    await linkReturns();
    expect(calls('file:write')).toHaveLength(1);
    expect(unsaved()).toBe(false);
  });

  it.each([['the link returned', linkReturns], ['Retry', () => click('.retry-btn')]])(
    'a Ctrl+S while the file is read again after %s is a save of its own when nothing was written', async (_label, again) => {
      const check = await loseTheAnswer();
      await reply(check, lost);
      await settle();
      const second = deferredReply();
      request.mockReturnValueOnce(second.promise).mockResolvedValueOnce(ok({ success: true, version: 'sha256:v2' }));
      await again();
      edit('mine, more');
      ctrlS();
      await reply(second, ok(DISK));
      await settle();
      expect(calls('file:write')[1]).toMatchObject({ content: 'mine, more', expectedVersion: 'sha256:v1' });
      expect(unsaved()).toBe(false);
    });

  it('a first write that arrives before the second one is no conflict: the second goes on top', async () => {
    const check = await loseTheAnswer();
    await reply(check, ok(DISK));
    await settle();
    edit('mine, more');
    request.mockResolvedValueOnce(ok(DISK))
      .mockResolvedValueOnce(ok({ conflict: { reason: 'modified', currentVersion: 'sha256:mine' } }))
      .mockResolvedValueOnce(ok(mine))
      .mockResolvedValueOnce(ok({ success: true, version: 'sha256:v3' }));
    await click('.save-btn');
    await settle();
    expect(target.querySelector('.editor-conflict')).toBeNull();
    expect(calls('file:write')[2]).toMatchObject({ content: 'mine, more', expectedVersion: 'sha256:mine' });
    expect(unsaved()).toBe(false);
  });

  it('the first of two saves without an answer is still known as this editor\'s own', async () => {
    const check = await loseTheAnswer();
    await reply(check, ok(DISK));
    await settle();
    edit('mine, more');
    request.mockResolvedValueOnce(ok(DISK)).mockResolvedValueOnce(lost).mockResolvedValueOnce(ok(mine))
      .mockResolvedValueOnce(ok({ success: true, version: 'sha256:v3' }));
    await click('.save-btn');
    await settle();
    expect(calls('file:write')[2]).toMatchObject({ content: 'mine, more', expectedVersion: 'sha256:mine' });
    expect(unsaved()).toBe(false);
  });

  it('a second save refused, and the file not readable after it: the read failure is shown, no question asked', async () => {
    const check = await loseTheAnswer();
    await reply(check, ok(DISK));
    await settle();
    edit('mine, more');
    request.mockResolvedValueOnce(ok(DISK))
      .mockResolvedValueOnce(ok({ conflict: { reason: 'modified', currentVersion: 'sha256:mine' } }))
      .mockResolvedValueOnce({ ok: false, error: { message: 'still away' } });
    await click('.save-btn');
    await settle();
    expect(target.querySelector('.editor-conflict')).toBeNull();
    expect(errorText()).toBe('still away');
    expect(unsaved()).toBe(true);

    // The save is still known as unanswered: Retry finds this editor's own text.
    request.mockResolvedValueOnce(ok(mine));
    await click('.retry-btn');
    expect(target.querySelector('.editor-conflict')).toBeNull();
    expect(onIdentity).toHaveBeenLastCalledWith(expect.objectContaining({ baseVersion: 'sha256:mine' }));
    expect(calls('file:write')).toHaveLength(2);
  });

  it('is not looked for when it never left this window', async () => {
    request.mockResolvedValueOnce(ok(DISK))
      .mockResolvedValueOnce({ ok: false, error: { message: 'not sent', payload: { code: 'link-down' } } });
    await render(undefined, file);
    edit('mine');
    await click('.save-btn');
    expect(errorText()).toBe('not sent');
    expect(calls('file:read')).toHaveLength(1);
  });

  describe('Save as', () => {
    const copy = { ...mine, resolvedPath: '/home/u/b/copy.txt' };

    /** The draft `mine` is open and the form names the copy; nothing was sent for it yet. */
    async function nameTheCopy(path = copy.resolvedPath) {
      runScopeHandlers(view(), new KeyboardEvent('keydown', { key: 'S', code: 'KeyS', keyCode: 83, ctrlKey: true, shiftKey: true }), 'editor');
      await settle();
      const input = target.querySelector<HTMLInputElement>('.save-as-input')!;
      input.value = path;
      input.dispatchEvent(new Event('input'));
      await settle();
    }

    async function openTheDraft() {
      request.mockResolvedValueOnce(ok(DISK));
      await render(undefined, file);
      edit('mine');
    }

    async function loseTheCopy(check: Reply) {
      await openTheDraft();
      await nameTheCopy();
      // Answered by what is asked, not in order: the write is lost, a look before it finds nothing, one after it `check`.
      const unexpected = request.getMockImplementation()!;
      request.mockImplementation(async (method: string) =>
        method === 'file:write' ? lost : calls('file:write').length === 0 ? nothingThere : check);
      await click('.save-as-confirm');
      await settle();
      request.mockImplementation(unexpected);
    }

    const saveAsError = () => target.querySelector('.save-as-error')?.textContent;
    const writtenPaths = () => calls('file:write').map((w) => w.path);
    const onTheOldFile = () => {
      expect(target.querySelector('.file-path-full')?.textContent).toBe(DISK.resolvedPath);
      expect(target.querySelector('.save-as-form')).toBeNull();
      expect(errorText()).toBeUndefined();
    };

    const onTheCopy = () => {
      expect(onIdentity).toHaveBeenLastCalledWith(expect.objectContaining({
        resolvedPath: copy.resolvedPath, baseVersion: 'sha256:mine', savedAs: true
      }));
      expect(target.querySelector('.save-as-form')).toBeNull();
      expect(unsaved()).toBe(false);
    };

    it('looks at the new path, and the editor moves there', async () => {
      await loseTheCopy(ok(copy));
      expect(calls('file:read').at(-1)).toMatchObject({ path: copy.resolvedPath });
      onTheCopy();
    });

    it('stays on the old file when nothing is there', async () => {
      await loseTheCopy(ok({ ...copy, content: '', isNew: true, version: 'absent' }));
      expect(target.querySelector('.save-as-error')?.textContent).toBe('the connection dropped');
      expect(target.querySelector('.file-path-full')?.textContent).toBe(DISK.resolvedPath);
      expect(unsaved()).toBe(true);
    });

    it('cancelled, leaves the editor and its next save on the old file', async () => {
      await loseTheCopy(lost);
      await click('.save-as-cancel');
      const reads = calls('file:read').length;
      await linkReturns();
      expect(calls('file:read')).toHaveLength(reads);
      request.mockResolvedValueOnce(ok({ success: true, version: 'sha256:v2' }));
      await click('.save-btn');
      expect(calls('file:write')[1]).toMatchObject({ path: DISK.resolvedPath, expectedVersion: 'sha256:v1' });
    });

    it('pressed again, does not refuse the file this editor wrote', async () => {
      await loseTheCopy(lost);
      request.mockResolvedValueOnce(ok(copy));
      await click('.save-as-confirm');
      expect(calls('file:write')).toHaveLength(1);
      onTheCopy();
    });

    it.each([
      ['nothing is there', nothingThere],
      ['the copy is there', ok(copy)],
      ['it cannot be read', lost]
    ])('cancelled while the new path is read again, writes nothing: %s', async (_label, found) => {
      await loseTheCopy(lost);
      const again = deferredReply();
      request.mockReturnValueOnce(again.promise);
      await click('.save-as-confirm');
      await click('.save-as-cancel');
      await reply(again, found);
      await settle();
      expect(writtenPaths()).toEqual([copy.resolvedPath]);
      expect(unsaved()).toBe(true);
      expect(target.querySelector('.save-as-form')).toBeNull();
      expect(target.querySelector('.file-path-full')?.textContent).toBe(DISK.resolvedPath);
    });

    it('a Ctrl+S after that Cancel still saves the open file, with the text it was pressed on', async () => {
      await loseTheCopy(lost);
      const again = deferredReply();
      request.mockReturnValueOnce(again.promise).mockResolvedValueOnce(ok({ success: true, version: 'sha256:v2' }));
      await click('.save-as-confirm');
      await click('.save-as-cancel');
      edit('mine, more');
      ctrlS();
      edit('mine, more, not saved');
      await reply(again, nothingThere);
      await settle();
      expect(calls('file:write')).toHaveLength(2);
      expect(calls('file:write')[1]).toMatchObject({
        path: DISK.resolvedPath, content: 'mine, more', expectedVersion: 'sha256:v1'
      });
      onTheOldFile();
      expect(unsaved()).toBe(true);
    });

    it('a Ctrl+S after a Cancel during the check of a returned link saves the open file', async () => {
      await loseTheCopy(lost);
      const again = deferredReply();
      request.mockReturnValueOnce(again.promise).mockResolvedValueOnce(ok({ success: true, version: 'sha256:v2' }));
      await linkReturns();
      await click('.save-as-cancel');
      ctrlS();
      await reply(again, nothingThere);
      await settle();
      expect(writtenPaths()).toEqual([copy.resolvedPath, DISK.resolvedPath]);
      onTheOldFile();
      expect(unsaved()).toBe(false);
    });

    it('cancelled while the path is looked at first, writes nothing, also when the form is open again', async () => {
      await openTheDraft();
      await nameTheCopy();
      const look = deferredReply();
      request.mockReturnValueOnce(look.promise);
      await click('.save-as-confirm');
      await click('.save-as-cancel');
      await nameTheCopy('/home/u/b/other.txt');
      await reply(look, nothingThere);
      await settle();
      expect(calls('file:write')).toHaveLength(0);
      expect(target.querySelector('.save-as-form')).not.toBeNull();
      expect(saveAsError()).toBeUndefined();
      expect(button('.save-as-confirm').disabled).toBe(false);
    });

    it('cancelled while the write is on its way, the editor and a Ctrl+S stay on the old file', async () => {
      await openTheDraft();
      await nameTheCopy();
      const write = deferredReply();
      request.mockResolvedValueOnce(nothingThere).mockReturnValueOnce(write.promise)
        .mockResolvedValueOnce(ok({ success: true, version: 'sha256:v2' }));
      await click('.save-as-confirm');
      await settle();
      await click('.save-as-cancel');
      ctrlS();
      await reply(write, ok({ success: true, path: copy.resolvedPath, version: 'sha256:mine' }));
      await settle();
      expect(calls('file:write')[1]).toMatchObject({ path: DISK.resolvedPath, expectedVersion: 'sha256:v1' });
      expect(calls('file:write')).toHaveLength(2);
      onTheOldFile();
      expect(unsaved()).toBe(false);
    });

    it('over the open file, cancelled while its own unanswered save is looked for, writes nothing on top', async () => {
      const check = await loseTheAnswer();
      await reply(check, lost);
      await settle();
      edit('mine, more');
      await nameTheCopy(DISK.resolvedPath);
      const again = deferredReply();
      request.mockReturnValueOnce(again.promise);
      await click('.save-as-confirm');
      await click('.save-as-cancel');
      await reply(again, ok(mine));
      await settle();
      expect(calls('file:write')).toHaveLength(1);
      expect(onIdentity).toHaveBeenLastCalledWith(expect.objectContaining({ baseVersion: 'sha256:mine' }));
      expect(unsaved()).toBe(true);
    });

    it('refuses a file that is already there, also one with the same text: nothing is sent', async () => {
      await openTheDraft();
      await nameTheCopy();
      request.mockResolvedValueOnce(ok(copy));
      await click('.save-as-confirm');
      await settle();
      expect(calls('file:write')).toHaveLength(0);
      expect(saveAsError()).toContain('already exists');
      expect(target.querySelector('.file-path-full')?.textContent).toBe(DISK.resolvedPath);
      expect(unsaved()).toBe(true);
    });

    it('sends nothing when the path cannot be looked at', async () => {
      await openTheDraft();
      await nameTheCopy();
      request.mockResolvedValueOnce({ ok: false, error: { message: 'still away' } });
      await click('.save-as-confirm');
      await settle();
      expect(calls('file:write')).toHaveLength(0);
      expect(saveAsError()).toBe('still away');
    });

    it('pressed again and refused, with the path not readable after it: says so, and the next press looks again', async () => {
      await loseTheCopy(nothingThere);
      request.mockResolvedValueOnce(nothingThere)
        .mockResolvedValueOnce(ok({ conflict: { reason: 'exists', currentVersion: 'sha256:mine' } }))
        .mockResolvedValueOnce({ ok: false, error: { message: 'still away' } });
      await click('.save-as-confirm');
      await settle();
      expect(saveAsError()).toBe('still away');
      request.mockResolvedValueOnce(ok(copy));
      await click('.save-as-confirm');
      expect(calls('file:write')).toHaveLength(2);
      onTheCopy();
    });
  });

  it('a draft kept over a reload is clean when the file has it, in the line endings of the file', async () => {
    request.mockResolvedValueOnce(ok({ ...DISK, content: 'a\r\nmine', newline: 'crlf', version: 'sha256:mine' }));
    await render('a\nmine', { ...file, identity: { resolvedPath: DISK.resolvedPath, baseVersion: 'sha256:v1', textEncoding: 'utf-8', newline: 'crlf' } });
    expect(target.querySelector('.editor-conflict')).toBeNull();
    expect(unsaved()).toBe(false);
  });
});

describe('a file whose host is not connected', () => {
  // The backend takes "no session" as this computer, so a request without one opens the same path here.
  it('Save as and saving the file on disk to this computer send nothing, and keep the draft', async () => {
    await render('my draft', { sessionId: null });
    expect(target.querySelector('.error-message')?.textContent).toContain('not connected');

    view().focus();
    runScopeHandlers(view(), new KeyboardEvent('keydown', { key: 'S', code: 'KeyS', keyCode: 83, ctrlKey: true, shiftKey: true }), 'editor');
    await settle();
    await click('.save-as-confirm');
    expect(target.querySelector('.save-as-error')?.textContent).toContain('not connected');

    await click('[data-testid="editor-save-local"]');
    document.querySelector<HTMLElement>('[data-testid="editor-save-local-disk"]')!.click();
    await settle();
    expect(request).not.toHaveBeenCalled();
    expect(view().state.doc.toString()).toBe('my draft');
  });
});

describe('FileEditor encodings (B09)', () => {
  it('shows the encoding and line endings, and saves back in them', async () => {
    request.mockResolvedValueOnce(ok({ ...DISK, textEncoding: 'utf-16le', newline: 'crlf' }))
      .mockResolvedValueOnce(ok({ success: true, version: 'sha256:v2' }));
    await render(undefined, { filePath: '/home/u/a/script.ps1' });

    expect(target.querySelector('.encoding-indicator')?.textContent).toBe('UTF-16 LE · CRLF');
    edit('Write-Host "✓"\n');
    await click('.save-btn');
    expect(calls('file:write')[0]).toMatchObject({ textEncoding: 'utf-16le', newline: 'crlf' });
  });

  it('names mixed line endings and the convention a save will normalise to', async () => {
    request.mockResolvedValueOnce(ok({ ...DISK, textEncoding: 'utf-8-bom', newline: 'crlf', mixedNewlines: true }));
    await render(undefined, { filePath: '/home/u/a/mixed.txt' });
    expect(target.querySelector('.encoding-indicator')?.textContent)
      .toBe('UTF-8 with BOM · mixed line endings (saves as CRLF)');
  });

  it('opens a binary file read-only with the reason, and never offers to save it', async () => {
    request.mockResolvedValueOnce(ok({
      ...DISK, content: '\u007fELF�', editable: false,
      unsupportedReason: 'it looks like a binary file (it contains NUL bytes)'
    }));
    await render(undefined, { filePath: '/usr/bin/ls' });

    expect(view().state.readOnly).toBe(true);
    expect(target.querySelector('.editor-readonly')?.textContent).toContain('binary file');
    expect(target.querySelector('.readonly-badge')).not.toBeNull();
    // A programmatic change cannot happen through the UI; even forced, Save stays off.
    edit('tampered');
    expect(button('.save-btn').disabled).toBe(true);
    view().dispatch({ changes: { from: 0, insert: 'x' } });
    await settle();
    expect(calls('file:write')).toHaveLength(0);
  });
});

describe('Escape', () => {
  function escape() {
    const handled = runScopeHandlers(view(), new KeyboardEvent('keydown', { key: 'Escape' }), 'editor');
    flushSync();
    return handled;
  }

  async function renderClean() {
    request.mockResolvedValueOnce({ ok: true, value: { content: 'disk' } });
    await render();
  }

  it('closes a clean editor without asking', async () => {
    await renderClean();
    expect(escape()).toBe(true);
    expect(confirm).not.toHaveBeenCalled();
    expect(onClose).toHaveBeenCalledOnce();
  });

  it('closes over unsaved changes in one press, asking nothing: the draft is kept, not lost', async () => {
    await renderClean();
    edit('changed');
    expect(onBufferChange).toHaveBeenLastCalledWith('changed', true);
    escape();
    expect(confirm).not.toHaveBeenCalled();
    expect(onClose).toHaveBeenCalledOnce();
    expect(button('.close-btn').hasAttribute('data-panel-close')).toBe(true);
  });

  it('closes the search panel first, and only the next Escape reaches the editor', async () => {
    await renderClean();
    openSearchPanel(view());
    flushSync();
    expect(searchPanelOpen(view().state)).toBe(true);
    // The panel's own input has focus once open; send Escape from it as a user would.
    const input = target.querySelector<HTMLInputElement>('.cm-search input');
    expect(input).not.toBeNull();
    input!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    flushSync();
    expect(searchPanelOpen(view().state)).toBe(false);
    expect(onClose).not.toHaveBeenCalled();
    escape();
    expect(onClose).toHaveBeenCalledOnce();
  });
});
