// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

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

import { mount, unmount, tick } from 'svelte';
import AiChat from './AiChat.svelte';
import { createAiChatSession, type AiChatSession, type ChatMessage } from '$lib/stores/ai-chat.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  vi.useRealTimers();
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

function mountChat(session: AiChatSession, extra: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(AiChat as never, {
    target: host,
    props: {
      session,
      provider: { title: 'Test', agent: 'acp', assistantLabel: 'Agent', emptyStateText: '' },
      onSetup: () => () => {},
      onSendMessage: () => {},
      ...extra
    }
  }) as Record<string, unknown>;
  return host;
}

function press(el: Element, key: string, init: KeyboardEventInit = {}) {
  el.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true, ...init }));
}

function connected(): AiChatSession {
  const session = createAiChatSession();
  session.open({});
  session.isConnected = true;
  return session;
}

const at = new Date('2026-12-30T10:00:00Z');
const long = Array.from({ length: 60 }, (_, i) => `line ${i}`).join('\n') + '\nthe heron is at the end';

const messages: ChatMessage[] = [
  { id: 'u1', role: 'user', content: 'Where is the heron?', timestamp: at },
  { id: 't1', role: 'tool', name: 'Bash', input: { command: 'ls' }, content: long, state: 'done', size: 2, timestamp: at },
  { id: 't2', role: 'tool', name: 'Bash', input: { command: 'pwd' }, content: '/srv', state: 'done', size: 3, timestamp: at },
  { id: 'a1', role: 'assistant', content: 'The **heron** stands by the pond. A Heron.', timestamp: at }
];

async function finding(query: string) {
  const session = connected();
  session.messages = messages;
  const el = mountChat(session, {});
  await tick();
  press(el.querySelector('textarea')!, 'f', { ctrlKey: true });
  await tick();
  const field = el.querySelector<HTMLInputElement>('[data-testid="chat-find"] input')!;
  await type(field, query);
  return { session, el, field, count: () => el.querySelector('[data-testid="chat-find-count"]')!.textContent };
}

async function type(field: HTMLInputElement, text: string) {
  field.value = text;
  field.dispatchEvent(new Event('input', { bubbles: true }));
  await settle();
}

async function settle() {
  for (let i = 0; i < 4; i++) await tick();
}

describe('finding in a chat', () => {
  it('opens with Ctrl+F, takes the keyboard, and gives it back on Escape without leaving the chat', async () => {
    const { el, field } = await finding('');
    expect(document.activeElement).toBe(field);
    press(field, 'Escape');
    await settle();
    expect(el.querySelector('[data-testid="chat-find"]')).toBeNull();
    expect(document.activeElement).toBe(el.querySelector('textarea'));
    expect(el.querySelector('[data-testid="chat-escape-hint"]')).toBeNull();
  });

  it('goes through all that holds it, folded output too, and round again', async () => {
    const { session, el, field, count } = await finding('HERON');
    expect(count()).toBe('3 of 3');
    press(field, 'Enter'); // the second one in the same answer
    await settle();
    expect(count()).toBe('3 of 3');
    press(field, 'Enter');
    await settle();
    expect(count()).toBe('1 of 3');

    press(field, 'Enter');
    await settle();
    expect(count()).toBe('2 of 3');
    expect(session.isFoldOpen('t1'), 'the work it is in is opened').toBe(true);
    expect(el.querySelector('[data-entry="t1"]')!.textContent, 'also past where a long output is cut').toContain('the heron is at the end');
    expect(session.isFoldOpen('t2')).toBe(false);

    press(field, 'Enter', { shiftKey: true });
    await settle();
    expect(count()).toBe('1 of 3');
    expect(session.isFoldOpen('t1'), 'and folded again').toBe(false);
  });

  it('shows the cut part of a long output also when the part on show holds it', async () => {
    const { el, field } = await finding('line');
    for (let i = 0; i < 3 && !el.querySelector('[data-entry="t1"] pre'); i++) { press(field, 'Enter'); await settle(); }
    expect(el.querySelector('[data-entry="t1"]')!.textContent).toContain('line 59');
  });

  it('says when there is nothing', async () => {
    const { count, field } = await finding('zebra');
    expect(count()).toBe('Not found');
    await type(field, '');
    expect(count()).toBe('');
  });

  it('keeps the keys of the chat out of the field', async () => {
    const { session, field } = await finding('heron');
    session.inputValue = 'half a thought';
    press(field, 'c', { ctrlKey: true });
    expect(session.inputValue).toBe('half a thought');
  });
});

describe('moving through a chat by key', () => {
  /** happy-dom lays nothing out: a view of 100 px over prompts at 0, 300 and 600 of 900. */
  async function laidOut() {
    const session = connected();
    session.messages = [0, 1, 2].flatMap((i): ChatMessage[] => [
      { id: 'u' + i, role: 'user', content: 'prompt ' + i, timestamp: at },
      { id: 'a' + i, role: 'assistant', content: 'answer ' + i, timestamp: at }
    ]);
    const el = mountChat(session, {});
    await settle();
    const view = el.querySelector<HTMLElement>('.messages')!;
    let top = 0;
    Object.defineProperties(view, {
      clientHeight: { value: 100 }, scrollHeight: { value: 900 },
      scrollTop: { get: () => top, set: (v: number) => { top = Math.max(0, Math.min(800, v)); } }
    });
    el.querySelectorAll('.message.user').forEach((m, i) => {
      m.getBoundingClientRect = () => ({ top: i * 300 - top, bottom: i * 300 - top + 20 }) as DOMRect;
    });
    view.scrollTop = 800;
    return { view, input: el.querySelector('textarea')! };
  }

  it('Page Up and Page Down scroll it while the message box has the keyboard', async () => {
    const { view, input } = await laidOut();
    press(input, 'PageUp');
    expect(view.scrollTop).toBe(710);
    press(input, 'PageDown');
    expect(view.scrollTop).toBe(800);
  });

  it('with Alt they go from prompt to prompt, and past the last one to the end', async () => {
    const { view, input } = await laidOut();
    const seen: number[] = [];
    for (const key of ['PageUp', 'PageUp', 'PageUp', 'PageUp', 'PageDown', 'PageDown', 'PageDown']) {
      press(input, key, { altKey: true });
      seen.push(view.scrollTop);
    }
    expect(seen).toEqual([600, 300, 0, 0, 300, 600, 800]);
  });

  it('leaves Page Down to what scrolls by itself, such as the command of an approval', async () => {
    const { view } = await laidOut();
    const card = document.createElement('div');
    card.style.overflowY = 'auto';
    Object.defineProperties(card, { clientHeight: { value: 50 }, scrollHeight: { value: 500 } });
    const button = card.appendChild(document.createElement('button'));
    view.after(card);
    press(button, 'PageUp');
    expect(view.scrollTop).toBe(800);
    card.style.overflowY = 'visible';
    press(button, 'PageUp');
    expect(view.scrollTop).toBe(710);
  });

  it('leaves Ctrl+Page Up to the window', async () => {
    const { view, input } = await laidOut();
    press(input, 'PageUp', { ctrlKey: true });
    expect(view.scrollTop).toBe(800);
  });
});
