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
import { createAiChatSession, type AiChatSession } from '$lib/stores/ai-chat.svelte';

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
      provider: { title: 'Test', icon: '*', assistantLabel: 'Agent', accentColor: 'accent', emptyStateText: '' },
      onSetup: () => () => {},
      onSendMessage: () => {},
      ...extra
    }
  }) as Record<string, unknown>;
  return host;
}

function ctrlC(el: Element) {
  el.dispatchEvent(new KeyboardEvent('keydown', { key: 'c', ctrlKey: true, bubbles: true, cancelable: true }));
}

function connected(): AiChatSession {
  const session = createAiChatSession();
  session.open({});
  session.isConnected = true;
  return session;
}

describe('Ctrl+C in an agent chat', () => {
function enter(el: Element) {
  el.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
}

function live(): AiChatSession {
  const session = connected();
  session.sessionId = 's-1';
  return session;
}

describe('one-shot templates in an agent chat', () => {
  it('shows /explain as typed and sends the expanded prompt', async () => {
    const onSendMessage = vi.fn();
    const session = live();
    const el = mountChat(session, { onSendMessage });
    await tick();
    session.inputValue = '/explain ENOENT: no such file';
    await tick();
    enter(el.querySelector('textarea')!);
    await tick();

    expect(session.messages.at(-1)?.content).toBe('/explain ENOENT: no such file');
    const sentPrompt = onSendMessage.mock.calls[0][1] as string;
    expect(sentPrompt).toMatch(/^You are a clear technical explainer/);
    expect(sentPrompt).toMatch(/Please explain the following:\n\nENOENT: no such file$/);
  });

  it("leaves the agent's own command of the same name alone", async () => {
    const onSendMessage = vi.fn();
    const session = live();
    const el = mountChat(session, { onSendMessage, slashCommands: [{ name: 'fix', description: 'the agent fixes' }] });
    await tick();
    session.inputValue = '/fix the build';
    await tick();
    enter(el.querySelector('textarea')!);
    await tick();
    expect(onSendMessage).toHaveBeenCalledWith(session, '/fix the build');
  });

  it('does not send a template with nothing to work on', async () => {
    const onSendMessage = vi.fn();
    const session = live();
    const el = mountChat(session, { onSendMessage });
    await tick();
    session.inputValue = '/summarize';
    await tick();
    enter(el.querySelector('textarea')!);
    await tick();
    expect(onSendMessage).not.toHaveBeenCalled();
    expect(session.inputValue).toBe('/summarize');
    expect(session.status).toMatch(/after \/summarize/);
  });

  it('offers the templates in slash completion', async () => {
    const session = live();
    const el = mountChat(session, {});
    await tick();
    session.inputValue = '/sum';
    await tick();
    const names = [...el.querySelectorAll('.slash-name')].map((n) => n.textContent);
    expect(names).toContain('/summarize');
  });
});
