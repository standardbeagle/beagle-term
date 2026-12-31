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
      provider: { title: 'Test', agent: 'acp', assistantLabel: 'Agent', emptyStateText: '' },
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

function press(el: Element, key: string, init: KeyboardEventInit = {}) {
  el.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true, ...init }));
}

function connected(): AiChatSession {
  const session = createAiChatSession();
  session.open({});
  session.isConnected = true;
  return session;
}

describe('Ctrl+C in an agent chat', () => {
  it('clears typed text, then exits only on a second press', async () => {
    const onClose = vi.fn();
    const session = connected();
    session.inputValue = 'half a thought';
    const el = mountChat(session, { onClose });
    await tick();
    const input = el.querySelector('textarea')!;

    ctrlC(input);
    await tick();
    expect(session.inputValue).toBe('');
    expect(onClose).not.toHaveBeenCalled();

    ctrlC(input);
    await tick();
    expect(el.querySelector('[data-testid="chat-ctrl-c-hint"]')).not.toBeNull();
    expect(onClose).not.toHaveBeenCalled();

    ctrlC(input);
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  // panel-close.ts: the ✕ is a close, and closing a view onto a running agent leaves it running (the shell docks
  // it). Ending it is the deliberate act — Ctrl+C twice, as in the CLI — and goes to onEnd.
  it('the ✕ only closes the view; Ctrl+C twice is what ends the agent', async () => {
    const onClose = vi.fn();
    const onEnd = vi.fn();
    const el = mountChat(connected(), { onClose, onEnd });
    await tick();
    const x = el.querySelector<HTMLButtonElement>('[data-testid="chat-close"]')!;
    expect(x.hasAttribute('data-panel-close')).toBe(true);
    expect(`${x.title} ${x.getAttribute('aria-label')}`).not.toMatch(/\bends?\b|kill|stop/i);
    x.click();
    expect(onClose).toHaveBeenCalledTimes(1);
    expect(onEnd).not.toHaveBeenCalled();

    const input = el.querySelector('textarea')!;
    ctrlC(input);
    await tick();
    ctrlC(input);
    expect(onEnd).toHaveBeenCalledTimes(1);
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it('ends when Ctrl is let go and pressed anew between the two', async () => {
    const onEnd = vi.fn();
    const el = mountChat(connected(), { onEnd });
    await tick();
    const input = el.querySelector('textarea')!;
    press(input, 'Control', { ctrlKey: true });
    ctrlC(input);
    await tick();
    expect(el.querySelector('[data-testid="chat-ctrl-c-hint"]')).not.toBeNull();
    press(input, 'Control', { ctrlKey: true });
    await tick();
    expect(onEnd).not.toHaveBeenCalled();
    ctrlC(input);
    expect(onEnd).toHaveBeenCalledTimes(1);
  });

  it.each(['Control', 'Shift', 'Alt', 'Meta'])('%s on its own keeps the first press', async (key) => {
    const el = mountChat(connected(), {});
    await tick();
    const input = el.querySelector('textarea')!;
    ctrlC(input);
    press(input, key);
    await tick();
    expect(el.querySelector('[data-testid="chat-ctrl-c-hint"]')).not.toBeNull();
  });

  it('any other key takes the first press back', async () => {
    const onEnd = vi.fn();
    const el = mountChat(connected(), { onEnd });
    await tick();
    const input = el.querySelector('textarea')!;
    ctrlC(input);
    press(input, 'ArrowLeft');
    await tick();
    expect(el.querySelector('[data-testid="chat-ctrl-c-hint"]')).toBeNull();
    ctrlC(input);
    expect(onEnd).not.toHaveBeenCalled();
  });

  it('forgets the first press after the window', async () => {
    vi.useFakeTimers();
    const onClose = vi.fn();
    const el = mountChat(connected(), { onClose });
    await tick();
    const input = el.querySelector('textarea')!;
    ctrlC(input);
    vi.advanceTimersByTime(2000);
    ctrlC(input);
    expect(onClose).not.toHaveBeenCalled();
  });

  it('stops a running turn, from the chat even while its input is disabled', async () => {
    const onAbortRequest = vi.fn(() => 'corr-1');
    const onClose = vi.fn();
    const session = connected();
    session.isProcessing = true;
    const el = mountChat(session, { onAbortRequest, onClose });
    await tick();
    ctrlC(el.querySelector('.ai-chat')!);
    expect(onAbortRequest).toHaveBeenCalledTimes(1);
    expect(onClose).not.toHaveBeenCalled();
  });
});

describe('Escape in an agent chat at rest', () => {
  const hint = (el: HTMLElement) => el.querySelector('[data-testid="chat-escape-hint"]');

  it('says at the first press what a second one does, and leaves at the second', async () => {
    const onClose = vi.fn();
    const session = connected();
    session.inputValue = 'half a thought';
    const el = mountChat(session, { onClose });
    await tick();
    const input = el.querySelector('textarea')!;
    press(input, 'Escape');
    await tick();
    expect(hint(el)?.textContent).toContain('Press Escape again to leave the chat');
    expect(onClose).not.toHaveBeenCalled();
    press(input, 'Escape');
    await tick();
    expect(onClose).toHaveBeenCalledTimes(1);
    expect(hint(el)).toBeNull();
    expect(session.inputValue).toBe('half a thought');
  });

  it('takes the first press back at any other key, and after the window', async () => {
    vi.useFakeTimers();
    const onClose = vi.fn();
    const el = mountChat(connected(), { onClose });
    await tick();
    const input = el.querySelector('textarea')!;
    press(input, 'Escape');
    press(input, 'a');
    press(input, 'Escape');
    vi.advanceTimersByTime(2000);
    press(input, 'Escape');
    expect(onClose).not.toHaveBeenCalled();
  });

  it('takes it back at a key that moves through the transcript too, for Ctrl+C as well', async () => {
    const onClose = vi.fn(), onEnd = vi.fn();
    const el = mountChat(connected(), { onClose, onEnd });
    await tick();
    const input = el.querySelector('textarea')!;
    press(input, 'Escape');
    press(input, 'PageUp');
    press(input, 'Escape');
    ctrlC(input);
    press(input, 'PageUp');
    ctrlC(input);
    expect(onClose).not.toHaveBeenCalled();
    expect(onEnd).not.toHaveBeenCalled();
  });

  it('held down is one press', async () => {
    const onClose = vi.fn(), onEnd = vi.fn();
    const el = mountChat(connected(), { onClose, onEnd });
    await tick();
    const input = el.querySelector('textarea')!;
    for (const [key, init] of [['Escape', {}], ['c', { ctrlKey: true }]] as const)
      for (const repeat of [false, true, true])
        input.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true, repeat, ...init }));
    expect(onClose).not.toHaveBeenCalled();
    expect(onEnd).not.toHaveBeenCalled();
  });

  it('is not the second press of Ctrl+C, nor the other way round', async () => {
    const onClose = vi.fn();
    const onEnd = vi.fn();
    const el = mountChat(connected(), { onClose, onEnd });
    await tick();
    const input = el.querySelector('textarea')!;
    ctrlC(input);
    press(input, 'Escape');
    ctrlC(input);
    expect(onClose).not.toHaveBeenCalled();
    expect(onEnd).not.toHaveBeenCalled();
  });

  it('stops a running turn at the first press', async () => {
    const onAbortRequest = vi.fn(() => 'corr-1');
    const session = connected();
    session.isProcessing = true;
    const el = mountChat(session, { onAbortRequest });
    await tick();
    press(el.querySelector('.ai-chat')!, 'Escape');
    expect(onAbortRequest).toHaveBeenCalledTimes(1);
  });
});
