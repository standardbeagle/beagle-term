// @vitest-environment happy-dom
/** The list of the files a chat changed, in the real chats, over the record their host keeps. */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { tryRequest } = vi.hoisted(() => ({ tryRequest: vi.fn() }));
vi.mock('$lib/stores/rpc', async (original) => ({ ...(await original<typeof import('$lib/stores/rpc')>()), tryRequest }));
vi.mock('$lib/stores/messages', () => ({
  send: () => {}, on: () => () => {}, getConnectionStatus: () => 'connected', onConnectionChange: () => () => {}, discardQueued: () => {}
}));
// No xterm in unit tests (AGENTS.md): an agent terminal's block attaches one.
vi.mock('../InlinePtyTerminal.svelte', () => ({ default: () => {} }));

import { mount, tick, unmount } from 'svelte';
import { createAiChatSession } from '$lib/stores/ai-chat.svelte';
import AcpChat from '../AcpChat.svelte';
import ClaudeChat from '../ClaudeChat.svelte';

const line = (o: object) => btoa(JSON.stringify(o) + '\n');
let calls = 0;
function claudeCall(name: string, input: object, detail: object = {}): string[] {
  const id = `t${++calls}`;
  return [
    line({ type: 'assistant', message: { id: `m${calls}`, role: 'assistant', content: [{ type: 'tool_use', id, name, input }] } }),
    line({ type: 'user', message: { role: 'user', content: [{ type: 'tool_result', tool_use_id: id, content: 'ok' }] }, tool_use_result: detail })
  ];
}
const edit = (path: string, from: string, to: string, originalFile: string) =>
  claudeCall('Edit', { file_path: path, old_string: from, new_string: to }, { filePath: path, oldString: from, newString: to, originalFile, structuredPatch: [] });

/** The host: the record of its chat, page by page with the newest last, and its files. */
let record: string[][];
let files: Record<string, string>;
let broken: string | null;
beforeEach(() => {
  record = [];
  files = {};
  broken = null;
  tryRequest.mockReset().mockImplementation(async (type: string, payload: { before?: string; path?: string }) => {
    if (type === 'chat:history') {
      const at = payload.before ? Number(payload.before.slice(1)) : record.length - 1;
      if (broken === (payload.before ?? '')) return { ok: false, error: new Error('The link is down.') };
      return { ok: true, value: { page: { found: true, lines: record[at], before: at > 0 ? `p${at - 1}` : null } } };
    }
    if (type === 'file:read') {
      const content = files[payload.path!];
      return { ok: true, value: content === undefined ? { isNew: true, content: '' } : { content } };
    }
    return { ok: false, error: new Error('not in this test') };
  });
});

let mounted: Record<string, unknown> | null = null;
let onClose = () => {};
async function leave() {
  if (mounted) await unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
}
afterEach(leave);

async function open(chat: typeof ClaudeChat | typeof AcpChat) {
  const session = createAiChatSession();
  session.open({});
  session.sessionId = 'c1';
  session.messages = [{ id: 'u', role: 'user', content: 'Go' }];
  mounted = mount(chat as never, { target: document.body, props: { session, sessionManagerId: 'sm-1', onClose: () => onClose() } });
  await tick();
  const button = document.querySelector<HTMLButtonElement>('[data-testid="chat-changes-open"]')!;
  button.focus();
  // What Enter on a focused button does in a browser.
  button.click();
  await vi.waitFor(() => {
    expect(all('chat-changes-unknown')).toHaveLength(1);
    expect(all('change-loading')).toHaveLength(0);
  });
  return button;
}
const all = (id: string) => [...document.querySelectorAll<HTMLElement>(`[data-testid="${id}"]`)];
const shown = () => all('chat-changes-file').map((f) => ({
  path: f.dataset.path,
  size: f.querySelector('[data-testid="change-size"]')?.textContent,
  rows: [...f.querySelectorAll('.row.added, .row.removed')].map((r) => r.querySelector('.sign')!.textContent! + r.querySelector('.text')!.textContent)
}));

