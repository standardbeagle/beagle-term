// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL chat shell; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(
    resolve(dirname(packagePath), pkg.module)
  );
});

import { mount, unmount, tick, flushSync } from 'svelte';

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  getConnectionStatus: () => 'connected',
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

// The markdown renderer is a lazily loaded chunk. Hold it back until the test lets it through,
// so the moment before it arrives is observable.
const gate = vi.hoisted(() => {
  let open!: () => void;
  const opened = new Promise<void>((resolve) => { open = resolve; });
  return { opened, open };
});
vi.mock('../utils/markdown', async () => {
  await gate.opened;
  return await vi.importActual<typeof import('../utils/markdown')>('../utils/markdown');
});

import AiChat from './AiChat.svelte';
import ChatPaneSlot from './ChatPaneSlot.svelte';
import { createRawSnippet } from 'svelte';
import { linkMenu, originOf } from '$lib/stores/link-open.svelte';
import { createAiChatSession, type AiChatSession } from '$lib/stores/ai-chat.svelte';
import { markdownRenderer } from '$lib/utils/markdown-renderer.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

async function settle() {
  await tick();
  await Promise.resolve();
  await tick();
}

function mountChat(session: AiChatSession) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(AiChat as never, {
    target: host,
    props: {
      session,
      provider: { title: 'Test', agent: 'acp', assistantLabel: 'Agent', emptyStateText: '' },
      onSetup: () => () => {},
      onSendMessage: () => {}
    }
  }) as Record<string, unknown>;
  return host;
}

describe('AiChat markdown, loaded lazily', () => {
  it('shows a reply as plain text until the renderer arrives, then as markdown — streaming included', async () => {
    const session = createAiChatSession();
    session.open({});
    session.messages = [
      { id: 'u1', role: 'user', content: 'what is **x**?', timestamp: new Date() },
      { id: 'a1', role: 'assistant', content: '**bold** and $x^2$', timestamp: new Date(), isStreaming: true }
    ];
    const el = mountChat(session);
    await settle();

    // Before: readable, escaped, unformatted — never blank, never raw HTML.
    const pending = el.querySelector('.message.assistant .markdown-pending');
    expect(pending?.textContent).toBe('**bold** and $x^2$');
    expect(el.querySelector('.message.assistant strong')).toBeNull();

    gate.open();
    await markdownRenderer.ensure();
    await settle();

    // After: the same message, still streaming, re-rendered as markdown with math.
    expect(el.querySelector('.message.assistant .markdown-pending')).toBeNull();
    expect(el.querySelector('.message.assistant strong')?.textContent).toBe('bold');
    expect(el.querySelector('.message.assistant .katex')).not.toBeNull();
    expect(el.querySelector('.message.assistant .cursor')).not.toBeNull();
    // A user's own text is never rendered as markdown.
    expect(el.querySelector('.message.user strong')).toBeNull();

    // More of the stream lands: it renders as markdown at the next paint the refresh rate allows (Normal: 8/s).
    session.messages = session.messages.map((m) =>
      m.id === 'a1' ? { ...m, content: m.content + '\n\n- one\n- two' } : m);
    flushSync();
    await new Promise((r) => setTimeout(r, 200));
    flushSync();
    await settle();
    expect(el.querySelectorAll('.message.assistant li')).toHaveLength(2);
    expect(el.querySelector('[data-testid="markdown-error"]')).toBeNull();
  });

  it('paints a streaming answer at the refresh rate, never every chunk, and the end of the turn at once', async () => {
    const session = createAiChatSession();
    session.open({});
    session.messages = [{ id: 'a2', role: 'assistant', content: 'chunk 0', timestamp: new Date(), isStreaming: true }];
    const el = mountChat(session);
    await settle();
    const text = () => el.querySelector('.message.assistant')?.textContent ?? '';
    expect(text()).toContain('chunk 0');
    // Twenty chunks in quick succession: the panel keeps showing what it painted until the interval ends.
    for (let i = 1; i <= 20; i++) {
      session.messages = [{ id: 'a2', role: 'assistant', content: `chunk ${i}`, timestamp: new Date(), isStreaming: true }];
      flushSync();
    }
    expect(text()).toContain('chunk 0');
    await new Promise((r) => setTimeout(r, 200));
    flushSync();
    expect(text()).toContain('chunk 20');
    // The end of the turn is not more of the stream: shown at once.
    session.messages = [{ id: 'a2', role: 'assistant', content: 'done', timestamp: new Date(), isStreaming: false }];
    flushSync();
    expect(text()).toContain('done');
  });
});

