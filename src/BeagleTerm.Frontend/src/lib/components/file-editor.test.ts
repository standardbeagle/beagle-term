// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { flushSync, mount, tick, unmount } from 'svelte';
import { EditorView } from '@codemirror/view';
import FileEditor from './FileEditor.svelte';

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

const { request, unsubscribeTheme } = vi.hoisted(() => ({
  request: vi.fn(),
  unsubscribeTheme: vi.fn()
}));
vi.mock('$lib/stores/rpc', () => ({ tryRequest: request }));
vi.mock('$lib/theme/theme.svelte', () => ({
  themeStore: { current: {}, onChange: () => unsubscribeTheme }
}));
vi.mock('$lib/theme/codemirror-theme', () => ({ editorThemeFor: () => [] }));

type Reply = { ok: true; value: { content?: string; success?: boolean } }
  | { ok: false; error: { message: string } };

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

async function render(savedContent?: string) {
  component = mount(FileEditor, {
    target,
    props: {
      filePath: '/draft.txt', sessionId: 'owner-session',
      savedContent, savedDirty: savedContent !== undefined,
      onBufferChange, onClose, onSave
    }
  });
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
    button('.close-btn').click();
    expect(confirm).toHaveBeenCalledOnce();
    expect(onClose).not.toHaveBeenCalled();

    // A is now the disk baseline, not B or the content read before saving.
    edit('A');
    expect(onBufferChange).toHaveBeenLastCalledWith('A', false);
    expect(target.querySelector('.modified-indicator')).toBeNull();
    expect(button('.save-btn').disabled).toBe(true);
  });

  it.each(['restored draft', ''])('retains draft %j after read failure and refuses close when confirmation is declined', async (draft) => {
    const read = deferredReply();
    request.mockReturnValueOnce(read.promise);
    await render(draft);
    // The actual editor exists before the read has answered, including for an empty draft.
    expect(view().state.doc.toString()).toBe(draft);
    await reply(read, { ok: false, error: { message: 'Cannot read file' } });

    expect(target.querySelector('.error-message')?.textContent).toBe('Cannot read file');
    expect(target.querySelector('.modified-indicator')).not.toBeNull();
    expect(button('.save-btn').disabled).toBe(false);
    button('.close-btn').click();
    expect(confirm).toHaveBeenCalledWith('You have unsaved changes. Close anyway?');
    expect(onClose).not.toHaveBeenCalled();
    expect(view().state.doc.toString()).toBe(draft);
    expect(onBufferChange).not.toHaveBeenCalled();

    edit('draft after failure');
    expect(onBufferChange).toHaveBeenLastCalledWith('draft after failure', true);
  });

  it.each([
    ['a reply that does not confirm the write', { ok: true, value: {} } as Reply, 'did not confirm the write'],
    ['success: false', { ok: false, error: { message: 'file:write failed' } } as Reply, 'file:write failed']
  ])('shows an error, keeps the draft and keeps Save enabled on %s', async (_label, outcome, shown) => {
    request.mockResolvedValueOnce({ ok: true, value: { content: 'disk' } })
      .mockResolvedValueOnce(outcome);
    await render();
    edit('unsaved');
    button('.save-btn').click();
    await tick();
    flushSync();
    await tick();
    flushSync();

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
