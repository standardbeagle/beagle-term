// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL chat shell; force Svelte's client build (see file-editor.test.ts).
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
  getConnectionStatus: () => 'connected',
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

const host = vi.hoisted(() => ({ calls: [] as { method: string; payload: Record<string, unknown> }[], hold: null as Promise<void> | null, files: null as (() => unknown) | null }));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (method: string, payload: Record<string, unknown>) => {
    host.calls.push({ method, payload });
    if (method === 'files:complete') return host.files!();
    if (method === 'files:uploadBegin') return { ok: true, value: { uploadId: 'u1' } };
    if (method === 'files:uploadChunk') await host.hold;
    if (method === 'files:uploadEnd') return { ok: true, value: { path: '/remote/pasted-files/x/shot.png', insert: '', name: 'shot.png', bytes: 2 } };
    return { ok: true, value: {} };
  }
}));

import { mount, tick, unmount } from 'svelte';
import AiChat from './AiChat.svelte';
import { createAiChatSession, type AiChatSession } from '$lib/stores/ai-chat.svelte';

let root: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

async function close() {
  if (mounted) await unmount(mounted);
  mounted = null;
  root?.remove();
}

afterEach(async () => {
  await close();
  host.calls.length = 0;
  host.hold = null;
});

function show(session: AiChatSession, extra: Record<string, unknown> = {}) {
  root = document.createElement('div');
  document.body.appendChild(root);
  mounted = mount(AiChat as never, {
    target: root,
    props: {
      session,
      sessionManagerId: 'sm-remote',
      provider: { title: 'Test', agent: 'acp', assistantLabel: 'Agent', emptyStateText: '' },
      onSetup: () => () => {},
      onSendMessage: () => {},
      ...extra
    }
  }) as Record<string, unknown>;
  return root;
}

function live(): AiChatSession {
  const session = createAiChatSession();
  session.open({});
  session.isConnected = true;
  session.sessionId = 's-1';
  return session;
}

const shot = () => new File(['ab'], 'shot.png', { type: 'image/png' });

function fire(el: Element, type: string, fields: Record<string, unknown>): Event {
  const event = Object.assign(new Event(type, { bubbles: true, cancelable: true }), fields);
  el.dispatchEvent(event);
  return event;
}

const clipboard = (files: File[], text = '') => ({
  clipboardData: { items: files.map((f) => ({ kind: 'file', type: f.type, getAsFile: () => f })), getData: () => text }
});

const enter = (el: Element) => fire(el, 'keydown', { key: 'Enter' });
const chips = () => [...root!.querySelectorAll('[data-testid="chat-attachment"]')];

describe('files attached to a chat message', () => {
  it('a drop goes to the agent’s host, and the message waits for it', async () => {
    let arrive!: () => void;
    host.hold = new Promise((r) => { arrive = r; });
    const onSendMessage = vi.fn();
    const session = live();
    const el = show(session, { onSendMessage });
    await tick();
    const input = el.querySelector('textarea')!;
    const drop = fire(el.querySelector('.messages')!, 'drop', { dataTransfer: { types: ['Files'], files: [shot()], items: [] } });
    expect(drop.defaultPrevented).toBe(true);
    session.inputValue = 'What is wrong here?';
    await tick();
    expect(chips()).toHaveLength(1);

    enter(input);
    await tick();
    expect(onSendMessage).not.toHaveBeenCalled();
    expect(session.inputValue).toBe('What is wrong here?');
    expect(el.querySelector('[data-testid="chat-attachment-note"]')?.textContent).toBe('Waiting for a file to arrive.');

    arrive();
    await vi.waitFor(() => expect(chips()[0].getAttribute('data-state')).toBe('complete'));
    enter(input);
    await tick();
    const content = 'What is wrong here?\n\nAttached files:\n- /remote/pasted-files/x/shot.png ("shot.png", 2 B)';
    expect(onSendMessage).toHaveBeenCalledWith(session, content);
    expect(session.messages.at(-1)?.content).toBe(content);
    expect(chips()).toHaveLength(0);
    for (const c of host.calls.filter((c) => c.method.startsWith('files:'))) expect(c.payload.sessionManagerId).toBe('sm-remote');
  });

  it('a pasted picture is attached and can be sent alone, also into the queue', async () => {
    const onQueueMessage = vi.fn();
    const session = live();
    const el = show(session, { onQueueMessage });
    session.isProcessing = true;
    await tick();
    const input = el.querySelector('textarea')!;
    expect(fire(input, 'paste', clipboard([shot()])).defaultPrevented).toBe(true);
    await vi.waitFor(() => expect(chips()[0]?.getAttribute('data-state')).toBe('complete'));
    enter(input);
    await tick();
    expect(onQueueMessage).toHaveBeenCalledWith(session, expect.stringMatching(/^Attached files:\n- \/remote/), false);
  });

  it('text beside a picture is pasted, and the picture is offered', async () => {
    const el = show(live());
    await tick();
    expect(fire(el.querySelector('textarea')!, 'paste', clipboard([shot()], 'words')).defaultPrevented).toBe(false);
    await tick();
    expect(chips()).toHaveLength(0);
    el.querySelector<HTMLButtonElement>('[data-testid="chat-attachment-offer"] .retry')!.click();
    await tick();
    expect(chips()).toHaveLength(1);
    expect(el.querySelector('[data-testid="chat-attachment-offer"]')).toBeNull();
  });

  it('the list outlives the component, and Compact leaves it alone', async () => {
    const onSendMessage = vi.fn();
    const session = live();
    const slashCommands = [{ name: 'compact' }];
    let el = show(session, { onSendMessage, slashCommands });
    await tick();
    fire(el.querySelector('.ai-chat')!, 'drop', { dataTransfer: { types: ['Files'], files: [shot()], items: [] } });
    await vi.waitFor(() => expect(session.attachments.blocked).toBeNull());
    el.querySelector<HTMLButtonElement>('[data-testid="chat-compact"]')!.click();
    await tick();
    expect(onSendMessage).toHaveBeenCalledWith(session, '/compact');
    await close();
    el = show(session);
    await tick();
    expect(chips()).toHaveLength(1);
    expect(el.querySelector('.name')?.textContent).toBe('shot.png');
  });

  it('a chat that is not connected says so instead of taking the file', async () => {
    const session = live();
    session.isConnected = false;
    const el = show(session);
    await tick();
    fire(el.querySelector('.ai-chat')!, 'drop', { dataTransfer: { types: ['Files'], files: [shot()], items: [] } });
    await tick();
    expect(chips()).toHaveLength(0);
    expect(el.querySelector('[data-testid="chat-attachment-note"]')?.textContent).toMatch(/only while the chat is connected/);
  });
});