describe('AiChat links', () => {
  function mountInPane(session: AiChatSession) {
    const openPath = vi.fn();
    const pane = { split: false, docked: false, cwd: '/work/app', sessionManagerId: 'sm-remote', openPath };
    host = document.createElement('div');
    document.body.appendChild(host);
    const props = {
      session, provider: { title: 'Test', agent: 'acp', assistantLabel: 'Agent', emptyStateText: '' },
      onSetup: () => () => {}, onSendMessage: () => {}
    };
    // The chat inside the slot that gives it its pane, as OverlayStack mounts it.
    const children = createRawSnippet(() => ({
      render: () => '<div></div>',
      setup: (el) => { const chat = mount(AiChat as never, { target: el, props } as never); return () => void unmount(chat as never); }
    }));
    mounted = mount(ChatPaneSlot as never, { target: host, props: { controls: pane, children } } as never) as Record<string, unknown>;
    return { el: host, openPath };
  }

  async function replyLinks(content: string) {
    gate.open();
    await markdownRenderer.ensure();
    const session = createAiChatSession();
    session.open({});
    session.messages = [{ id: 'l1', role: 'assistant', content, timestamp: new Date() }];
    const { el, openPath } = mountInPane(session);
    await settle();
    return { openPath, links: [...el.querySelectorAll<HTMLAnchorElement>('.message.assistant .message-content a')] };
  }

  it("opens a file on a click, from the agent's folder, and beside the chat on Shift or the middle button", async () => {
    const { openPath, links: [file] } = await replyLinks('[the code](src/a.ts:12)');
    const click = new MouseEvent('click', { bubbles: true, cancelable: true });
    file.dispatchEvent(click);
    expect(click.defaultPrevented).toBe(true);
    expect(openPath).toHaveBeenLastCalledWith('/work/app/src/a.ts', 'viewer');
    file.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, shiftKey: true }));
    expect(openPath).toHaveBeenLastCalledWith('/work/app/src/a.ts', 'panel');
    file.dispatchEvent(new MouseEvent('auxclick', { bubbles: true, cancelable: true, button: 1 }));
    expect(openPath).toHaveBeenCalledTimes(3);
    file.dispatchEvent(new MouseEvent('auxclick', { bubbles: true, cancelable: true, button: 2 }));
    expect(openPath).toHaveBeenCalledTimes(3);
  });

  it("offers a file's menu on a right click, its editor at the line", async () => {
    const { openPath, links: [file] } = await replyLinks('see `src/a.ts:12`');
    file.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 5, clientY: 5 }));
    const menu = linkMenu.current;
    expect(menu).toMatchObject({ kind: 'path', link: { path: 'src/a.ts', line: 12 } });
    if (menu?.kind === 'path') await menu.context.perform('open-editor', menu.link);
    expect(openPath).toHaveBeenLastCalledWith('/work/app/src/a.ts', 'editor', { line: 12 });
    linkMenu.close(false);
  });

  it("says which host a localhost address is on, so its port is forwarded", async () => {
    const { links: [web] } = await replyLinks('up at `http://localhost:5173`');
    expect(web.getAttribute('href')).toBe('http://localhost:5173');
    expect(originOf(web)).toEqual({ sessionManagerId: 'sm-remote' });
  });
});
