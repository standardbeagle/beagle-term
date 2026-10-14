// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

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

// The bus is stubbed; the process store, rpc layer and agent-close are real, so the close is
// exercised down to the wire.
const { handlers, mockSend, toasts } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  toasts: [] as string[][]
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
vi.mock('$lib/stores/notifications.svelte', () => ({
  notificationStore: { showToast: (...args: string[]) => toasts.push(args) }
}));

import ClaudeChat from './ClaudeChat.svelte';
import { createAiChatSession, type AiChatSession } from '$lib/stores/ai-chat.svelte';
import { processStore } from '$lib/stores/process.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function mountChat(session: AiChatSession, props: Record<string, unknown> = {}) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ClaudeChat as never, {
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

/** Feeds JSONL records to a process's output stream, as the daemon does (base64 of the bytes). */
function output(processId: string, ...records: object[]) {
  const text = records.map((r) => JSON.stringify(r) + '\n').join('');
  deliver('process:output', { processId, data: btoa(text) });
}

async function settle() {
  await tick();
  await Promise.resolve();
  await tick();
}

function openSession(): AiChatSession {
  const session = createAiChatSession();
  session.open({});
  return session;
}

/** Spawns, and answers the spawn: a live chat bound to `processId`. */
async function liveChat(processId = 'proc-1', props: Record<string, unknown> = {}) {
  const session = openSession();
  mountChat(session, props);
  await settle();
  const spawn = sent('process:spawn')[0];
  deliver('process:spawned', { correlationId: spawn.correlationId, processId, pid: 1, sessionManagerId: 'sm-1' });
  output(processId, { type: 'system', subtype: 'init', session_id: 'cli-1', model: 'm' });
  await settle();
  return session;
}

beforeEach(() => {
  processStore.initialize();
});

afterEach(async () => {
  await destroy();
  host?.remove();
  host = null;
  processStore.cleanup();
  handlers.clear();
  mockSend.mockReset();
  toasts.length = 0;
});

describe('ClaudeChat close', () => {
  it('forgets the desktop record only once the kill is confirmed', async () => {
    const session = await liveChat('proc-1');
    mockSend.mockClear();

    session.close();
    await destroy();
    await settle();

    const [kill] = sent('process:kill');
    expect(kill).toMatchObject({ processId: 'proc-1', sessionManagerId: 'sm-1' });
    // Not yet: the kill has not been answered.
    expect(sent('desktop:forgetAttachment')).toEqual([]);

    deliver('process:killed', { processId: 'proc-1' });
    await settle();
    expect(sent('desktop:forgetAttachment')).toEqual([{ id: 'proc-1' }]);
    expect(toasts).toHaveLength(0);
  });

  it('keeps the record and tells the user when the kill is refused', async () => {
    const session = await liveChat('proc-1');
    mockSend.mockClear();

    session.close();
    await destroy();
    await settle();
    deliver('process:error', { error: 'bridge down', correlationId: sent('process:kill')[0].correlationId });
    await settle();

    expect(sent('desktop:forgetAttachment')).toEqual([]);
    expect(toasts).toHaveLength(1);
    expect(toasts[0][0]).toBe('Could not close the Claude chat');
  });

  it('does not try to close a process that already exited', async () => {
    const session = await liveChat('proc-1');
    deliver('process:exited', { processId: 'proc-1', exitCode: 0 });
    await settle();
    mockSend.mockClear();

    session.close();
    await destroy();
    await settle();

    expect(sent('process:kill')).toEqual([]);
    expect(toasts).toHaveLength(0);
  });

  it('an incidental unmount (not a close) stops nothing', async () => {
    await liveChat('proc-1');
    mockSend.mockClear();

    await destroy();
    await settle();

    expect(sent('process:kill')).toEqual([]);
    expect(sent('desktop:forgetAttachment')).toEqual([]);
  });
});