describe('files named with @', () => {
  const files = { value: ['src/app.ts', 'src/map.ts'] };
  const box = () => root!.querySelector<HTMLTextAreaElement>('.input-area textarea')!;
  const options = () => [...root!.querySelectorAll('[role="option"]')].map((o) => o.textContent!.trim());
  const asked = () => host.calls.filter((c) => c.method === 'files:complete').map((c) => c.payload);
  async function type(text: string) {
    box().value = text;
    box().setSelectionRange(text.length, text.length);
    fire(box(), 'input', {});
    await tick();
    await vi.advanceTimersByTimeAsync(100);
    await tick();
  }
  async function open(extra: Record<string, unknown> = {}) {
    vi.useFakeTimers();
    host.files = () => ({ ok: true, value: { files: files.value, truncated: false } });
    const session = live();
    show(session, { folder: '/work/app', ...extra });
    await tick();
    return session;
  }
  afterEach(() => vi.useRealTimers());

  it('come from the agent’s host and folder, once for a word typed fast, and Enter takes one instead of sending', async () => {
    const session = await open();
    box().value = 'fix @a'; box().setSelectionRange(6, 6); fire(box(), 'input', {});
    await tick();
    await type('fix @ap');
    expect(asked()).toEqual([{ sessionManagerId: 'sm-remote', cwd: '/work/app', query: 'ap' }]);
    expect(options()).toEqual(files.value);
    fire(box(), 'keydown', { key: 'ArrowDown' });
    await tick();
    enter(box());
    await tick();
    expect(session.inputValue).toBe('fix @src/map.ts ');
    expect(session.messages).toEqual([]);
    await tick();
    expect(options()).toEqual([]);
  });

  it('leave Enter to a word that is no file, and to a name typed in full', async () => {
    const session = await open();
    await type('why @smts');
    expect(options()).toEqual(files.value);
    expect(root!.querySelector('[aria-selected="true"]'), 'a guess is not chosen for the user').toBeNull();
    fire(box(), 'keydown', { key: 'Tab' });
    await tick();
    expect(session.inputValue).toBe('why @src/app.ts ');
    await type('why @smts');
    enter(box());
    await tick();
    expect(session.messages.map((m) => m.content)).toEqual(['why @smts']);
    session.isProcessing = false;
    await tick();
    await type('see @src/app.ts');
    expect(options()).toEqual([]);
  });

  it('leave Shift+Enter to the message', async () => {
    const session = await open();
    await type('fix @ap');
    expect(options()).toEqual(files.value);
    fire(box(), 'keydown', { key: 'Enter', shiftKey: true });
    await tick();
    expect(session.inputValue).toBe('fix @ap');
    expect(session.messages).toEqual([]);
  });

  it('are gone after Escape, which leaves the text and the chat alone', async () => {
    const session = await open();
    await type('ask @ap');
    fire(box(), 'keydown', { key: 'Escape' });
    await type('ask @app');
    expect(options()).toEqual([]);
    expect(session.inputValue).toBe('ask @app');
    await type('ask');
    await type('ask @ap');
    expect(options()).toEqual(files.value);
  });

  it('are not offered while the next answer is on its way and they no longer fit', async () => {
    await open();
    await type('@ap');
    host.files = () => new Promise(() => {});
    await type('@app');
    expect(options()).toEqual(['src/app.ts']);
  });

  it('are not asked for where the folder is not known, and a failure is said', async () => {
    await open({ folder: null });
    await type('@ap');
    expect(asked()).toEqual([]);
    await close();
    await open();
    host.files = () => ({ ok: false, error: { message: 'Git could not list the files' } });
    await type('@ap');
    expect(root!.textContent).toContain('The files cannot be listed: Git could not list the files');
  });
});
