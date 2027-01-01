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
import { centerFocus } from '$lib/stores/center-focus.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { createAiChatSession, type AiChatSession } from '$lib/stores/ai-chat.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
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

function connected(): AiChatSession {
  const session = createAiChatSession();
  session.open({});
  session.isConnected = true;
  return session;
}

describe('the keyboard of a chat', () => {
  const box = (el: Element) => el.querySelector<HTMLTextAreaElement>('.input-area textarea')!;

  async function opening() {
    const session = createAiChatSession();
    session.open({});
    session.requestFocus();
    const el = mountChat(session, {});
    await tick();
    await tick();
    return { session, el };
  }

  it('is in the message box once a chat that was opened has started', async () => {
    const { session, el } = await opening();
    expect(document.activeElement, 'nobody can write yet').toBe(el.querySelector('.ai-chat'));
    session.isConnected = true;
    await tick();
    expect(document.activeElement).toBe(box(el));
  });

  it('stays where the user went while the chat started', async () => {
    const elsewhere = document.body.appendChild(document.createElement('textarea'));
    const { session, el } = await opening();
    elsewhere.focus();
    session.isConnected = true;
    await tick();
    expect(document.activeElement).toBe(elsewhere);
    expect(box(el).disabled).toBe(false);
    elsewhere.remove();
  });

  it('is not taken by a chat nobody asked for', async () => {
    const session = createAiChatSession();
    session.open({});
    mountChat(session, {});
    await tick();
    session.isConnected = true;
    await tick();
    expect(document.activeElement).toBe(document.body);
  });

  it('goes to what is in front once a reloaded chat is up, and only on the desktop in front', async () => {
    vi.spyOn(desktopStore, 'activeDesktopId', 'get').mockReturnValue('front');
    const offered = vi.spyOn(centerFocus, 'offer').mockReturnValue(null);
    for (const desktopId of ['front', 'behind']) {
      const session = createAiChatSession();
      session.open({});
      mountChat(session, { desktopId });
      await tick();
      expect(offered).toHaveBeenCalledTimes(desktopId === 'front' ? 0 : 1);
      session.isConnected = true;
      await tick();
      await unmount(mounted!);
      mounted = null;
      host!.remove();
    }
    expect(offered.mock.calls).toEqual([['front']]);
    offered.mockRestore();
  });

  it('is in the message box again after a turn that closed it', async () => {
    const session = connected();
    const el = mountChat(session, {});
    await tick();
    box(el).focus();
    session.isProcessing = true;
    await tick();
    expect(document.activeElement).toBe(el.querySelector('.ai-chat'));
    session.isProcessing = false;
    await tick();
    expect(document.activeElement).toBe(box(el));
  });
});
