// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL chat; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(
    resolve(dirname(packagePath), pkg.module)
  );
});

import { mount, unmount, tick } from 'svelte';

const { handlers, mockSend, toasts, linkListeners } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  toasts: [] as string[][],
  linkListeners: new Set<(change: { status: string }) => void>()
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: (listener: (change: { status: string }) => void) => {
    linkListeners.add(listener);
    return () => linkListeners.delete(listener);
  },
  discardQueued: () => {}
}));
vi.mock('$lib/stores/notifications.svelte', () => ({
  notificationStore: { showToast: (...args: string[]) => toasts.push(args) }
}));

import CopilotChat from './CopilotChat.svelte';
import { createAiChatSession, type AiChatSession } from '$lib/stores/ai-chat.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function mountChat(session: AiChatSession, props: Record<string, unknown> = {}) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(CopilotChat as never, {
    target: host,
    props: { session, sessionManagerId: 'sm-1', ...props }
  }) as Record<string, unknown>;
  return host;
}

async function destroy() {
  if (mounted) { await unmount(mounted); mounted = null; }
}

function deliver(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

function sent(type: string): Record<string, any>[] {
  return mockSend.mock.calls.filter((c) => c[0] === type).map((c) => c[1]);
}

async function settle() {
  await tick();
  await Promise.resolve();
  await tick();
}

async function liveChat(sessionId = 'cp-1') {
  const session = createAiChatSession();
  session.open({});
  const el = mountChat(session);
  await settle();
  deliver('copilot:created', { sessionId, correlationId: sent('copilot:create')[0].correlationId });
  await settle();
  return { session, el };
}

function typeAndSend(el: HTMLElement, session: AiChatSession, text: string) {
  session.inputValue = text;
  el.querySelector('textarea')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
}

afterEach(async () => {
  await destroy();
  host?.remove();
  host = null;
  handlers.clear();
  linkListeners.clear();
  mockSend.mockReset();
  toasts.length = 0;
});

describe('CopilotChat "Run locally instead"', () => {
  async function failedOverToLocal() {
    const session = createAiChatSession();
    session.open({});
    const el = mountChat(session);
    await settle();
    deliver('copilot:bridgeFailed', {
      correlationId: sent('copilot:create')[0].correlationId, provider: 'copilot', reason: 'no bridge'
    });
    await settle();
    (el.querySelector('.local-fallback-btn') as HTMLButtonElement).click();
    await settle();
    return { session, el };
  }

  it('a fallback nobody answers ends in a stated failure with a Retry, not "Starting…" forever', async () => {
    vi.useFakeTimers();
    try {
      const { session, el } = await failedOverToLocal();
      const [first] = sent('ai:localFallback');
      expect(first).toMatchObject({ provider: 'copilot', correlationId: session.correlationId });
      expect(el.querySelector('[data-testid="reattach-failure"]')).toBeNull();

      vi.advanceTimersByTime(60_001);
      await settle();
      const failure = el.querySelector('[data-testid="reattach-failure"]');
      expect(failure?.textContent).toContain('did not start');

      (failure!.querySelector('.reattach-retry') as HTMLButtonElement).click();
      await settle();
      const fallbacks = sent('ai:localFallback');
      expect(fallbacks).toHaveLength(2);
      // A fresh id: the abandoned fallback's late `created` must not bind this chat.
      expect(fallbacks[1].correlationId).not.toBe(first.correlationId);
      expect(el.querySelector('[data-testid="reattach-failure"]')).toBeNull();

      // Answered this time: no failure follows.
      deliver('copilot:created', { sessionId: 'cp-local', correlationId: fallbacks[1].correlationId });
      vi.advanceTimersByTime(60_001);
      await settle();
      expect(session.isConnected).toBe(true);
      expect(el.querySelector('[data-testid="reattach-failure"]')).toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });

  it('a link drop while the fallback is pending ends it the same way', async () => {
    const { el } = await failedOverToLocal();
    for (const l of [...linkListeners]) l({ status: 'disconnected' });
    await settle();
    expect(el.querySelector('[data-testid="reattach-failure"]')?.textContent).toContain('did not start');
  });
});

describe('CopilotChat Stop', () => {
  it('stays available until the turn ends, and settles locally when the abort is not confirmed', async () => {
    vi.useFakeTimers();
    try {
      const { session, el } = await liveChat('cp-1');
      deliver('copilot:delta', { sessionId: 'cp-1', content: 'working' });
      await settle();

      const stop = () => el.querySelector('[data-testid="chat-stop"]') as HTMLButtonElement | null;
      stop()!.click();
      await settle();
      expect(sent('copilot:abort')[0]).toMatchObject({ sessionId: 'cp-1', correlationId: expect.any(String) });
      // Still there (as "Stopping…"): the old isAborting latch hid Stop until an idle that never came.
      expect(stop()).not.toBeNull();

      vi.advanceTimersByTime(5_001);
      await settle();
      expect(session.isProcessing).toBe(false);
      expect(session.messages.at(-1)!.content).toContain('did not confirm');

      deliver('copilot:delta', { sessionId: 'cp-1', content: 'late' });
      await settle();
      expect(session.isProcessing).toBe(false);
    } finally {
      vi.useRealTimers();
    }
  });
});

describe('CopilotChat input request', () => {
  it('puts the question back when the answer to it was not delivered', async () => {
    const { session, el } = await liveChat('cp-1');
    deliver('copilot:inputRequest', { sessionId: 'cp-1', question: 'Which branch?' });
    await settle();
    expect(session.pendingInputRequest).toEqual({ question: 'Which branch?' });

    typeAndSend(el, session, 'main');
    await settle();
    const [input] = sent('copilot:input');
    expect(input).toMatchObject({ sessionId: 'cp-1', content: 'main', correlationId: expect.any(String) });
    expect(session.pendingInputRequest).toBeNull();

    deliver('copilot:error', { sessionId: 'cp-1', correlationId: input.correlationId, error: 'Failed to send' });
    await settle();

    // The agent is still blocked on it: answerable again, with Stop available.
    expect(session.pendingInputRequest).toEqual({ question: 'Which branch?' });
    expect(session.isProcessing).toBe(true);
    expect(session.blockedOnUser).toBe(true);
  });

  it('an unrelated error does not bring an answered question back', async () => {
    const { session, el } = await liveChat('cp-1');
    deliver('copilot:inputRequest', { sessionId: 'cp-1', question: 'Which branch?' });
    await settle();
    typeAndSend(el, session, 'main');
    await settle();

    deliver('copilot:error', { sessionId: 'cp-1', error: 'something else' });
    await settle();
    expect(session.pendingInputRequest).toBeNull();
  });
});

// B01: tool calls used to be approved on the host without the user ever seeing them. They are
// now asked, here, and only an explicit click answers one.
describe('CopilotChat tool permission', () => {
  const request = (sessionId: string, requestId: string, detail = 'rm -rf ./build') => ({
    sessionId, requestId, kind: 'shell', title: 'Run a shell command', detail, intention: 'Clean up'
  });
  const card = (el: HTMLElement) => el.querySelector('[data-testid="copilot-permission"]');
  const click = (el: HTMLElement, id: string) =>
    (el.querySelector(`[data-testid="copilot-permission-${id}"]`) as HTMLButtonElement).click();

  it('shows the request, marks the chat blocked on the user, and sends only the clicked answer', async () => {
    const { session, el } = await liveChat('cp-1');
    deliver('copilot:permissionRequest', request('cp-1', 'perm-a'));
    await settle();

    expect(card(el)?.textContent).toContain('Run a shell command');
    expect(el.querySelector('[data-testid="copilot-permission-detail"]')?.textContent).toBe('rm -rf ./build');
    expect(session.blockedOnUser).toBe(true);
    expect(sent('copilot:permissionResponse')).toHaveLength(0);

    click(el, 'approve');
    await settle();
    expect(sent('copilot:permissionResponse')).toEqual([{ sessionId: 'cp-1', requestId: 'perm-a', decision: 'approve' }]);
    expect(card(el)).toBeNull();
    expect(session.blockedOnUser).toBe(false);
  });

  it.each([['deny', 'deny'], ['cancel', 'cancel']])('%s sends %s for that request', async (button, decision) => {
    const { el } = await liveChat('cp-1');
    deliver('copilot:permissionRequest', request('cp-1', 'perm-b'));
    await settle();
    click(el, button);
    await settle();
    expect(sent('copilot:permissionResponse')).toEqual([{ sessionId: 'cp-1', requestId: 'perm-b', decision }]);
  });

  it("ignores another chat's request", async () => {
    const { session, el } = await liveChat('cp-1');
    deliver('copilot:permissionRequest', request('cp-other', 'perm-x'));
    await settle();
    expect(card(el)).toBeNull();
    expect(session.blockedOnUser).toBe(false);
  });

  it('an undelivered answer puts the card back with the failure, and resolved clears it', async () => {
    const { el } = await liveChat('cp-1');
    deliver('copilot:permissionRequest', request('cp-1', 'perm-c'));
    await settle();
    click(el, 'approve');
    await settle();

    deliver('copilot:error', { sessionId: 'cp-1', requestId: 'perm-c', error: 'The permission answer was not delivered' });
    await settle();
    expect(el.querySelector('[data-testid="copilot-permission-failure"]')?.textContent).toContain('not delivered');

    deliver('copilot:permissionResolved', { sessionId: 'cp-1', requestId: 'perm-c', decision: 'released' });
    await settle();
    expect(card(el)).toBeNull();
  });

  it('refuses — never approves — a request raised by a turn the user stopped', async () => {
    const { session, el } = await liveChat('cp-1');
    session.settleTurnLocally('Stopped');
    deliver('copilot:permissionRequest', request('cp-1', 'perm-d'));
    await settle();
    expect(card(el)).toBeNull();
    expect(sent('copilot:permissionResponse')).toEqual([{ sessionId: 'cp-1', requestId: 'perm-d', decision: 'deny' }]);
  });

  it('a reattach replay decides nothing and shows only what the host says is still waiting', async () => {
    const session = createAiChatSession();
    session.open({});
    const el = mountChat(session, { attachSessionId: 'cp-9' });
    await settle();
    deliver('copilot:created', { sessionId: 'cp-9', correlationId: sent('copilot:attach')[0].correlationId });
    await settle();

    // History: one answered long ago, one still waiting.
    deliver('copilot:permissionRequest', request('cp-9', 'perm-old', 'old command'));
    deliver('copilot:permissionResolved', { sessionId: 'cp-9', requestId: 'perm-old', decision: 'approve' });
    deliver('copilot:permissionRequest', request('cp-9', 'perm-live', 'live command'));
    await settle();
    expect(card(el)).toBeNull();
    expect(sent('copilot:permissionResponse')).toHaveLength(0);

    deliver('copilot:attached', {
      sessionId: 'cp-9', busy: true, pendingPermissions: [request('cp-9', 'perm-live', 'live command')]
    });
    await settle();
    expect(el.querySelector('[data-testid="copilot-permission-detail"]')?.textContent).toBe('live command');
    expect(session.blockedOnUser).toBe(true);
    expect(sent('copilot:permissionResponse')).toHaveLength(0);

    click(el, 'deny');
    await settle();
    expect(sent('copilot:permissionResponse')).toEqual([{ sessionId: 'cp-9', requestId: 'perm-live', decision: 'deny' }]);
  });

  it('a recovered transcript presents nothing, whatever it replayed', async () => {
    const session = createAiChatSession();
    session.open({});
    const el = mountChat(session, { attachSessionId: 'cp-8' });
    await settle();
    deliver('copilot:created', { sessionId: 'cp-8', correlationId: sent('copilot:attach')[0].correlationId });
    deliver('copilot:permissionRequest', request('cp-8', 'perm-gone'));
    deliver('copilot:attached', { sessionId: 'cp-8', recovered: true, exited: true, pendingPermissions: [] });
    await settle();
    expect(card(el)).toBeNull();
    expect(session.blockedOnUser).toBe(false);
  });

  it('asks by default; the unrestricted mode is sent only when set explicitly', async () => {
    await liveChat('cp-1');
    expect(sent('copilot:create')[0]).not.toHaveProperty('permissionMode');
    await destroy();
    mockSend.mockReset();

    const session = createAiChatSession();
    session.open({});
    mountChat(session, { permissionMode: 'approveAll' });
    await settle();
    expect(sent('copilot:create')[0].permissionMode).toBe('approveAll');
  });
});
