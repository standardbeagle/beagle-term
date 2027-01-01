// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL chat shell; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

/** The window's host: what `ui:pref:*` keeps outlives every page here. */
const host = vi.hoisted(() => ({ rows: new Map<string, string>() }));
vi.mock('$lib/stores/messages', () => ({
  send: (type: string, p: { key: string; value: string }) => {
    if (type === 'ui:pref:set') host.rows.set(p.key, p.value);
    if (type === 'ui:pref:delete') host.rows.delete(p.key);
  },
  on: () => () => {},
  getConnectionStatus: () => 'connected',
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (method: string, p: { key: string }) =>
    ({ ok: true, value: method === 'ui:pref:get' ? { key: p.key, value: host.rows.get(p.key) ?? null } : {} })
}));
vi.mock('$lib/stores/host-links.svelte', async (original) => ({ ...(await original<object>()), hostKeyOfRoute: () => 'box' }));

import { mount, tick, unmount } from 'svelte';
import AiChat from './AiChat.svelte';
import { createAiChatSession, type AiChatSession } from '$lib/stores/ai-chat.svelte';
import { createDesktopOverlayState } from '$lib/stores/desktop-overlay.svelte';
import { KEEP_AFTER_MS } from '$lib/stores/chat-drafts';

let root: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;
let sent: string[] = [];

/** A page with one chat on it. */
async function open(session: AiChatSession = createAiChatSession(), id: string | null = 'chat-1', folder = '/work/app') {
  if (!session.active) session.open({});
  session.isConnected = true;
  session.sessionId ??= id;
  root = document.createElement('div');
  document.body.appendChild(root);
  mounted = mount(AiChat as never, {
    target: root,
    props: {
      session, folder, sessionManagerId: 'sm',
      provider: { title: 'Test', agent: 'acp', assistantLabel: 'Agent', emptyStateText: '' },
      slashCommands: [{ name: 'compact' }, { name: 'compare' }],
      onSetup: () => () => {},
      onSendMessage: (s: AiChatSession, text: string) => { sent.push(text); s.isProcessing = false; }
    }
  }) as Record<string, unknown>;
  await settle();
  return session;
}

async function leave() {
  if (mounted) await unmount(mounted);
  mounted = null;
  root?.remove();
}

const settle = async (ms = 0) => { await tick(); await vi.advanceTimersByTimeAsync(ms); await tick(); };
const box = () => root!.querySelector<HTMLTextAreaElement>('.input-area textarea')!;
const options = () => [...root!.querySelectorAll('[role="option"]')].map((o) => o.textContent!.trim());
async function type(text: string) {
  box().value = text;
  box().setSelectionRange(text.length, text.length);
  box().dispatchEvent(new Event('input', { bubbles: true }));
  await settle();
}
async function press(key: string, more: KeyboardEventInit = {}) {
  const event = new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true, ...more });
  box().dispatchEvent(event);
  await settle();
  return event;
}
async function say(text: string) { await type(text); await press('Enter'); }
const drafts = () => [...host.rows].filter(([key]) => key.startsWith('chat.draft.')).map(([key, value]) => [key.slice(11), value]);

beforeEach(() => vi.useFakeTimers());
afterEach(async () => {
  await leave();
  vi.useRealTimers();
  host.rows.clear();
  sent = [];
});

describe('a half-written message', () => {
  it('is there again after a reload, and gone once it is sent', async () => {
    await open();
    await type('half a question');
    window.dispatchEvent(new Event('pagehide'));
    expect(drafts()).toEqual([['chat-1', 'half a question']]);
    await leave();
    await open();
    expect(box().value).toBe('half a question');
    await press('Enter');
    expect(sent).toEqual(['half a question']);
    expect(drafts()).toEqual([]);
  });

  it('is there after a desktop switch, whose component is gone before the pause', async () => {
    const session = await open();
    await type('half');
    await leave();
    expect(drafts()).toEqual([['chat-1', 'half']]);
    await open(session);
    expect(box().value).toBe('half');
  });

  it('is not sent by the Enter that ends a character of an input method', async () => {
    await open();
    await type('nihon');
    await press('Enter', { isComposing: true });
    expect(sent).toEqual([]);
    await press('Enter');
    expect(sent).toEqual(['nihon']);
  });

  it('is of its chat: another one does not show it', async () => {
    await open();
    await type('for the first chat');
    await leave();
    await open(createAiChatSession(), 'chat-2');
    expect(box().value).toBe('');
  });

  it('ends with its chat, and goes along when the chat is restarted', async () => {
    const overlay = createDesktopOverlayState();
    const slot = overlay.openChat('acp', {});
    const session = await open(slot.session);
    await type('half a question');
    await settle(KEEP_AFTER_MS);
    const restarting = overlay.restartChat('acp', slot.id, {});
    await settle();
    await restarting;
    expect(drafts(), 'kept while no agent is up yet').toEqual([['chat-1', 'half a question']]);
    session.isConnected = true;
    session.sessionId = 'chat-2';
    await settle(KEEP_AFTER_MS);
    expect(box().value).toBe('half a question');
    expect(drafts()).toEqual([['chat-2', 'half a question']]);
    session.close();
    await settle();
    expect(drafts()).toEqual([]);
  });
});

describe('earlier prompts of the folder', () => {
  async function twoPrompts() {
    await open();
    await say('fix the cart test');
    await say('run it again');
    await leave();
    return open(createAiChatSession(), 'chat-2');
  }

  it('come with arrow up in an empty box, also in the next chat, and go with arrow down', async () => {
    await twoPrompts();
    await press('ArrowUp');
    expect(box().value).toBe('run it again');
    await press('ArrowUp');
    expect(box().value).toBe('fix the cart test');
    await press('ArrowDown');
    await press('ArrowDown');
    expect(box().value).toBe('');
  });

  it('are walked past a command and a file name: no list takes the arrows until something is typed', async () => {
    const session = createAiChatSession();
    await open(session);
    for (const text of ['fix the test', '/compact', 'look at @src/app']) await say(text);
    for (const want of ['look at @src/app', '/compact', 'fix the test']) {
      await press('ArrowUp');
      expect(box().value).toBe(want);
      expect(options()).toEqual([]);
    }
  });

  it('never take the place of what the user wrote', async () => {
    await twoPrompts();
    await type('my own words');
    expect((await press('ArrowUp')).defaultPrevented).toBe(false);
    expect(box().value).toBe('my own words');
  });

  it('are searched with Ctrl+R, and Enter takes one without sending it', async () => {
    await twoPrompts();
    expect((await press('r', { ctrlKey: true })).defaultPrevented).toBe(true);
    expect(options()).toEqual(['run it again', 'fix the cart test']);
    await type('cart fix');
    expect(options()).toEqual(['fix the cart test']);
    await type('nowhere');
    expect(root!.textContent).toContain('No earlier prompt in this folder has these words');
    await press('Enter');
    await press('Enter', { ctrlKey: true });
    expect(sent, 'the search words are no message').toHaveLength(2);
    expect(box().value).toBe('nowhere');
    await type('cart');
    await press('Enter');
    expect(box().value).toBe('fix the cart test');
    expect(options()).toEqual([]);
    expect(sent).toHaveLength(2);
    await press('r', { ctrlKey: true });
    await press('Escape');
    expect(options()).toEqual([]);
    expect(box().value).toBe('fix the cart test');
  });

  it('of another folder are not offered', async () => {
    await twoPrompts();
    await leave();
    await open(createAiChatSession(), 'chat-3', '/work/other');
    await press('ArrowUp');
    expect(box().value).toBe('');
  });
});
