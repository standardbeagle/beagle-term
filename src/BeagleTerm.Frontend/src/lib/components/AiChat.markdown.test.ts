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
      provider: { title: 'Test', icon: '*', assistantLabel: 'Agent', accentColor: 'accent', emptyStateText: '' },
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

    // More of the stream lands: it renders as markdown at once.
    session.messages = session.messages.map((m) =>
      m.id === 'a1' ? { ...m, content: m.content + '\n\n- one\n- two' } : m);
    flushSync();
    await settle();
    expect(el.querySelectorAll('.message.assistant li')).toHaveLength(2);
    expect(el.querySelector('[data-testid="markdown-error"]')).toBeNull();
  });
});