describe('the changes of a /claude chat', () => {
  beforeEach(() => {
    record = [
      [...edit('/w/a', 'one', 'ONE', 'one\ntwo\n'), ...edit('/w/b', 'x', 'y', 'x\n')],
      [...edit('/w/a', 'two', 'TWO', 'ONE\ntwo\n'), ...claudeCall('Bash', { command: 'make' })]
    ];
    files = { '/w/a': 'ONE\nTWO\n', '/w/b': 'y\n' };
  });

  it('are every file with its edits as one change, the same after a reload', async () => {
    await open(ClaudeChat);
    const first = shown();
    expect(first).toEqual([
      { path: '/w/a', size: '+2 −2, 4 lines changed', rows: ['−one', '−two', '+ONE', '+TWO'] },
      { path: '/w/b', size: '+1 −1, 2 lines changed', rows: ['−x', '+y'] }
    ]);
    expect(all('chat-changes-unknown')[0].textContent).toContain('This chat ran 1 command.');
    expect(all('chat-changes-gap')).toHaveLength(0);
    expect(tryRequest).toHaveBeenCalledWith('file:read', { path: '/w/a', sessionId: 'sm-1' }, expect.anything());
    await leave();
    await open(ClaudeChat);
    expect(shown()).toEqual(first);
  });

  it('show a file as it is now: changed again, or deleted', async () => {
    files = { '/w/a': 'ONE\nTWO\nby hand\n' };
    await open(ClaudeChat);
    const [a, b] = shown();
    expect(a.rows).toContain('+by hand');
    expect(all('chat-changes-note')[0].textContent).toContain('something else changed the file too');
    expect(b).toMatchObject({ size: 'Deleted since: +0 −1, 1 line changed', rows: ['−x'] });
  });

  it('say when the host could not give all of the chat', async () => {
    broken = 'p0';
    await open(ClaudeChat);
    expect(shown().map((f) => f.path)).toEqual(['/w/a']);
    expect(all('chat-changes-gap')[0].textContent).toContain('The link is down.');
  });

  it('are left with Escape, which gives the focus back and stops nothing', async () => {
    const button = await open(ClaudeChat);
    const dialog = all('chat-changes')[0];
    expect(document.activeElement).toBe(dialog);
    const close = vi.fn();
    onClose = close;
    dialog.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await tick();
    expect(all('chat-changes')).toHaveLength(0);
    expect(document.activeElement).toBe(button);
    // The chat asks for a second Escape before it closes: this one was not its first.
    button.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    expect(close).not.toHaveBeenCalled();
    button.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    expect(close).toHaveBeenCalledOnce();
  });
});

describe('the changes of an /acp chat', () => {
  const said = (method: string, params: object) => JSON.stringify({ jsonrpc: '2.0', method, params: { sessionId: 'c1', ...params } });
  const turn = (...rows: object[]) => said('acp.turnFold', { fold: { ordinal: 1, state: 'completed', hasFold: true, segments: [], counts: { commands: 0 },
    rows: rows.map((r) => ({ kind: 'edit', title: 'Edit', status: 'completed', afterSeg: 0, folded: true, ms: 1, ...r })) } });

  it('are shown where the agent sends diffs', async () => {
    record = [[said('acp.callResult', { id: 'a', changes: [{ path: '/w/a', before: 'one\n', after: 'two\n' }] }),
      said('acp.callResult', { id: 'b', changes: [{ path: '/w/b', before: 'x\n', after: 'y\n' }] }), turn({ id: 'a' }, { id: 'b' })]];
    files = { '/w/a': 'top\ntwo\n' };
    await open(AcpChat);
    expect(shown()[0]).toMatchObject({ path: '/w/a', rows: ['−one', '+two'] });
    // Its host has only the lines around the edit, and the file is gone.
    expect(all('chat-changes-apart')[0].textContent).toContain('The file is deleted now');
    expect(shown()[1]).toMatchObject({ path: '/w/b', rows: ['−x', '+y'] });
  });

  it('are said to be unknown where it does not', async () => {
    record = [[turn({ id: 'a', path: '/w/a' })]];
    await open(AcpChat);
    expect(shown()).toEqual([]);
    expect(all('chat-changes-untold')[0].textContent).toMatch(/does not send what its edits change.*\/w\/a/s);
  });
});