describe('ClaudeChat Stop and dialogs', () => {
  function send(text: string, session: AiChatSession) {
    session.inputValue = text;
    host!.querySelector('textarea')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
  }

  it('Stop ends the wait at once — there is no interrupt to ask for — and kills nothing', async () => {
    const session = await liveChat('proc-1');
    send('long job', session);
    await settle();
    expect(session.isProcessing).toBe(true);
    mockSend.mockClear();

    (host!.querySelector('[data-testid="chat-stop"]') as HTMLButtonElement).click();
    await settle();

    expect(session.isProcessing).toBe(false);
    expect(session.messages.at(-1)!.content).toContain('no interrupt');
    expect(sent('process:kill')).toEqual([]);

    // The stopped turn's late output is ignored until the CLI ends it.
    output('proc-1', { type: 'assistant', message: { content: [{ type: 'text', text: 'late' }], stop_reason: null } });
    await settle();
    expect(session.isProcessing).toBe(false);
    expect(session.messages.some((m) => m.content === 'late')).toBe(false);
    expect(session.turnAbandoned).toBe(true);

    output('proc-1', { type: 'result', subtype: 'success' });
    await settle();
    expect(session.turnAbandoned).toBe(false);
  });

  it('a prompt whose answer cannot be sent is still dismissed', async () => {
    const session = openSession();
    mountChat(session);
    await settle();
    // Never spawned: no process to send to.
    session.pendingQuestion = { question: 'Which?' };
    await settle();

    const cancel = [...host!.querySelectorAll('button')].find((b) => /cancel/i.test(b.textContent ?? ''));
    expect(cancel).toBeTruthy();
    cancel!.click();
    await settle();

    expect(session.pendingQuestion).toBeNull();
    expect(session.messages.at(-1)!.content).toContain('was not sent');
  });
});

describe('ClaudeChat reattach replay', () => {
  /** A chat reattaching to a running pipes process, as restore opens it. */
  async function reattach(props: Record<string, unknown> = {}) {
    const session = openSession();
    const el = mountChat(session, { attachProcessId: 'proc-a', ...props });
    await settle();
    deliver('process:attached', { processId: 'proc-a' });
    await settle();
    return { session, el };
  }

  const permission = { type: 'assistant:control_request', tool: 'Edit', path: '/x' };
  const question = { type: 'assistant:ask_user_question', question: 'Which file?' };

  it('does not auto-answer a replayed permission request', async () => {
    // --dangerously-skip-permissions auto-approves everything — LIVE. Replayed, the request was
    // answered long ago; answering again writes a stray response into the CLI's stdin.
    await reattach({ args: ['--dangerously-skip-permissions'] });
    mockSend.mockClear();

    output('proc-a', { type: 'system', subtype: 'init', session_id: 'cli-1' }, permission);
    await settle();

    expect(sent('process:input')).toEqual([]);
  });

  it('does not re-raise replayed permission or question prompts', async () => {
    const { session } = await reattach();

    output('proc-a', permission, question);
    await settle();

    expect(session.pendingPermission).toBeNull();
    expect(session.pendingQuestion).toBeNull();
    expect(session.blockedOnUser).toBe(false);
  });

  it('raises prompts again once the user has spoken in this window', async () => {
    const { session } = await reattach();
    output('proc-a', { type: 'system', subtype: 'init', session_id: 'cli-1' });
    await settle();

    // Anything after the user's own input is the CLI answering THIS window — live.
    session.inputValue = 'go on';
    const textarea = host!.querySelector('textarea')!;
    textarea.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    await settle();
    expect(sent('process:input').length).toBeGreaterThan(0);

    output('proc-a', question);
    await settle();
    expect(session.pendingQuestion).toEqual({ question: 'Which file?' });
  });

  it('raises a prompt that arrives after the replay burst has gone quiet', async () => {
    vi.useFakeTimers();
    try {
      const { session } = await reattach();
      output('proc-a', question);
      await settle();
      expect(session.pendingQuestion).toBeNull();

      // The burst is over; a CLI that was mid-turn now asks live.
      vi.advanceTimersByTime(2_000);
      output('proc-a', { type: 'assistant:ask_user_question', question: 'Live one?' });
      await settle();
      expect(session.pendingQuestion).toEqual({ question: 'Live one?' });
    } finally {
      vi.useRealTimers();
    }
  });

  it('a result clears any prompt still pending', async () => {
    const session = await liveChat('proc-1');
    output('proc-1', question);
    await settle();
    expect(session.pendingQuestion).not.toBeNull();

    output('proc-1', { type: 'result', subtype: 'success' });
    await settle();
    expect(session.pendingQuestion).toBeNull();
    expect(session.pendingPermission).toBeNull();
  });
});
