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

// The stores' SvelteMap too: Node picks the server build, a plain Map nothing reacts to.
vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});

import { mount, unmount, tick } from 'svelte';

// The bus is stubbed; the process store, rpc layer and agent-close are real, so the close is
// exercised down to the wire.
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
  getConnectionStatus: () => 'connected',
  onConnectionChange: (listener: (change: { status: string }) => void) => {
    linkListeners.add(listener);
    return () => linkListeners.delete(listener);
  },
  discardQueued: () => {}
}));
vi.mock('$lib/stores/notifications.svelte', () => ({
  notificationStore: { showToast: (...args: string[]) => toasts.push(args), record: () => ({}) }
}));

import ClaudeChat from './ClaudeChat.svelte';
import { createAiChatSession, type AiChatSession } from '$lib/stores/ai-chat.svelte';
import { chatPlaces } from '$lib/stores/chat-places.svelte';
import { processStore } from '$lib/stores/process.svelte';
import { agentTurns } from '$lib/stores/agent-turns.svelte';
import { claudeRests } from '$lib/stores/claude-rests.svelte';
import { settingsStore } from '$lib/stores/settings.svelte';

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

/** What this chat wrote to a process's stdin, decoded back into records. */
function inputs(processId: string): Record<string, any>[] {
  return sent('process:input')
    .filter((p) => p.processId === processId)
    .flatMap((p) => new TextDecoder().decode(Uint8Array.from(atob(p.data), (c) => c.charCodeAt(0)))
      .split('\n').filter((l) => l.trim()).map((l) => JSON.parse(l)));
}

/** A real-CLI permission prompt (`--permission-prompt-tool stdio`). */
function writePrompt(requestId: string, toolUseId = `toolu-${requestId}`) {
  return {
    type: 'control_request', request_id: requestId,
    request: { subtype: 'can_use_tool', tool_name: 'Write', input: { file_path: '/x', content: 'y' }, tool_use_id: toolUseId },
  };
}

/** A real-CLI question (`AskUserQuestion` through can_use_tool). */
function askPrompt(requestId: string, text: string, toolUseId = `toolu-${requestId}`) {
  return {
    type: 'control_request', request_id: requestId,
    request: { subtype: 'can_use_tool', tool_name: 'AskUserQuestion', input: { questions: [{ question: text }] }, tool_use_id: toolUseId },
  };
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
  linkListeners.clear();
  mockSend.mockReset();
  toasts.length = 0;
});

/**
 * The backend's reconcile reports a daemon that restarted under a process as `process:interrupted`
 * (reason `daemon-restarted`) — a casualty, not an exit. Inline terminals got the treatment
 * (inline-pty-interruption.ts); a /claude chat ignored it and sat "connected" on a pipe that no
 * longer existed, taking input nothing would ever read. It now becomes what restore makes of the
 * same casualty after a reload: read-only history with a standing notice and a Restart that
 * resumes the CLI's own conversation — and its record is KEPT.
 */
describe('ClaudeChat whose daemon restarted', () => {
  function interrupt(processId: string, extra: Record<string, unknown> = {}) {
    deliver('process:interrupted', {
      sessionManagerId: 'sm-1', processIds: [processId], reason: 'daemon-restarted', daemonInstanceId: 'd2', ...extra
    });
  }

  const RECORD_ARGV = [
    'claude', '-p', '--input-format', 'stream-json', '--output-format', 'stream-json', '--verbose',
    '--resume', '3de68b43-1c2d-4e5f-8a9b-0c1d2e3f4a5b'
  ];

  it('turns into a read-only casualty with a Resume from its record, and keeps its record', async () => {
    const onRestart = vi.fn();
    const session = await liveChat('proc-1', { onRestart, desktopId: 'desk-1' });
    expect(session.isConnected).toBe(true);

    // The daemon's record for the CLI rides the interruption (resumable).
    interrupt('proc-1', { resumable: { 'proc-1': { argv: RECORD_ARGV, cwd: '/src', synthesized: true } } });
    await settle();

    expect(session.isConnected).toBe(false);
    expect(session.isProcessing).toBe(false);
    const notice = host!.querySelector('[data-testid="recovered-transcript"]');
    expect(notice?.textContent).toContain('background service restarted');
    // Not an exit: nothing forgets the record a reload restores from.
    expect(sent('desktop:forgetAttachment')).toEqual([]);

    // Resume runs the record: its argv as given, in its directory.
    const restart = host!.querySelector('[data-testid="restart-recovered"]') as HTMLButtonElement;
    expect(restart.textContent?.trim()).toBe('Resume');
    restart.click();
    await settle();
    expect(onRestart).toHaveBeenCalledWith(expect.objectContaining({ resumeArgv: RECORD_ARGV, cwd: '/src' }));
  });

  it('offers Start over when the daemon kept no record', async () => {
    const onRestart = vi.fn();
    await liveChat('proc-1', { onRestart, desktopId: 'desk-1' });
    interrupt('proc-1');
    await settle();
    // The background transcript read answers with no record either.
    for (const m of sent('process:transcript')) {
      deliver('process:transcript:result', { correlationId: m.correlationId, result: { found: false } });
    }
    await settle();

    const restart = host!.querySelector('[data-testid="restart-recovered"]') as HTMLButtonElement;
    expect(restart.textContent?.trim()).toBe('Start over');
    restart.click();
    await settle();
    const init = onRestart.mock.calls[0][0];
    expect(init.resumeArgv).toBeUndefined();
    expect(init.resumeSessionId).toBeUndefined();
  });

  it('a record found by the transcript read turns Start over into Resume', async () => {
    const onRestart = vi.fn();
    await liveChat('proc-1', { onRestart, desktopId: 'desk-1' });
    interrupt('proc-1');
    await settle();
    const [read] = sent('process:transcript');
    deliver('process:transcript:result', {
      correlationId: read.correlationId,
      result: { found: true, cwd: '/src', resume: { argv: RECORD_ARGV, cwd: '/src', synthesized: true } }
    });
    await settle();
    const restart = host!.querySelector('[data-testid="restart-recovered"]') as HTMLButtonElement;
    expect(restart.textContent?.trim()).toBe('Resume');
  });

  it.each([
    ['while the old chat is still drawn', false],
    ['after the old chat is gone', true]
  ])('the automatic resume does not restart a chat the user already restarted (%s)', async (_when, unmounts) => {
    const onRestart = vi.fn();
    await liveChat('proc-1', { onRestart, desktopId: 'desk-1' });
    // Cut off mid-turn, so it resumes by itself, once the read of its record has answered.
    interrupt('proc-1', { continuable: { 'proc-1': { restart: true, continue: true, back: 'conversation' } } });
    await settle();
    const [read] = sent('process:transcript');
    expect(onRestart).not.toHaveBeenCalled();

    // The user does not wait for it.
    (host!.querySelector('[data-testid="restart-recovered"]') as HTMLButtonElement).click();
    if (unmounts) await destroy();
    expect(onRestart).toHaveBeenCalledOnce();

    deliver('process:transcript:result', {
      correlationId: read.correlationId,
      result: { found: true, cwd: '/src', resume: { argv: RECORD_ARGV, cwd: '/src', synthesized: true } }
    });
    await settle();
    await settle();
    expect(onRestart).toHaveBeenCalledOnce();
  });

  it.each([
    ['comes back as its conversation', { restart: true, continue: true, back: 'conversation' }, 1],
    ['does not come back', { restart: false, continue: false, why: 'not-run-again', back: 'none' }, 0],
    ['restarts, without saying what that means (an older one)', { restart: true, continue: true }, 0]
  ])('with a resume record, the server says it %s', async (_what, verdict, resumes) => {
    const onRestart = vi.fn();
    await liveChat('proc-1', { onRestart, desktopId: 'desk-1' });
    interrupt('proc-1', {
      resumable: { 'proc-1': { argv: RECORD_ARGV, cwd: '/src', synthesized: true } }, continuable: { 'proc-1': verdict }
    });
    await settle();
    const [read] = sent('process:transcript');
    if (read) deliver('process:transcript:result', { correlationId: read.correlationId, result: { found: true, cwd: '/src' } });
    await settle();
    await settle();
    expect(onRestart).toHaveBeenCalledTimes(resumes);
    // Not by itself is still on offer.
    if (!resumes) expect(host!.querySelector('[data-testid="restart-recovered"]')?.textContent?.trim()).toBe('Resume');
  });

  it('ignores an interruption of another process, and a reason that is not a restart', async () => {
    const session = await liveChat('proc-1');
    interrupt('proc-OTHER');
    deliver('process:interrupted', { sessionManagerId: 'sm-1', processIds: ['proc-1'], reason: 'something-else' });
    await settle();
    expect(session.isConnected).toBe(true);
    expect(host!.querySelector('[data-testid="recovered-transcript"]')).toBeNull();
  });

  it('taken off the desktop as dead, it discards nothing its host keeps', async () => {
    const session = await liveChat('proc-1');
    interrupt('proc-1');
    await settle();
    expect(session.agentMayRun).toBe(false);

    session.keepOnHost = true;
    session.close();
    await destroy();
    await settle();

    expect(sent('process:kill')).toEqual([]);
    expect(sent('process:transcript').filter((m) => m.forget)).toEqual([]);
  });

  it('closing it discards the persisted stream instead of killing a process that is gone', async () => {
    const session = await liveChat('proc-1');
    interrupt('proc-1');
    await settle();

    session.close();
    await destroy();
    await settle();

    expect(sent('process:kill')).toEqual([]);
    // Reading the transcript for its spawn directory is not a discard; only `forget` is.
    expect(sent('process:transcript').filter((m) => m.forget)).toEqual([
      expect.objectContaining({ processId: 'proc-1', sessionManagerId: 'sm-1', forget: true })
    ]);
  });

  it('a remount shows it as it is, rather than rebinding a pipe that no longer exists', async () => {
    const session = await liveChat('proc-1', { onRestart: vi.fn() });
    interrupt('proc-1');
    await settle();

    await destroy();
    mountChat(session, { onRestart: vi.fn() });
    await settle();

    expect(session.isConnected).toBe(false);
    expect(host!.querySelector('[data-testid="recovered-transcript"]')?.textContent).toContain('background service restarted');
  });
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

  it('an exit keeps the record; Close then discards the kept transcript instead of killing', async () => {
    const session = await liveChat('proc-1');
    mockSend.mockClear();
    deliver('process:exited', { processId: 'proc-1', exitCode: 0 });
    await settle();
    // The daemon kept the conversation past the exit; only the user's Close forgets it.
    expect(sent('desktop:forgetAttachment')).toEqual([]);

    session.close();
    await destroy();
    await settle();

    expect(sent('process:kill')).toEqual([]);
    const [forget] = sent('process:transcript');
    expect(forget).toMatchObject({ processId: 'proc-1', sessionManagerId: 'sm-1', forget: true });
    expect(sent('desktop:forgetAttachment')).toEqual([]);
    deliver('process:transcript:result', { correlationId: forget.correlationId, result: { found: true } });
    await settle();
    expect(sent('desktop:forgetAttachment')).toEqual([{ id: 'proc-1' }]);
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

describe('ClaudeChat whose CLI ended by itself', () => {
  const notice = () => host!.querySelector('[data-testid="recovered-transcript"]');
  const offer = () => host!.querySelector<HTMLButtonElement>('[data-testid="restart-recovered"]');

  it('says why and offers to start over at once, in its own directory, and keeps what was typed', async () => {
    const onRestart = vi.fn();
    const session = await liveChat('proc-1', { args: ['--model', 'm'], onRestart });
    session.inputValue = 'not sent yet';
    deliver('process:exited', { processId: 'proc-1', exitCode: 3 });
    await settle();

    expect(notice()?.textContent).toContain('This Claude session ended with exit code 3.');
    expect(offer()?.textContent?.trim()).toBe('Start over');
    expect(host!.querySelector<HTMLTextAreaElement>('.input-area textarea')!.value).toBe('not sent yet');

    offer()!.click();
    await settle();
    const [asked] = sent('process:transcript');
    expect(asked).toMatchObject({ processId: 'proc-1', sessionManagerId: 'sm-1' });
    expect(onRestart).not.toHaveBeenCalled();
    expect(offer()).toBeNull();
    expect(notice()?.textContent).toContain('Starting over');
    // The record is forgotten two seconds after the exit: one that is still there is not used.
    deliver('process:transcript:result', { correlationId: asked.correlationId, result: {
      found: true, cwd: '/src', resume: { kind: 'argv', argv: ['claude', '--output-format', 'stream-json', '--resume', 'cli-1'] }
    } });
    await settle();
    await settle();
    expect(onRestart).toHaveBeenCalledExactlyOnceWith({ args: ['--model', 'm'], cwd: '/src', continueOf: 'proc-1' });
  });

  it('gives no code where none is known', async () => {
    await liveChat('proc-1', { onRestart: vi.fn() });
    deliver('process:exited', { processId: 'proc-1', exitCode: -1, exitCodeKnown: false });
    await settle();
    expect(notice()?.textContent).toContain('This Claude session ended.');
    expect(offer()).not.toBeNull();
  });

  it('still offers it after a desktop switch', async () => {
    const session = await liveChat('proc-1', { onRestart: vi.fn() });
    deliver('process:exited', { processId: 'proc-1', exitCode: 3 });
    await settle();
    await destroy();
    mountChat(session, { onRestart: vi.fn() });
    await settle();
    expect(notice()?.textContent).toContain('exit code 3');
    expect(offer()?.textContent?.trim()).toBe('Start over');
  });

  it.each([['in front', false], ['while no chat was mounted', true]])(
    'offers nothing for a CLI that its stopping server took along %s', async (_, hidden) => {
      const session = await liveChat('proc-1', { onRestart: vi.fn() });
      if (hidden) await destroy();
      deliver('process:exited', { processId: 'proc-1', exitCode: 143, serverStopping: true });
      if (hidden) mountChat(session, { onRestart: vi.fn() });
      await settle();
      expect(session.isConnected).toBe(false);
      expect(offer()).toBeNull();
    });

  it('says so when a CLI ended with no known code while no chat was mounted', async () => {
    const session = await liveChat('proc-1', { onRestart: vi.fn() });
    await destroy();
    deliver('process:exited', { processId: 'proc-1', exitCode: -1, exitCodeKnown: false });
    mountChat(session, { onRestart: vi.fn() });
    await settle();
    expect(session.isConnected).toBe(false);
    expect(offer()?.textContent?.trim()).toBe('Start over');
  });

  it('offers nothing in another window when the chat goes on in a terminal, also after a desktop switch', async () => {
    const session = await liveChat('proc-1', { onRestart: vi.fn() });
    deliver('process:exited', { processId: 'proc-1', exitCode: 143, handedOver: true });
    await settle();
    expect(offer()).toBeNull();
    deliver('process:handover', { processId: 'proc-1', handover: { state: 'terminal', sessionId: 'u', cwd: '/w', terminalProcessId: 'term-1', terminalLive: true, canReturn: false } });
    await settle();
    await destroy();
    mountChat(session, { onRestart: vi.fn() });
    await settle();
    expect(session.agentExit).toBeNull();
    expect(host!.textContent).not.toContain('Start over');
  });

  it('offers nothing for a CLI that never came up', async () => {
    const session = openSession();
    mountChat(session, { onRestart: vi.fn() });
    await settle();
    deliver('process:spawned', { correlationId: sent('process:spawn')[0].correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });
    deliver('process:exited', { processId: 'proc-1', exitCode: 1 });
    await settle();
    expect(session.status).toBe('Exited (1)');
    expect(offer()).toBeNull();
  });
});

describe('ClaudeChat ready wait (spawned, no init yet)', () => {
  const failure = () => host!.querySelector('[data-testid="reattach-failure"]');

  /** Spawns and answers the spawn, but the CLI never sends its init. */
  async function spawnedNotReady(processId = 'proc-1') {
    const session = openSession();
    mountChat(session);
    await settle();
    const spawn = sent('process:spawn')[0];
    deliver('process:spawned', { correlationId: spawn.correlationId, processId, pid: 1, sessionManagerId: 'sm-1' });
    await settle();
    return session;
  }

  it('a CLI that never reports ready ends in a stated failure; output restarts the budget', async () => {
    vi.useFakeTimers();
    try {
      const session = await spawnedNotReady('proc-1');
      vi.advanceTimersByTime(44_000);
      // Alive and talking, just not ready yet: the budget is on silence, not on duration.
      output('proc-1', { type: 'system', subtype: 'hook_started' });
      vi.advanceTimersByTime(44_000);
      await settle();
      expect(failure()).toBeNull();

      vi.advanceTimersByTime(2_000);
      await settle();
      expect(failure()?.textContent).toContain('never reported ready');
      expect(session.isConnected).toBe(false);
    } finally {
      vi.useRealTimers();
    }
  });

  it('Retry kills the stuck CLI before spawning a new one, and the new one can come up', async () => {
    vi.useFakeTimers();
    try {
      const session = await spawnedNotReady('proc-1');
      vi.advanceTimersByTime(45_001);
      await settle();
      mockSend.mockClear();

      (failure()!.querySelector('.reattach-retry') as HTMLButtonElement).click();
      await settle();
      const order = mockSend.mock.calls.map((c) => c[0]);
      expect(order.indexOf('process:kill')).toBeGreaterThanOrEqual(0);
      expect(order.indexOf('process:kill')).toBeLessThan(order.indexOf('process:spawn'));
      expect(sent('process:kill')[0]).toMatchObject({ processId: 'proc-1', sessionManagerId: 'sm-1' });
      expect(failure()).toBeNull();

      const respawn = sent('process:spawn')[0];
      deliver('process:spawned', { correlationId: respawn.correlationId, processId: 'proc-2', pid: 2, sessionManagerId: 'sm-1' });
      output('proc-2', { type: 'system', subtype: 'init', session_id: 'cli-2', model: 'm' });
      vi.advanceTimersByTime(60_000);
      await settle();
      expect(session.sessionId).toBe('proc-2');
      expect(session.isConnected).toBe(true);
      expect(failure()).toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });

  it('a link drop before the init ends the wait the same way', async () => {
    await spawnedNotReady('proc-1');
    for (const l of [...linkListeners]) l({ status: 'disconnected' });
    await settle();
    expect(failure()?.textContent).toContain('never reported ready');
  });

  /** The real CLI sends no init until it has a prompt; `initialize` it answers at once. */
  function answerInitialize(processId = 'proc-1') {
    const asked = inputs(processId).find((r) => r.type === 'control_request' && r.request.subtype === 'initialize')!;
    output(processId, { type: 'control_response', response: { subtype: 'success', request_id: asked.request_id, response: {} } });
  }

  it("the CLI's answer to initialize makes the chat ready, with no init", async () => {
    vi.useFakeTimers();
    try {
      const session = await spawnedNotReady('proc-1');
      expect(session.isConnected).toBe(false);
      // Hooks speak before the answer does.
      output('proc-1', { type: 'system', subtype: 'hook_started' });
      answerInitialize();
      await settle();
      expect(session.isConnected).toBe(true);
      vi.advanceTimersByTime(120_000);
      await settle();
      expect(failure()).toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });

  it('/claude <prompt> sends the prompt on that answer, and once: the init it brings sends nothing', async () => {
    mountChat(openSession(), { initialPrompt: 'do it' });
    await settle();
    deliver('process:spawned', { correlationId: sent('process:spawn')[0].correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });
    await settle();
    const prompts = () => inputs('proc-1').filter((r) => r.type === 'user');
    expect(prompts()).toHaveLength(0);
    answerInitialize();
    await settle();
    expect(prompts()).toHaveLength(1);
    output('proc-1', { type: 'system', subtype: 'init', session_id: 'cli-1', model: 'm' });
    await settle();
    expect(prompts()).toHaveLength(1);
  });

  it('an init in time arms nothing', async () => {
    vi.useFakeTimers();
    try {
      const session = await liveChat('proc-1');
      vi.advanceTimersByTime(120_000);
      await settle();
      expect(session.isConnected).toBe(true);
      expect(failure()).toBeNull();
      // Nor does a later link drop: the wait ended with the init.
      for (const l of [...linkListeners]) l({ status: 'disconnected' });
      await settle();
      expect(failure()).toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });
});

describe('ClaudeChat Stop and dialogs', () => {
  function send(text: string, session: AiChatSession) {
    session.inputValue = text;
    host!.querySelector('textarea')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
  }

  it('Stop sends the CLI an interrupt, and the turn ends on the CLI\'s own result', async () => {
    const session = await liveChat('proc-1');
    send('long job', session);
    await settle();
    expect(session.isProcessing).toBe(true);
    mockSend.mockClear();

    const stop = host!.querySelector('[data-testid="chat-stop"]') as HTMLButtonElement;
    stop.click();
    await settle();

    const [interrupt] = inputs('proc-1');
    expect(interrupt).toMatchObject({ type: 'control_request', request: { subtype: 'interrupt' } });
    expect(typeof interrupt.request_id).toBe('string');
    expect(sent('process:kill')).toEqual([]);
    // Waiting on the CLI, not settled locally.
    expect(session.isProcessing).toBe(true);
    expect(stop.textContent).toContain('Stopping');

    output('proc-1',
      { type: 'control_response', response: { subtype: 'success', request_id: interrupt.request_id, response: {} } },
      { type: 'user', message: { role: 'user', content: [{ type: 'text', text: '[Request interrupted by user]' }] } },
      { type: 'result', subtype: 'success' });
    await settle();

    expect(session.isProcessing).toBe(false);
    expect(session.messages.some((m) => /did not confirm/.test(m.content))).toBe(false);
  });

  it('an interrupt the CLI never confirms is settled locally after the stop deadline', async () => {
    vi.useFakeTimers();
    try {
      const session = await liveChat('proc-1');
      send('long job', session);
      await settle();
      (host!.querySelector('[data-testid="chat-stop"]') as HTMLButtonElement).click();
      await settle();

      vi.advanceTimersByTime(6_000);
      await settle();
      expect(session.isProcessing).toBe(false);
      expect(session.messages.at(-1)!.content).toContain('did not confirm');

      // The stopped turn's late output is ignored until the CLI ends it.
      output('proc-1', { type: 'assistant', message: { content: [{ type: 'text', text: 'late' }], stop_reason: null } });
      await settle();
      expect(session.messages.some((m) => m.content === 'late')).toBe(false);
      output('proc-1', { type: 'result', subtype: 'success' });
      await settle();
      expect(session.turnAbandoned).toBe(false);
    } finally {
      vi.useRealTimers();
    }
  });

  it('Approve answers the CLI\'s own request id with the proposed input', async () => {
    const session = await liveChat('proc-1');
    output('proc-1', writePrompt('req-7'));
    await settle();
    expect(session.pendingPermission?.tool).toBe('Write');
    mockSend.mockClear();

    const approve = [...host!.querySelectorAll('button')].find((b) => /approve/i.test(b.textContent ?? ''))!;
    approve.click();
    await settle();

    expect(inputs('proc-1')).toEqual([{
      type: 'control_response',
      response: { subtype: 'success', request_id: 'req-7',
        response: { behavior: 'allow', updatedInput: { file_path: '/x', content: 'y' } } },
    }]);
    expect(session.pendingPermission).toBeNull();
  });

  it('a prompt the interrupt voided is withdrawn', async () => {
    const session = await liveChat('proc-1');
    output('proc-1', writePrompt('req-8'));
    await settle();
    expect(session.pendingPermission).not.toBeNull();

    output('proc-1', { type: 'control_cancel_request', request_id: 'req-8' });
    await settle();
    expect(session.pendingPermission).toBeNull();
  });

  it('refuses a control request it does not implement instead of leaving the CLI waiting', async () => {
    await liveChat('proc-1');
    mockSend.mockClear();
    output('proc-1', { type: 'control_request', request_id: 'h-1', request: { subtype: 'hook_callback' } });
    await settle();
    expect(inputs('proc-1')).toEqual([{
      type: 'control_response', response: { subtype: 'error', request_id: 'h-1', error: 'Unsupported control request: hook_callback' },
    }]);
  });

  describe('what Claude did and does', () => {
    const says = (id: string, block: object, extra: object = {}) =>
      ({ type: 'assistant', message: { id, content: [block], stop_reason: null }, parent_tool_use_id: null, ...extra });
    const call = (id: string, name: string, input: object, extra: object = {}) => says('m-' + id, { type: 'tool_use', id, name, input }, extra);
    const answer = (id: string, content: string) =>
      ({ type: 'user', message: { role: 'user', content: [{ type: 'tool_result', tool_use_id: id, content }] } });
    const piece = (text: string) => ({ type: 'stream_event', event: { type: 'content_block_delta', index: 0, delta: { type: 'text_delta', text } } });
    const init = (extra: object = {}) => ({ type: 'system', subtype: 'init', session_id: 's', ...extra });
    const lines = () => [...host!.querySelectorAll<HTMLElement>('[data-testid="chat-work"]')];
    const statusText = () => host!.querySelector('.status')!.textContent!.trim();

    it('shows text while it is written', async () => {
      await liveChat('proc-1');
      output('proc-1', { type: 'stream_event', event: { type: 'message_start', message: { id: 'm1' } } },
        { type: 'stream_event', event: { type: 'content_block_start', index: 0, content_block: { type: 'text' } } }, piece('Half an ans'));
      await settle();
      expect(host!.querySelector('.message.assistant')!.textContent).toContain('Half an ans');
    });

    it('keeps each call as a folded line, opened by a click, and all of them by Ctrl+O', async () => {
      await liveChat('proc-1');
      output('proc-1', call('t1', 'Bash', { command: 'npm test' }), answer('t1', '12 passed'), call('t2', 'Bash', { command: 'ls' }), answer('t2', 'a.txt'));
      await settle();
      expect(lines().map((l) => l.textContent!.includes('npm test'))).toEqual([true, false]);
      expect(host!.textContent).not.toContain('12 passed');
      lines()[0].querySelector('button')!.click();
      await settle();
      expect(host!.textContent).toContain('12 passed');
      const ctrlO = () => host!.querySelector('textarea')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'o', ctrlKey: true, bubbles: true, cancelable: true }));
      ctrlO();
      await settle();
      expect(host!.querySelectorAll('[data-testid="chat-work-detail"]')).toHaveLength(2);
      ctrlO();
      await settle();
      expect(host!.querySelectorAll('[data-testid="chat-work-detail"]')).toHaveLength(0);
    });

    it('caps a long output, with a way to see all of it', async () => {
      await liveChat('proc-1');
      output('proc-1', call('t1', 'Bash', { command: 'seq 100' }), answer('t1', Array.from({ length: 100 }, (_, i) => `row ${i + 1}`).join('\n')));
      await settle();
      lines()[0].querySelector('button')!.click();
      await settle();
      expect(host!.textContent).not.toContain('row 100');
      [...host!.querySelectorAll('button')].find((b) => b.textContent!.trim() === 'Show all 100 lines')!.click();
      await settle();
      expect(host!.textContent).toContain('row 100');
    });

    it('says that it waits while a call needs the user, and which subagent asks', async () => {
      await liveChat('proc-1');
      output('proc-1', call('a', 'Agent', { description: 'write the file', subagent_type: 'writer', prompt: 'Write.' }),
        call('w', 'Write', { file_path: '/x', content: 'y' }, { parent_tool_use_id: 'a' }), call('b', 'Bash', { command: 'ls' }), writePrompt('r1', 'w'));
      await settle();
      expect(statusText()).toBe('Waiting for you: Write');
      expect(host!.querySelector('[data-testid="permission-asked-by"]')!.textContent).toContain('writer: write the file');
      expect(lines()[0].dataset.state).toBe('waiting');
    });

    it('does not call a call running that comes after the one the user must answer about', async () => {
      await liveChat('proc-1');
      output('proc-1', call('w', 'Write', { file_path: '/x', content: 'y' }), call('b', 'Bash', { command: 'npm test' }), writePrompt('r1', 'w'));
      await settle();
      expect(lines().map((l) => l.dataset.state)).toEqual(['waiting', 'next']);
      expect(lines()[1].textContent).toContain('not started');
    });

    describe('and the user decided', () => {
      const deniedPrompt = (requestId: string, tool: string, toolUseId: string, input: object) => ({
        type: 'control_request', request_id: requestId, request: { subtype: 'can_use_tool', tool_name: tool, input, tool_use_id: toolUseId }
      });
      const failed = (id: string, content: string) =>
        ({ type: 'user', message: { role: 'user', content: [{ type: 'tool_result', tool_use_id: id, is_error: true, content }] } });
      const clickOn = async (text: string) => {
        [...host!.querySelectorAll('button')].find((b) => b.textContent!.includes(text))!.click();
        await settle();
      };
      const lastAnswer = () => inputs('proc-1').at(-1)!.response.response;

      it('says "Denied by you" of a call they said no to, and not that it failed', async () => {
        await liveChat('proc-1');
        output('proc-1', call('b', 'Bash', { command: 'npm test' }), deniedPrompt('r1', 'Bash', 'b', { command: 'npm test' }));
        await settle();
        await clickOn('Deny');
        output('proc-1', failed('b', lastAnswer().message));
        await settle();
        expect(lines()[0].dataset.state).toBe('denied');
        expect(lines()[0].textContent).toContain('Denied by you');
        expect(lines()[0].textContent).not.toContain('failed');
      });

      it('denies with Escape in the card, and lets the turn go on', async () => {
        const session = await liveChat('proc-1');
        session.isProcessing = true;
        output('proc-1', call('b', 'Bash', { command: 'npm test' }), deniedPrompt('r1', 'Bash', 'b', { command: 'npm test' }));
        await settle();
        expect(session.isProcessing, 'a turn runs, so Escape outside the card would stop it').toBe(true);
        const escape = (isComposing: boolean) => host!.querySelector('.permission-overlay')!
          .dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', isComposing, bubbles: true, cancelable: true }));
        const before = inputs('proc-1').length;
        escape(true);
        await settle();
        expect(inputs('proc-1'), 'the key was the input method\'s').toHaveLength(before);
        escape(false);
        await settle();
        expect(lastAnswer()).toMatchObject({ behavior: 'deny' });
        expect(inputs('proc-1').filter((r) => r.request?.subtype === 'interrupt')).toEqual([]);
      });

      it('shows a changed plan with what is different before it can be approved, and keeps the approved one in the chat', async () => {
        await liveChat('proc-1');
        const first = { plan: '- one' }, second = { plan: '- one\n- two' };
        output('proc-1', call('p1', 'ExitPlanMode', first), deniedPrompt('r1', 'ExitPlanMode', 'p1', first));
        await settle();
        await clickOn('Change the plan');
        const reason = host!.querySelector<HTMLTextAreaElement>('[data-testid="permission-reason"]')!;
        reason.value = 'add two';
        reason.dispatchEvent(new Event('input', { bubbles: true }));
        await settle();
        await clickOn('Ask for this change');
        expect(lastAnswer()).toMatchObject({ behavior: 'deny', message: expect.stringContaining('add two') });

        output('proc-1', failed('p1', lastAnswer().message), call('p2', 'ExitPlanMode', second), deniedPrompt('r2', 'ExitPlanMode', 'p2', second));
        await settle();
        expect(host!.textContent).toContain('Waiting for you: plan');
        const card = host!.querySelector('.permission-card')!;
        expect(card.querySelector('.row.added')!.textContent).toContain('- two');
        await new Promise((done) => setTimeout(done, 0));
        await clickOn('Approve and ask for each edit');
        expect(lastAnswer()).toMatchObject({ behavior: 'allow', updatedPermissions: [{ type: 'setMode', mode: 'default', destination: 'session' }] });
        output('proc-1', answer('p2', 'User has approved your plan.'), { type: 'result', subtype: 'success', is_error: false });
        await settle();
        const kept = host!.querySelectorAll('[data-testid="chat-work-stays"]');
        expect(kept).toHaveLength(1);
        expect(kept[0].textContent).toContain('two');
      });

      it('keeps every question with its answer', async () => {
        await liveChat('proc-1');
        const questions = [{ question: 'Colour?', options: [] }, { question: 'Size?', options: [] }];
        output('proc-1', call('q', 'AskUserQuestion', { questions }),
          { ...answer('q', 'answered'), tool_use_result: { questions, answers: { 'Colour?': 'Red', 'Size?': 'Large' } } });
        await settle();
        expect(host!.querySelector('[data-testid="answers"]')!.textContent).toBe('Colour?RedSize?Large');
      });
    });

    it('stays ready while a subagent goes on after the turn', async () => {
      await liveChat('proc-1');
      output('proc-1', call('a', 'Agent', { description: 'look', subagent_type: 'Explore', prompt: 'Look.', run_in_background: true }),
        { type: 'user', message: { role: 'user', content: [{ type: 'tool_result', tool_use_id: 'a', content: 'started' }] }, tool_use_result: { status: 'async_launched' } },
        { type: 'result', subtype: 'success', is_error: false, usage: { input_tokens: 1, output_tokens: 1 } });
      await settle();
      expect(statusText()).toBe('Ready');
      output('proc-1', call('b', 'Bash', { command: 'ls' }, { parent_tool_use_id: 'a' }), answer('b', 'x'));
      await settle();
      expect(statusText()).toBe('Ready');
    });

    it('reads a file the user attached without asking, and asks for any other', async () => {
      const session = await liveChat('proc-1');
      const PATH = '/state/pasted-files/a1/shot.png';
      session.attachments.items = [{ id: 'f', name: 'shot.png', size: 2, state: 'complete', sent: 2, error: null, file: { path: PATH, name: 'shot.png', bytes: 2 } }] as never;
      session.attachments.take();
      const read = (id: string, tool: string, file_path: string) => ({
        type: 'control_request', request_id: id, request: { subtype: 'can_use_tool', tool_name: tool, input: { file_path }, tool_use_id: `t-${id}` }
      });
      output('proc-1', read('r1', 'Read', PATH));
      await settle();
      expect(session.pendingPermission).toBeNull();
      expect(inputs('proc-1').at(-1)!.response.response.behavior).toBe('allow');
      for (const [id, tool, path] of [['r2', 'Read', `${PATH}/../../../etc/passwd`], ['r3', 'Edit', PATH]]) {
        output('proc-1', read(id, tool, path));
        await settle();
        expect(session.pendingPermission?.requestId, `${tool} ${path}`).toBe(id);
        session.pendingPermission = null;
        await settle();
      }
    });

    it('tells a screen reader of a request, the end of a turn and a failure, and not of the answer while it is written', async () => {
      await liveChat('proc-1');
      const news = () => host!.querySelector('[data-testid="chat-news"]')!.textContent;
      const heard: (string | null)[] = [news()];
      const box = host!.querySelector<HTMLTextAreaElement>('.input-area textarea')!;
      const say = async (text: string) => {
        box.value = text;
        box.dispatchEvent(new Event('input', { bubbles: true }));
        box.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
        await settle();
      };
      await say('go');
      output('proc-1', { type: 'assistant', message: { id: 'm1', content: [{ type: 'text', text: 'Writing this' }], stop_reason: null } });
      await settle();
      heard.push(news());
      output('proc-1', call('w', 'Write', { file_path: '/x', content: 'y' }), writePrompt('r1', 'w'));
      await settle();
      heard.push(news());
      output('proc-1', answer('w', 'ok'), { type: 'result', subtype: 'success', is_error: false, usage: { input_tokens: 1, output_tokens: 1 } });
      await settle();
      heard.push(news());
      await say('again');
      output('proc-1', { type: 'result', subtype: 'error_during_execution', is_error: true, errors: ['The disk is full'] });
      await settle();
      heard.push(news());
      expect(heard).toEqual(['', '', 'Claude asks for your approval: Write', 'Claude has finished', "Claude's turn failed"]);
      // One voice: the ring does not say it a second time.
      expect(host!.querySelectorAll('.ai-chat > .sr-only')).toHaveLength(0);
    });

    it('does not name a subagent for a call of Claude itself', async () => {
      await liveChat('proc-1');
      output('proc-1', call('w', 'Write', { file_path: '/x', content: 'y' }), writePrompt('r1', 'w'));
      await settle();
      expect(host!.querySelector('[data-testid="permission-asked-by"]')).toBeNull();
    });

    it('says which model answers when it is not the chosen one, once, and names none it does not know', async () => {
      const session = await liveChat('proc-1');
      const notes = () => session.messages.filter((m) => m.role === 'system').map((m) => m.content);
      const text = (id: string, model: string) =>
        ({ type: 'assistant', message: { id, model, content: [{ type: 'text', text: id }], stop_reason: null } });
      output('proc-1', init({ model: 'claude-haiku-5-5-20260901', permissionMode: 'plan' }), text('m1', 'claude-haiku-5-5'), text('m2', '<synthetic>'));
      await settle();
      expect(notes()).toEqual([]);
      output('proc-1', text('m3', 'claude-sonnet-5-6'), text('m4', 'claude-sonnet-5-6'));
      await settle();
      expect(notes()).toEqual(['Claude answers with Sonnet 5.6 in plan mode, not with Haiku 5.5, the model this chat is set to.']);
      expect(session.messages.some((m) => 'failed' in m)).toBe(false);
      expect(host!.textContent).not.toContain('synthetic');
    });

    it('does not say "unknown" for a model it has not heard of yet', async () => {
      await liveChat('proc-1');
      output('proc-1', init());
      await settle();
      expect(statusText()).not.toContain('unknown');
    });

    it('shows the same work from a stored record, and nothing of it as still going on', async () => {
      const session = openSession();
      mountChat(session, { attachProcessId: 'proc-1', recovered: true });
      await settle();
      const records = [call('t1', 'Bash', { command: 'npm test' }), answer('t1', '12 passed'), call('t2', 'Bash', { command: 'sleep 9' })];
      deliver('process:transcript:result', {
        correlationId: sent('process:transcript')[0].correlationId,
        result: { found: true, cwd: '/src', chunks: records.map((r) => btoa(JSON.stringify(r) + '\n')) }
      });
      await settle();
      expect(lines().map((l) => l.dataset.state)).toEqual(['done', 'interrupted']);
      expect(statusText()).toContain('Saved record');
    });

    it('marks an interrupted answer', async () => {
      await liveChat('proc-1');
      output('proc-1', says('m1', { type: 'text', text: 'Half' }, { aborted: true }),
        { type: 'result', subtype: 'error_during_execution', is_error: true, terminal_reason: 'aborted_streaming', usage: { input_tokens: 0, output_tokens: 0 } });
      await settle();
      expect(host!.querySelectorAll('[data-testid="chat-interrupted"]')).toHaveLength(1);
      expect(host!.querySelector('.message-usage')).toBeNull();
    });
  });

  describe('what the CLI says in a turn', () => {
    // Records of one real turn (CLI 2.1.358): one content block each, blocks of a message under its id, stop_reason always null.
    const say = (id: string, text: string, extra: object = {}) =>
      ({ type: 'assistant', message: { id, content: [{ type: 'text', text }], stop_reason: null }, parent_tool_use_id: null, ...extra });
    const tool = (id: string, toolId: string) =>
      ({ type: 'assistant', message: { id, content: [{ type: 'tool_use', id: toolId, name: 'Bash', input: { command: 'echo hi' } }], stop_reason: null } });
    const toolResult = (toolId: string) =>
      ({ type: 'user', message: { role: 'user', content: [{ type: 'tool_result', tool_use_id: toolId, content: 'hi' }] } });
    const spoken = (session: AiChatSession) => session.messages.filter((m) => m.role === 'assistant').map((m) => m.content);
    const notes = (session: AiChatSession) => session.messages.filter((m) => m.role === 'system').map((m) => m.content);

    it('keeps the text before a tool when more text follows it', async () => {
      const session = await liveChat('proc-1');
      output('proc-1', say('msg_1', "I'll run it."), tool('msg_1', 't1'), toolResult('t1'),
        say('msg_2', 'It printed hi.'), tool('msg_2', 't2'), toolResult('t2'), say('msg_3', 'All done.'));
      await settle();
      expect(spoken(session)).toEqual(["I'll run it.", 'It printed hi.', 'All done.']);
      expect(session.messages.filter((m) => m.isStreaming).map((m) => m.content)).toEqual(['All done.']);
      output('proc-1', { type: 'result', subtype: 'success', is_error: false, result: 'All done.' });
      await settle();
      expect(session.messages.some((m) => m.isStreaming)).toBe(false);
      expect(notes(session)).toEqual([]);
    });

    it('keeps two texts of one message together, and leaves out what a subagent says', async () => {
      const session = await liveChat('proc-1');
      output('proc-1', say('msg_1', 'First.'), say('msg_sub', 'inner', { parent_tool_use_id: 't1' }), say('msg_1', 'Second.'));
      await settle();
      expect(spoken(session)).toEqual(['First.\n\nSecond.']);
    });

    it('says that a turn failed, and why', async () => {
      const session = await liveChat('proc-1');
      output('proc-1', say('msg_1', 'Trying.'),
        { type: 'result', subtype: 'error_max_turns', is_error: true, errors: ['Reached maximum number of turns (3)'] });
      await settle();
      expect(notes(session)).toEqual(['This turn failed: Reached maximum number of turns (3)']);
      expect(session.isProcessing).toBe(false);
    });

    it.each(['No such model.', 'No such model. '.repeat(50).trim()])('does not repeat a reason Claude has just said', async (reason) => {
      const session = await liveChat('proc-1');
      output('proc-1', say('x', reason), { type: 'result', subtype: 'success', is_error: true, result: reason });
      await settle();
      expect(notes(session)).toEqual(['This turn failed.']);
    });

    it('cuts a very long reason', async () => {
      const session = await liveChat('proc-1');
      output('proc-1', { type: 'result', subtype: 'success', is_error: true, result: 'x'.repeat(5000) });
      await settle();
      expect(notes(session)[0].length).toBeLessThan(550);
    });

    it.each([
      ['by its own reason', [], { terminal_reason: 'aborted_tools' }],
      ['by the notice before it', [{ type: 'user', message: { role: 'user', content: [{ type: 'text', text: '[Request interrupted by user for tool use]' }] } }], {}]
    ])('does not call a turn the user stopped a failure (%s)', async (_how, before, extra) => {
      const session = await liveChat('proc-1');
      output('proc-1', say('msg_1', 'Trying.'), ...before, { type: 'result', subtype: 'error_during_execution', is_error: true, ...extra });
      await settle();
      expect(notes(session)).toEqual([]);
      // Only that turn: the next one can fail.
      output('proc-1', { type: 'result', subtype: 'error_during_execution', is_error: true });
      await settle();
      expect(notes(session)).toEqual(['This turn failed: error during execution']);
    });
  });

  describe('a call with several questions', () => {
    const ask = {
      type: 'control_request', request_id: 'q1',
      request: { subtype: 'can_use_tool', tool_name: 'AskUserQuestion', tool_use_id: 'tq', input: { questions: [
        { question: 'Which color?', header: 'Color', multiSelect: false, options: [{ label: 'red', description: 'Warm' }, { label: 'blue', description: 'Cold' }] },
        { question: 'Which extras?', header: 'Extras', multiSelect: true, options: [{ label: 'wrap', description: 'In paper' }, { label: 'tracking' }] }
      ] } }
    };
    const pick = (value: string) => host!.querySelector<HTMLInputElement>(`.question-card input[value="${value}"]`)!;
    const button = (name: string) => [...host!.querySelectorAll<HTMLButtonElement>('.question-card button')].find((b) => b.textContent === name);
    const write = (field: string, text: string) => {
      const box = host!.querySelector<HTMLTextAreaElement>(`.question-card [data-field="${field}"] textarea`)!;
      box.value = text;
      box.dispatchEvent(new Event('input', { bubbles: true }));
      return box;
    };
    const answers = () => inputs('proc-1').at(-1)!.response.response.updatedInput?.answers;

    it('shows every option with its description, and sends one answer for each question', async () => {
      const session = await liveChat('proc-1');
      output('proc-1', ask);
      await settle();
      const card = host!.querySelector('.question-card')!;
      for (const text of ['Claude is asking', 'Which color?', 'Warm', 'Which extras?', 'In paper']) expect(card.textContent).toContain(text);
      expect(button('Decline')).toBeUndefined();

      const before = inputs('proc-1').length;
      pick('blue').click();
      button('Send')!.click();
      await settle();
      expect(inputs('proc-1'), 'one question is still open').toHaveLength(before);
      expect(card.querySelector('[data-testid="acp-question-problem"]')?.textContent).toMatch(/Extras/);

      pick('tracking').click();
      pick('wrap').click();
      button('Send')!.click();
      await settle();
      expect(answers()).toEqual({ 'Which color?': 'blue', 'Which extras?': 'wrap, tracking' });
      expect(session.pendingQuestion).toBeNull();
    });

    it('names every place to write an answer', async () => {
      await liveChat('proc-1');
      output('proc-1', ask);
      await settle();
      const names = [...host!.querySelectorAll('.question-card textarea')].map((t) => t.getAttribute('aria-label'));
      expect(names).toEqual(['Color: your own answer', 'Extras: your own answer']);
    });

    it('gives the keyboard back to the message box once it is answered, and the key that sent it is up', async () => {
      await liveChat('proc-1');
      output('proc-1', ask);
      await settle();
      pick('wrap').click();
      const box = write('q0', 'teal');
      await settle();
      box.focus();
      box.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
      await settle();
      expect(host!.querySelector('.question-card')).toBeNull();
      expect(document.activeElement, 'a held Enter does not go on in the message box').not.toBe(host!.querySelector('.input-area textarea'));
      window.dispatchEvent(new KeyboardEvent('keyup', { key: 'Enter' }));
      expect(document.activeElement).toBe(host!.querySelector('.input-area textarea'));
    });

    it('takes own words instead of an option, and Enter sends them', async () => {
      await liveChat('proc-1');
      output('proc-1', ask);
      await settle();
      pick('wrap').click();
      const box = write('q0', 'teal');
      await settle();
      box.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
      await settle();
      expect(answers()).toEqual({ 'Which color?': 'teal', 'Which extras?': 'wrap' });
    });

    it('keeps what was filled in when the answer was refused', async () => {
      const session = await liveChat('proc-1');
      output('proc-1', ask);
      await settle();
      write('q0', 'teal');
      pick('tracking').click();
      await settle();
      button('Send')!.click();
      await settle();
      deliver('process:error', { processId: 'proc-1', correlationId: sent('process:input').at(-1)!.correlationId, code: 'link-down', error: 'x' });
      await settle();
      expect(session.pendingQuestion?.requestId).toBe('q1');
      expect(host!.querySelector('.question-card [role="alert"]')?.textContent)
        .toBe('Your answer was not sent. The link to the BeagleTerm backend is down.');
      expect(host!.querySelector<HTMLTextAreaElement>('[data-field="q0"] textarea')!.value).toBe('teal');
      expect(pick('tracking').checked).toBe(true);
      expect(button('Dismiss')).toBeTruthy();
    });

    it('Escape cancels it, and does not stop the turn', async () => {
      const session = await liveChat('proc-1');
      output('proc-1', ask);
      session.isProcessing = true;
      await settle();
      const before = inputs('proc-1').length;
      pick('red').dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
      await settle();
      expect(session.pendingQuestion).toBeNull();
      expect(inputs('proc-1').slice(before).map((i) => i.response?.response.behavior ?? i.request?.subtype)).toEqual(['deny']);
    });
  });

  it('a prompt whose answer cannot be sent is still dismissed', async () => {
    const session = openSession();
    mountChat(session);
    await settle();
    // Never spawned: no process to send to.
    session.pendingQuestion = { question: 'Which?', requestId: 'q', input: {}, questions: [] };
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

  const permission = writePrompt('r-perm');
  const question = askPrompt('r-q', 'Which file?');

  it('does not auto-answer a replayed permission request', async () => {
    // --dangerously-skip-permissions auto-approves everything — LIVE. Replayed, the request was
    // answered long ago; answering again writes a stray response into the CLI's stdin.
    await reattach({ args: ['--dangerously-skip-permissions'] });
    mockSend.mockClear();

    output('proc-a', { type: 'system', subtype: 'init', session_id: 'cli-1' }, permission);
    await settle();

    expect(sent('process:input')).toEqual([]);
  });

  it('does not raise replayed prompts while the replay is still arriving', async () => {
    const { session } = await reattach();

    output('proc-a', permission, question);
    await settle();

    expect(session.pendingPermission).toBeNull();
    expect(session.pendingQuestion).toBeNull();
    expect(session.blockedOnUser).toBe(false);
  });

  it('a replayed prompt nothing settled is raised once the replay is over — never auto-answered', async () => {
    // The CLI is still BLOCKED on it (a blocked CLI emits nothing more for that turn), so a reload
    // must land on the prompt, not on a chat waiting for an answer nobody can give.
    vi.useFakeTimers();
    try {
      const { session } = await reattach({ args: ['--dangerously-skip-permissions'] });
      output('proc-a', { type: 'system', subtype: 'init', session_id: 'cli-1' }, permission);
      await settle();
      mockSend.mockClear();

      vi.advanceTimersByTime(2_000);
      await settle();
      expect(session.pendingPermission?.requestId).toBe('r-perm');
      expect(session.isProcessing).toBe(true);
      expect(sent('process:input')).toEqual([]);
    } finally {
      vi.useRealTimers();
    }
  });

  it('a replayed prompt that was answered, voided, or whose turn ended stays down', async () => {
    vi.useFakeTimers();
    try {
      const { session } = await reattach();
      output('proc-a',
        writePrompt('answered', 'tu-1'),
        { type: 'user', message: { role: 'user', content: [{ type: 'tool_result', tool_use_id: 'tu-1', content: 'ok' }] } },
        askPrompt('voided', 'Gone?'),
        { type: 'control_cancel_request', request_id: 'voided' },
        writePrompt('ended'),
        { type: 'result', subtype: 'success' });
      await settle();

      vi.advanceTimersByTime(2_000);
      await settle();
      expect(session.pendingPermission).toBeNull();
      expect(session.pendingQuestion).toBeNull();
    } finally {
      vi.useRealTimers();
    }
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
    expect(session.pendingQuestion?.question).toBe('Which file?');
  });

  it('raises a prompt that arrives after the replay burst has gone quiet', async () => {
    vi.useFakeTimers();
    try {
      const { session } = await reattach();
      output('proc-a', { type: 'system', subtype: 'init', session_id: 'cli-1' });
      await settle();
      expect(session.pendingQuestion).toBeNull();

      // The burst is over; a CLI that was mid-turn now asks live.
      vi.advanceTimersByTime(2_000);
      output('proc-a', askPrompt('live', 'Live one?'));
      await settle();
      expect(session.pendingQuestion?.question).toBe('Live one?');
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

/** The spawn and the attach go through the shared agent-chat lifecycle. */
describe('ClaudeChat start lifecycle', () => {
  it('a remount while the spawn is out waits for it instead of spawning a second CLI', async () => {
    const session = openSession();
    mountChat(session);
    await settle();
    const { correlationId } = sent('process:spawn')[0];

    await destroy();
    mountChat(session);
    await settle();
    expect(sent('process:spawn')).toHaveLength(1);

    deliver('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });
    await settle();
    expect(session.sessionId).toBe('proc-1');
  });

  it('a spawn answered while the chat is unmounted is recorded at once, and the remount binds it', async () => {
    vi.useFakeTimers();
    try {
      const session = openSession();
      const props = { desktopId: 'desk-1', ownerProcessId: 'owner-1' };
      mountChat(session, props);
      await settle();
      const { correlationId } = sent('process:spawn')[0];

      // A desktop switch in the second the spawn takes: the answer arrives with no chat mounted,
      // and the CLI announces itself before anyone is listening.
      await destroy();
      deliver('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });
      output('proc-1', { type: 'system', subtype: 'init', session_id: 'cli-1', model: 'm' });
      await settle();

      // Recorded on the desktop now, under the chat slot's own owner — a reload restores it even
      // if this chat is never shown again.
      expect(sent('desktop:recordAttachment')).toEqual([
        expect.objectContaining({ desktopId: 'desk-1', id: 'proc-1', kind: 'claude', ownerProcessId: 'owner-1' })
      ]);
      // Running, and not killed: an incidental unmount ends nothing.
      expect(sent('process:kill')).toEqual([]);

      mountChat(session, props);
      await settle();

      // Bound to the CLI that was started — not a second one — and up, from the init the store held.
      expect(sent('process:spawn')).toHaveLength(1);
      expect(session.sessionId).toBe('proc-1');
      expect(session.isConnected).toBe(true);
      expect(session.pendingStart).toBeNull();

      // Input reaches it.
      session.inputValue = 'hello';
      host!.querySelector('textarea')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
      await settle();
      expect(inputs('proc-1').filter((r) => r.type !== 'control_request')).toEqual([expect.objectContaining({ type: 'user' })]);

      // Neither a spawn silence nor a ready budget fires against a chat that is up.
      vi.advanceTimersByTime(120_000);
      await settle();
      expect(host!.querySelector('[data-testid="reattach-failure"]')).toBeNull();
      expect(session.isConnected).toBe(true);
      expect(sent('process:spawn')).toHaveLength(1);
    } finally {
      vi.useRealTimers();
    }
  });

  it('a CLI whose init beat its spawn answer is not then failed as never ready', async () => {
    vi.useFakeTimers();
    try {
      const session = openSession();
      mountChat(session);
      await settle();
      const { correlationId } = sent('process:spawn')[0];

      // Output before process:spawned is held by the store and replayed on bind.
      output('proc-1', { type: 'system', subtype: 'init', session_id: 'cli-1', model: 'm' });
      deliver('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });
      await settle();
      expect(session.isConnected).toBe(true);

      vi.advanceTimersByTime(120_000);
      await settle();
      expect(host!.querySelector('[data-testid="reattach-failure"]')).toBeNull();
      expect(session.isConnected).toBe(true);
    } finally {
      vi.useRealTimers();
    }
  });

  it('closed before the spawn is answered: the CLI it turns into is stopped', async () => {
    const session = openSession();
    mountChat(session);
    await settle();
    const { correlationId } = sent('process:spawn')[0];

    session.close();
    await destroy();
    deliver('process:spawned', { correlationId, processId: 'proc-late', pid: 1, sessionManagerId: 'sm-1' });
    await settle();

    expect(sent('process:kill')).toEqual([expect.objectContaining({ processId: 'proc-late' })]);
  });

  it('another window\'s refused attach of the same process is not this chat\'s', async () => {
    const session = openSession();
    mountChat(session, { attachProcessId: 'proc-1' });
    await settle();

    deliver('process:error', { processId: 'proc-1', code: 'held-elsewhere', correlationId: 'other-window', error: 'held' });
    await settle();
    expect(session.status).not.toBe('Held by another window');

    const { correlationId } = sent('process:attach')[0];
    deliver('process:error', { processId: 'proc-1', code: 'held-elsewhere', correlationId, error: 'held' });
    await settle();
    expect(session.status).toBe('Held by another window');
    expect(session.agentMayRun).toBe(true);
  });
});

/**
 * B11: the daemon counts /claude turns. A prompt is marked as a turn start; the chat applies the
 * daemon's state; a refused write is told apart by its own correlation id, says why, and gives the
 * prompt back; the spinner after a replay says what the daemon says.
 */
describe('ClaudeChat turn state', () => {
  beforeEach(() => agentTurns.reset());

  function type(text: string, session: AiChatSession) {
    session.inputValue = text;
    host!.querySelector('textarea')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
  }

  const turn = (stateVersion: number, turnOrdinal: number, completedOrdinal: number) =>
    ({ stateVersion, turnOrdinal, completedOrdinal, uncertain: false, errorReported: false });

  it('has the user\'s words again when it reads its record, and does not double them live', async () => {
    const prompt = (text: string) => ({ type: 'user', beagleterm_seed: true, message: { role: 'user', content: text } });
    const said = (session: AiChatSession) => session.messages.filter((m) => m.role === 'user').map((m) => m.content);
    const session = openSession();
    mountChat(session, { attachProcessId: 'proc-1' });
    await settle();
    deliver('process:attached', { processId: 'proc-1', turnState: turn(2, 1, 1) });
    output('proc-1', prompt('first'));
    await settle();
    expect(said(session)).toEqual(['first']);

    type('second', session);
    await settle();
    output('proc-1', prompt('second'));
    await settle();
    expect(said(session)).toEqual(['first', 'second']);
  });

  describe('the number of turns after a reload', () => {
    const prompt = (text: string) => ({ type: 'user', beagleterm_seed: true, message: { role: 'user', content: text } });
    const answer = (id: string) => ({ type: 'assistant', message: { id, role: 'assistant', content: [{ type: 'text', text: id }] } });
    const done = { type: 'result', subtype: 'success', is_error: false };

    async function reloaded(state: ReturnType<typeof turn>, ...record: object[]) {
      const session = openSession();
      mountChat(session, { attachProcessId: 'proc-1' });
      await settle();
      deliver('process:attached', { processId: 'proc-1', turnState: state });
      output('proc-1', ...record);
      await settle();
      return session;
    }

    it('is that of the prompts in its record, and the next one counts on', async () => {
      const session = await reloaded(turn(4, 2, 2), prompt('first'), answer('a1'), done, prompt('second'), answer('a2'), done);
      expect(session.stats.turns).toBe(2);
      type('third', session);
      await settle();
      expect(session.stats.turns).toBe(3);
    });

    it('says that the next turn failed, also after one that was stopped in the terminal', async () => {
      const session = await reloaded(turn(2, 1, 1), prompt('first'),
        { ...prompt(''), message: { role: 'user', content: [{ type: 'text', text: '[Request interrupted by user]' }] } });
      type('second', session);
      await settle();
      output('proc-1', { type: 'result', subtype: 'error_during_execution', is_error: true, errors: ['The disk is full'] });
      await settle();
      expect(session.messages.filter((m) => m.role === 'system').map((m) => m.content)).toEqual(['This turn failed: The disk is full']);
    });

    it('counts a turn that still runs once', async () => {
      const session = await reloaded(turn(3, 2, 1), prompt('first'), answer('a1'), done, prompt('second'), answer('a2'));
      expect(session.isProcessing).toBe(true);
      expect(session.stats.turns).toBe(2);
      output('proc-1', done);
      await settle();
      expect(session.stats.turns).toBe(2);
    });
  });

  it('marks a prompt as a turn start, and an answer not', async () => {
    const session = await liveChat('proc-1');
    mockSend.mockClear();
    type('hello', session);
    await settle();
    output('proc-1', writePrompt('r1'));
    await settle();
    [...host!.querySelectorAll('button')].find((b) => /approve/i.test(b.textContent ?? ''))!.click();
    await settle();
    const writes = sent('process:input');
    expect(writes).toHaveLength(2);
    expect(writes[0].turnStart).toBe(true);
    expect(writes[0].correlationId).toEqual(expect.any(String));
    expect(writes[1].turnStart).toBeUndefined();
    expect(writes[1].correlationId).not.toBe(writes[0].correlationId);
  });

  it('a spawned chat starts from a zero baseline and follows process:turn', async () => {
    await liveChat('proc-1');
    expect(agentTurns.stateOf('proc-1')).toMatchObject({ turnOrdinal: 0, running: false });
    deliver('process:turn', { processId: 'proc-1', kind: 'began', ...turn(1, 1, 0) });
    expect(agentTurns.stateOf('proc-1')?.running).toBe(true);
    deliver('process:turn', { processId: 'proc-2', kind: 'ended', ...turn(9, 1, 1) });
    expect(agentTurns.stateOf('proc-1')?.running).toBe(true); // another process's turn
    deliver('process:turn', { processId: 'proc-1', kind: 'ended', outputSeq: 4, ...turn(2, 1, 1) });
    expect(agentTurns.stateOf('proc-1')).toMatchObject({ completedOrdinal: 1, running: false });
  });

  it('a refused prompt says why, goes back into the composer, and the spinner follows the daemon', async () => {
    const session = await liveChat('proc-1');
    type('do the thing', session);
    await settle();
    expect(session.isProcessing).toBe(true);
    expect(session.inputValue).toBe('');
    const { correlationId } = sent('process:input').at(-1)!;

    deliver('process:error', { processId: 'proc-1', correlationId, code: 'process-exited', error: 'Process has exited' });
    await settle();

    expect(session.inputValue).toBe('do the thing');
    expect(session.messages.some((m) => m.role === 'user' && m.content === 'do the thing')).toBe(false);
    expect(session.messages.at(-1)).toMatchObject({ role: 'system', content: 'Not sent. Claude is no longer running in this chat.' });
    expect(session.isProcessing).toBe(false);
  });

  it('a prompt refused while an earlier turn runs leaves the chat working, and never overwrites a new draft', async () => {
    const session = await liveChat('proc-1');
    deliver('process:turn', { processId: 'proc-1', kind: 'began', ...turn(1, 1, 0) });
    type('second', session);
    await settle();
    const { correlationId } = sent('process:input').at(-1)!;
    session.inputValue = 'typing something new';

    deliver('process:error', { processId: 'proc-1', correlationId, code: 'held-elsewhere', holderClientId: 'c-2', error: 'held' });
    await settle();

    expect(session.inputValue).toBe('typing something new');
    expect(session.messages.some((m) => m.role === 'user' && m.content === 'second')).toBe(true);
    expect(session.messages.at(-1)?.content).toBe('Not sent. This chat is attached in another window.');
    expect(session.isProcessing).toBe(true);
  });

  it('a write that may have landed says so instead of "not sent"', async () => {
    const session = await liveChat('proc-1');
    type('maybe', session);
    await settle();
    const { correlationId } = sent('process:input').at(-1)!;
    deliver('process:error', { processId: 'proc-1', correlationId, code: 'delivery-uncertain', error: 'x' });
    await settle();
    expect(session.messages.at(-1)?.content)
      .toBe('May not have been sent. Open the transcript to check before sending it again.');
    expect(session.inputValue).toBe('maybe');
  });

  describe('a permission answer that was refused', () => {
    async function answered(session: AiChatSession, requestId: string): Promise<string> {
      output('proc-1', writePrompt(requestId));
      await settle();
      [...host!.querySelectorAll('button')].find((b) => /approve/i.test(b.textContent ?? ''))!.click();
      await settle();
      expect(session.pendingPermission).toBeNull();
      return sent('process:input').at(-1)!.correlationId;
    }
    const refuse = (correlationId: string, code: string) => deliver('process:error', { processId: 'proc-1', correlationId, code, error: 'x' });

    it('is asked again: the CLI still waits on it', async () => {
      const session = await liveChat('proc-1');
      const id = await answered(session, 'r1');
      refuse(id, 'link-down');
      await settle();
      expect(session.pendingPermission?.requestId).toBe('r1');
      expect(session.messages.at(-1)?.content).toBe('Your answer was not sent. The link to the BeagleTerm backend is down.');
    });

    it('can be dismissed when it cannot be answered from here, and says why', async () => {
      const session = await liveChat('proc-1');
      output('proc-1', writePrompt('r0'));
      await settle();
      expect(host!.querySelector('[data-testid="permission-dismiss"]')).toBeNull();
      [...host!.querySelectorAll('button')].find((b) => /approve/i.test(b.textContent ?? ''))!.click();
      await settle();
      refuse(sent('process:input').at(-1)!.correlationId, 'held-elsewhere');
      await settle();
      expect(host!.querySelector('[data-testid="permission-failure"]')?.textContent)
        .toBe('Your answer was not sent. This chat is attached in another window.');
      const writes = sent('process:input').length;
      host!.querySelector<HTMLButtonElement>('[data-testid="permission-dismiss"]')!.click();
      await settle();
      expect(session.pendingPermission).toBeNull();
      expect(sent('process:input')).toHaveLength(writes);
      // The next one is a question of its own.
      output('proc-1', writePrompt('r1'));
      await settle();
      expect(host!.querySelector('[data-testid="permission-failure"]')).toBeNull();
    });

    it('stays closed after Stop', async () => {
      const session = await liveChat('proc-1');
      const id = await answered(session, 'r1');
      session.settleTurnLocally('Stopped.');
      refuse(id, 'link-down');
      await settle();
      expect(session.pendingPermission).toBeNull();
    });

    it('a prompt raised beside another waits for it, and each answer goes to its own', async () => {
      const session = await liveChat('proc-1');
      output('proc-1', writePrompt('r1'), askPrompt('q2', 'Which one?'), writePrompt('r3'));
      await settle();
      expect(session.pendingPermission?.requestId).toBe('r1');
      expect(session.pendingQuestion).toBeNull();
      output('proc-1', { type: 'control_cancel_request', request_id: 'q2' });
      await settle();
      expect(session.pendingPermission?.requestId).toBe('r1');
      const approve = () => [...host!.querySelectorAll('button')].find((b) => /approve/i.test(b.textContent ?? ''))!.click();
      approve();
      await settle();
      expect(session.pendingPermission?.requestId).toBe('r3');
      expect(session.blockedOnUser).toBe(true);
      approve();
      await settle();
      expect(session.pendingPermission).toBeNull();
      expect(inputs('proc-1').slice(-2).map((r) => r.response?.request_id)).toEqual(['r1', 'r3']);
      // The first answer did not arrive: it comes back, though another was answered since.
      refuse(sent('process:input').at(-2)!.correlationId, 'link-down');
      await settle();
      expect(session.pendingPermission?.requestId).toBe('r1');
    });

    it('a prompt answered in another window goes, and the one behind it comes up', async () => {
      const session = await liveChat('proc-1');
      output('proc-1', writePrompt('r1'), writePrompt('r2'));
      await settle();
      output('proc-1', { type: 'user', message: { role: 'user', content: [{ type: 'tool_result', tool_use_id: 'toolu-r1', content: 'ok' }] } });
      await settle();
      expect(session.pendingPermission?.requestId).toBe('r2');
    });

    it('never covers a question asked since', async () => {
      const session = await liveChat('proc-1');
      const id = await answered(session, 'r1');
      output('proc-1', writePrompt('r2'));
      await settle();
      refuse(id, 'held-elsewhere');
      await settle();
      expect(session.pendingPermission?.requestId).toBe('r2');
    });

    it('stays closed when the CLI withdrew it, may have it, or is gone', async () => {
      const session = await liveChat('proc-1');
      const withdrawn = await answered(session, 'r1');
      output('proc-1', { type: 'control_cancel_request', request_id: 'r1' });
      refuse(withdrawn, 'link-down');
      await settle();
      expect(session.pendingPermission).toBeNull();
      for (const code of ['delivery-uncertain', 'process-exited']) {
        refuse(await answered(session, code), code);
        await settle();
        expect(session.pendingPermission).toBeNull();
      }
    });
  });

  it('a refusal of someone else\'s write is not this chat\'s', async () => {
    const session = await liveChat('proc-1');
    type('mine', session);
    await settle();
    const before = session.messages.length;
    deliver('process:error', { processId: 'proc-1', correlationId: 'not-ours', code: 'process-exited', error: 'x' });
    await settle();
    expect(session.messages.length).toBe(before);
    expect(session.isProcessing).toBe(true);
  });

  it('a restored chat takes its input refusal as one, not as a failed reattach', async () => {
    const session = openSession();
    mountChat(session, { attachProcessId: 'proc-a' });
    await settle();
    deliver('process:attached', { processId: 'proc-a', turnState: turn(4, 2, 2) });
    output('proc-a', { type: 'system', subtype: 'init', session_id: 'cli-1' });
    await settle();
    type('again', session);
    await settle();
    const { correlationId } = sent('process:input').at(-1)!;

    deliver('process:error', { processId: 'proc-a', correlationId, code: 'not-found', error: 'gone' });
    await settle();

    expect(session.status).not.toBe('Reattach failed');
    expect(sent('desktop:forgetAttachment')).toEqual([]);
    expect(session.messages.at(-1)?.content).toBe('Not sent. Claude is no longer running in this chat.');
  });

  it('says during a replay, and after it, that Claude works when the attach snapshot said so', async () => {
    vi.useFakeTimers();
    try {
      const session = openSession();
      mountChat(session, { attachProcessId: 'proc-a' });
      await settle();
      deliver('process:attached', { processId: 'proc-a', turnState: turn(6, 3, 2) });
      await settle();
      expect(session.isProcessing).toBe(true); // the daemon says turn 3 is still open
      // The replayed transcript ends with the result of turn 2: on its own the chat would read idle.
      output('proc-a', { type: 'system', subtype: 'init', session_id: 'cli-1' }, { type: 'result', subtype: 'success' });
      await settle();
      expect(session.isProcessing).toBe(true);

      vi.advanceTimersByTime(2_000);
      await settle();
      expect(session.isProcessing).toBe(true);
      deliver('process:turn', { processId: 'proc-a', kind: 'ended', ...turn(7, 3, 3) });
      output('proc-a', { type: 'result', subtype: 'success' });
      await settle();
      expect(session.isProcessing).toBe(false);
    } finally {
      vi.useRealTimers();
    }
  });

  it('an attach reply with no state leaves the turn unresolved', async () => {
    const session = openSession();
    mountChat(session, { attachProcessId: 'proc-a' });
    await settle();
    deliver('process:attached', { processId: 'proc-a' });
    expect(agentTurns.stateOf('proc-a')).toBeUndefined();
    expect(agentTurns.retainedCounts().held).toBe(1);
  });

  it('a dropped link invalidates the held state', async () => {
    await liveChat('proc-1');
    expect(agentTurns.stateOf('proc-1')).toBeDefined();
    for (const l of [...linkListeners]) l({ status: 'disconnected' });
    expect(agentTurns.stateOf('proc-1')).toBeUndefined();
  });
});

describe('ClaudeChat session controls', () => {
  const INIT = {
    commands: [{ name: 'compact', description: 'Compact the conversation', argumentHint: '<instructions>' }, { name: 'context' }],
    models: [
      { value: 'default', resolvedModel: 'claude-opus-5-5', displayName: 'Default', supportsEffort: true,
        supportedEffortLevels: ['low', 'high'], supportsAutoMode: true },
      { value: 'haiku', resolvedModel: 'claude-haiku-5-5', displayName: 'Haiku', supportsEffort: false },
    ],
    current_permission_mode: 'default',
  };

  const controlRequests = (pid: string, subtype: string) =>
    inputs(pid).filter((r) => r.type === 'control_request' && r.request.subtype === subtype);
  const answer = (pid: string, requestId: string, response: object = {}) =>
    output(pid, { type: 'control_response', response: { subtype: 'success', request_id: requestId, response } });
  const refuse = (pid: string, requestId: string, error: string) =>
    output(pid, { type: 'control_response', response: { subtype: 'error', request_id: requestId, error } });
  const select = (label: string) =>
    [...host!.querySelectorAll<HTMLLabelElement>('.claude-config')]
      .find((l) => l.querySelector('.claude-config-label')?.textContent === label)?.querySelector('select') ?? null;
  async function choose(label: string, value: string) {
    const el = select(label)!;
    el.value = value;
    el.dispatchEvent(new Event('change', { bubbles: true }));
    await settle();
  }

  /** A live chat whose CLI has answered `initialize` and `get_settings`. */
  async function controlledChat(props: Record<string, unknown> = {}, effort?: string) {
    const session = await liveChat('proc-1', props);
    answer('proc-1', controlRequests('proc-1', 'initialize')[0].request_id, INIT);
    answer('proc-1', controlRequests('proc-1', 'get_settings')[0].request_id,
      { effective: effort ? { effortLevel: effort } : {} });
    await settle();
    return session;
  }

  it('asks the CLI once what it offers, and shows nothing until it answers', async () => {
    await liveChat();
    expect(controlRequests('proc-1', 'initialize')).toHaveLength(1);
    expect(controlRequests('proc-1', 'get_settings')).toHaveLength(1);
    expect(host!.querySelector('.claude-config')).toBeNull();
  });

  it('shows the running model, its effort levels and the mode, as the CLI reports them', async () => {
    await controlledChat({}, 'high');
    output('proc-1', { type: 'system', subtype: 'init', session_id: 'cli-1', model: 'claude-opus-5-5' });
    await settle();
    expect(select('Model')!.value).toBe('default');
    expect([...select('Effort')!.options].map((o) => o.value)).toEqual(['', 'low', 'high']);
    expect(select('Effort')!.value).toBe('high');
    expect(select('Permissions')!.value).toBe('default');
    // Auto is offered because this model supports it.
    expect([...select('Permissions')!.options].map((o) => o.value)).toContain('auto');
  });

  it('a model change is asked of the CLI, and a refusal puts the picker back and says why', async () => {
    await controlledChat();
    output('proc-1', { type: 'system', subtype: 'init', session_id: 'cli-1', model: 'claude-opus-5-5' });
    await settle();

    await choose('Model', 'haiku');
    const [req] = controlRequests('proc-1', 'set_model');
    expect(req.request.model).toBe('haiku');
    // Still the model it runs, until the CLI says otherwise.
    expect(select('Model')!.value).toBe('default');
    answer('proc-1', req.request_id, { model: 'claude-haiku-5-5' });
    await settle();
    expect(select('Model')!.value).toBe('haiku');
    // Haiku takes no effort level, so there is nothing to pick.
    expect(select('Effort')).toBeNull();

    await choose('Model', 'default');
    const second = controlRequests('proc-1', 'set_model')[1];
    refuse('proc-1', second.request_id, 'Model not available');
    await settle();
    expect(select('Model')!.value).toBe('haiku');
    expect(host!.textContent).toContain('Claude did not change the model: Model not available');
  });

  it('an effort change goes to the session settings; default clears it', async () => {
    await controlledChat({}, 'high');
    output('proc-1', { type: 'system', subtype: 'init', session_id: 'cli-1', model: 'claude-opus-5-5' });
    await settle();
    await choose('Effort', 'low');
    await choose('Effort', '');
    expect(controlRequests('proc-1', 'apply_flag_settings').map((r) => r.request.settings))
      .toEqual([{ effortLevel: 'low' }, { effortLevel: null }]);
  });

  it('the mode the CLI is switched to is the one this chat answers prompts by', async () => {
    // Started skipping permissions: a Write prompt is approved without asking.
    const session = await controlledChat({ args: ['--dangerously-skip-permissions'] });
    output('proc-1', { type: 'system', subtype: 'status', permissionMode: 'bypassPermissions' });
    await settle();
    expect(select('Permissions')!.value).toBe('bypassPermissions');

    await choose('Permissions', 'default');
    const [req] = controlRequests('proc-1', 'set_permission_mode');
    expect(req.request.mode).toBe('default');
    answer('proc-1', req.request_id, { mode: 'default' });
    output('proc-1', writePrompt('perm-1'));
    await settle();
    // Now it asks.
    expect(session.pendingPermission?.requestId).toBe('perm-1');
  });

  it('still asks about an edit the CLI asks about in its accept-edits mode: it is outside the folder', async () => {
    const session = await controlledChat();
    output('proc-1', { type: 'system', subtype: 'status', permissionMode: 'acceptEdits' }, writePrompt('perm-1'));
    await settle();
    expect(select('Permissions')!.value).toBe('acceptEdits');
    expect(session.pendingPermission?.requestId).toBe('perm-1');
  });

  it('offers the commands of the CLI to the composer', async () => {
    const session = await controlledChat();
    session.inputValue = '/com';
    await settle();
    expect(host!.textContent).toContain('compact');
  });

  it('an answer replayed from an earlier window matches nothing of this one', async () => {
    await liveChat();
    answer('proc-1', 'old-window-request', INIT);
    await settle();
    expect(host!.querySelector('.claude-config')).toBeNull();
  });
});

describe('ClaudeChat prompt queue (design §6.1, D2b)', () => {
  function press(text: string, session: AiChatSession, ctrlKey = false) {
    session.inputValue = text;
    host!.querySelector('textarea')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', ctrlKey, bubbles: true }));
  }

  const item = (id: string, text: string) => ({ id, text, state: 'queued', createdAt: 1, interrupt: false });
  const queue = (...items: object[]) => ({ items, paused: null, heldForUpgrade: false, interrupting: null });

  /** A live chat whose host keeps a queue (`queues` on the spawn answer), mid-turn. */
  async function queueChat(processId = 'proc-1', props: Record<string, unknown> = {}) {
    const session = openSession();
    mountChat(session, props);
    await settle();
    const spawn = sent('process:spawn')[0];
    deliver('process:spawned', { correlationId: spawn.correlationId, processId, pid: 1, sessionManagerId: 'sm-1', queues: true });
    output(processId, { type: 'system', subtype: 'init', session_id: 'cli-1', model: 'm' });
    await settle();
    press('first', session);
    await settle();
    expect(session.isProcessing).toBe(true);
    mockSend.mockClear();
    return session;
  }

  it('Enter mid-turn queues the prompt with the daemon instead of writing it to the CLI', async () => {
    const session = await queueChat();
    press('second', session);
    await settle();
    expect(sent('process:queue')).toEqual([
      expect.objectContaining({ processId: 'proc-1', sessionManagerId: 'sm-1', op: 'add', text: 'second' })
    ]);
    expect(inputs('proc-1')).toEqual([]);
    expect(session.inputValue).toBe('');
  });

  it('Ctrl+Enter is Interrupt & send, decided by the daemon', async () => {
    const session = await queueChat();
    press('urgent', session, true);
    await settle();
    expect(sent('process:queue')).toEqual([expect.objectContaining({ op: 'interrupt', text: 'urgent' })]);
    expect(inputs('proc-1')).toEqual([]);
  });

  it('shows the queue as chips with a count, and a chip op goes to the daemon', async () => {
    await queueChat();
    deliver('process:queue', { processId: 'proc-1', queue: queue(item('a', 'later'), item('b', 'after that')) });
    await settle();
    const chips = [...host!.querySelectorAll('[data-testid="chat-queue-item"]')];
    expect(chips.map((c) => c.querySelector('.chip-text')?.textContent)).toEqual(['later', 'after that']);
    expect(host!.querySelector('[data-testid="chat-queued-count"]')?.textContent).toContain('2 queued');

    (host!.querySelector('button[aria-label="Remove: later"]') as HTMLButtonElement).click();
    await settle();
    expect(sent('process:queue')).toEqual([expect.objectContaining({ processId: 'proc-1', op: 'remove', itemId: 'a' })]);
  });

  it('a prompt the daemon sent from the queue shows as the user\'s message, and the chat works on it', async () => {
    const session = await queueChat();
    output('proc-1', { type: 'result', subtype: 'success', is_error: false });
    await settle();
    deliver('process:queue', { processId: 'proc-1', queue: queue(), sent: { ...item('a', 'from the queue'), state: 'delivered' } });
    await settle();
    expect(session.messages.at(-1)).toMatchObject({ role: 'user', content: 'from the queue' });
    expect(session.isProcessing).toBe(true);
    // Another chat's queue is not this one's.
    deliver('process:queue', { processId: 'proc-2', queue: queue(item('x', 'not mine')) });
    await settle();
    expect(host!.querySelectorAll('[data-testid="chat-queue-item"]')).toHaveLength(0);
  });

  /** The daemon writes the next prompt the moment a turn ends, and its news can overtake that turn's last output. */
  it('a prompt sent from the queue waits for the end of the turn before it, which is not taken for its own', async () => {
    const session = await queueChat();
    deliver('process:queue', { processId: 'proc-1', queue: queue(), sent: { ...item('a', 'urgent'), state: 'delivered' } });
    output('proc-1', { type: 'user', message: { role: 'user', content: [{ type: 'text', text: '[Request interrupted by user]' }] } });
    output('proc-1', { type: 'result', subtype: 'success', is_error: false });
    await settle();
    expect(session.messages.at(-1)).toMatchObject({ role: 'user', content: 'urgent' });
    expect(session.messages.at(-1)?.interrupted, 'the mark belongs to the turn before').toBeUndefined();
    expect(session.isProcessing, 'the chat reads as ready while Claude works').toBe(true);
    output('proc-1', { type: 'result', subtype: 'success', is_error: false });
    await settle();
    expect(session.isProcessing).toBe(false);
  });

  it('a prompt sent from the queue shows by itself when the end of the turn before it never comes', async () => {
    const session = await queueChat();
    vi.useFakeTimers();
    try {
      deliver('process:queue', { processId: 'proc-1', queue: queue(), sent: { ...item('a', 'urgent'), state: 'delivered' } });
      vi.advanceTimersByTime(2_000);
      expect(session.messages.at(-1)).toMatchObject({ role: 'user', content: 'urgent' });
      expect(session.isProcessing).toBe(true);
    } finally { vi.useRealTimers(); }
  });

  it('Claude exits while a sent prompt still waits: the prompt is shown, and the chat stays ended', async () => {
    const session = await queueChat();
    vi.useFakeTimers();
    try {
      deliver('process:queue', { processId: 'proc-1', queue: queue(), sent: { ...item('a', 'urgent'), state: 'delivered' } });
      deliver('process:exited', { processId: 'proc-1', exitCode: 1 });
      vi.advanceTimersByTime(5_000);
      expect(session.messages.filter((m) => m.role === 'user').map((m) => m.content)).toEqual(['first', 'urgent']);
      expect(session.isProcessing).toBe(false);
    } finally { vi.useRealTimers(); }
  });

  it('a refused op shows the daemon\'s reason, and a refused prompt goes back in the composer', async () => {
    const session = await queueChat();
    press('second', session);
    await settle();
    const [req] = sent('process:queue');
    deliver('process:queue:error', { correlationId: req.correlationId, error: 'The queue is full (50 prompts).' });
    await settle();
    expect(host!.querySelector('[data-testid="chat-queue-error"]')?.textContent).toContain('The queue is full');
    expect(session.inputValue).toBe('second');
  });

  it('Alt+Enter asks for a thread, and opens its chat once the daemon made the folder', async () => {
    const onOpenThread = vi.fn();
    const session = openSession();
    mountChat(session, { onOpenThread });
    await settle();
    deliver('process:spawned', { correlationId: sent('process:spawn')[0].correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1', queues: true });
    output('proc-1', { type: 'system', subtype: 'init', session_id: 'cli-1', model: 'm', permissionMode: 'plan' });
    await settle();
    session.inputValue = 'other work';
    host!.querySelector('textarea')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', altKey: true, bubbles: true }));
    await settle();
    const [req] = sent('process:queue');
    expect(req).toMatchObject({ processId: 'proc-1', op: 'thread', text: 'other work' });
    expect(inputs('proc-1').filter((r) => r.type !== 'control_request')).toEqual([]);
    const moving = { ...item('a', 'other work'), state: 'moving' };
    deliver('process:queue:result', { correlationId: req.correlationId, queue: queue(moving) });
    await settle();
    expect(onOpenThread).not.toHaveBeenCalled();
    deliver('process:queue', { processId: 'proc-1', queue: queue({ ...moving, thread: { cwd: '/w', branch: 'thread/a', uncommitted: 0 } }) });
    await settle();
    expect(onOpenThread).toHaveBeenCalledTimes(1);
    expect(onOpenThread).toHaveBeenCalledWith(
      { threadOf: 'proc-1', threadItem: 'a', title: 'other work' }, ['--model', 'm', '--permission-mode', 'plan']);
  });

  it('a thread\'s chat names its message in its spawn, and shows that message even when it was sent first', async () => {
    const session = createAiChatSession();
    session.open({ thread: { threadOf: 'proc-1', threadItem: 'a', title: 'other work' } });
    mountChat(session);
    await settle();
    const [spawn] = sent('process:spawn');
    expect(spawn).toMatchObject({ threadOf: 'proc-1', threadItem: 'a' });
    deliver('process:queue', { processId: 'proc-2', queue: queue(), sent: { ...item('a', 'other work'), state: 'delivered' } });
    deliver('process:spawned', { correlationId: spawn.correlationId, processId: 'proc-2', pid: 2, sessionManagerId: 'sm-1', queues: true });
    await settle();
    expect(session.messages.filter((m) => m.role === 'user').map((m) => m.content)).toEqual(['other work']);
    expect(session.isProcessing).toBe(true);
  });

  it('what the judge does shows also when it was told before the chat had its process, however often other queues change', async () => {
    const session = openSession();
    mountChat(session, { onOpenThread: () => {} });
    await settle();
    const [spawn] = sent('process:spawn');
    const others = () => { for (let i = 0; i < 40; i++) deliver('process:queue', { processId: `other-${i % 20}`, queue: queue(item('x', 'not mine')) }); };
    for (let i = 0; i < 10; i++) others();
    deliver('process:queue', { processId: 'proc-1', queue: { ...queue(), judge: { mode: 'ask', restsUntil: null } } });
    for (let i = 0; i < 10; i++) others();
    deliver('process:spawned', { correlationId: spawn.correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1', queues: true });
    await settle();
    expect(host!.querySelector<HTMLSelectElement>('[data-testid="thread-mode"]')?.value).toBe('ask');
    expect(host!.textContent).not.toContain('not mine');
  });

  it('a chat that remounts while its process starts keeps what was told early', async () => {
    const session = openSession();
    mountChat(session, { onOpenThread: () => {} });
    await settle();
    const [spawn] = sent('process:spawn');
    deliver('process:queue', { processId: 'proc-1', queue: { ...queue(), judge: { mode: 'ask', restsUntil: null } } });
    await destroy();
    host!.remove();
    mountChat(session, { onOpenThread: () => {} });
    await settle();
    deliver('process:spawned', { correlationId: spawn.correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1', queues: true });
    await settle();
    expect(host!.querySelector<HTMLSelectElement>('[data-testid="thread-mode"]')?.value).toBe('ask');
  });

  it('a thread answered before its process has a name shows the message above the answer, and is not left working', async () => {
    const session = createAiChatSession();
    session.open({ thread: { threadOf: 'proc-1', threadItem: 'a', title: 'other work' } });
    mountChat(session);
    await settle();
    const [spawn] = sent('process:spawn');
    deliver('process:queue', { processId: 'proc-2', queue: queue(), sent: { ...item('a', 'other work'), state: 'delivered' } });
    output('proc-2', { type: 'system', subtype: 'init', session_id: 'cli-2', model: 'm' });
    output('proc-2', { type: 'assistant', message: { content: [{ type: 'text', text: 'done it' }] } });
    output('proc-2', { type: 'result', subtype: 'success', is_error: false });
    deliver('process:spawned', { correlationId: spawn.correlationId, processId: 'proc-2', pid: 2, sessionManagerId: 'sm-1', queues: true });
    await settle();
    expect(session.messages.filter((m) => m.role !== 'system').map((m) => m.content)).toEqual(['other work', 'done it']);
    expect(session.isProcessing).toBe(false);
  });

  it('sends a message through the daemon while a result waits to go with it, and a slash command as typed', async () => {
    const session = await queueChat();
    output('proc-1', { type: 'result', subtype: 'success', is_error: false });
    deliver('process:queue', { processId: 'proc-1', queue: { ...queue(), telling: true } });
    await settle();
    press('next', session);
    await settle();
    expect(sent('process:queue')).toEqual([expect.objectContaining({ op: 'add', text: 'next' })]);
    expect(inputs('proc-1')).toEqual([]);
    expect(session.messages.filter((m) => m.content === 'next')).toHaveLength(0);
    deliver('process:queue', { processId: 'proc-1', queue: { ...queue(), telling: true }, sent: { ...item('n', 'next'), state: 'delivered' } });
    output('proc-1', { type: 'result', subtype: 'success', is_error: false });
    await settle();
    expect(session.messages.filter((m) => m.content === 'next')).toHaveLength(1);

    press('/compact', session);
    await settle();
    expect(sent('process:queue')).toHaveLength(1);
    expect(inputs('proc-1')).toHaveLength(1);
  });

  it('gives a message back when the daemon refuses it while a result waits', async () => {
    const session = await queueChat();
    output('proc-1', { type: 'result', subtype: 'success', is_error: false });
    deliver('process:queue', { processId: 'proc-1', queue: { ...queue(), telling: true } });
    await settle();
    press('next', session);
    await settle();
    deliver('process:queue:error', { correlationId: sent('process:queue')[0].correlationId, error: 'The queue is full (50 prompts).' });
    await settle();
    expect(session.inputValue).toBe('next');
    expect(session.isProcessing).toBe(false);
  });

  it('Review changes reads the thread\'s diff from the host, and Escape closes it', async () => {
    await queueChat();
    const thread = { id: 't', text: 'other', chatId: 'p2', branch: 'thread/t', result: { outcome: 'done', files: 1, names: ['a'], review: true } };
    deliver('process:queue', { processId: 'proc-1', queue: { ...queue(), threads: [thread] } });
    await settle();
    (host!.querySelector('button[aria-label="Review changes: other"]') as HTMLButtonElement).click();
    await settle();
    const [req] = sent('process:thread-diff');
    expect(req).toMatchObject({ processId: 'proc-1', itemId: 't' });
    deliver('process:thread-diff:result', { correlationId: req.correlationId, diff: '-old\n+new\n', truncated: false, branch: 'thread/t' });
    await settle();
    const dialog = host!.querySelector('[data-testid="chat-thread-diff"]')!;
    expect(dialog.querySelector('.diff-add')?.textContent).toContain('+new');
    dialog.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await settle();
    expect(host!.querySelector('[data-testid="chat-thread-diff"]')).toBeNull();
  });

  describe('the hint while typing', () => {
    const judged = (mode = 'ask') => ({ processId: 'proc-1', queue: { ...queue(), judge: { mode, restsUntil: null } } });
    const hint = () => host!.querySelector('[data-testid="thread-hint"]')?.textContent;
    async function typed(session: { inputValue: string }, text: string, pauseMs = 1000) {
      session.inputValue = text;
      await settle();
      await vi.advanceTimersByTimeAsync(pauseMs);
      await settle();
    }
    beforeEach(() => vi.useFakeTimers());
    afterEach(() => { settingsStore.setClaudeThreadHint(false); vi.useRealTimers(); });

    it('asks once the typing pauses, and goes when the text changes', async () => {
      settingsStore.setClaudeThreadHint(true);
      const session = await queueChat('proc-1', { onOpenThread: () => {} });
      deliver('process:queue', judged());
      await typed(session, 'write a change', 900);
      await typed(session, 'write a changelog ', 900);
      expect(sent('process:thread-hint')).toEqual([]);
      await typed(session, 'write a changelog', 100);
      const [req] = sent('process:thread-hint');
      expect(req).toMatchObject({ processId: 'proc-1', sessionManagerId: 'sm-1', text: 'write a changelog' });
      deliver('process:thread-hint:result', { correlationId: req.correlationId, title: 'Changelog' });
      await settle();
      expect(hint()).toBe('Looks separate: Changelog. Alt+Enter runs it in its own thread.');

      await typed(session, 'write a changelog for v2', 0);
      expect(hint()).toBeUndefined();
      await typed(session, 'write a changelog for v2');
      const second = sent('process:thread-hint')[1];
      await typed(session, '', 0);
      expect(sent('rpc:cancel')).toEqual([expect.objectContaining({ correlationId: second.correlationId })]);
      deliver('process:thread-hint:result', { correlationId: second.correlationId, title: 'Late' });
      await settle();
      expect(hint()).toBeUndefined();
    });

    it.each([['the setting is off', false, 'ask'], ['the project checks nothing', true, 'off']])('sends nothing when %s', async (_, on, mode) => {
      settingsStore.setClaudeThreadHint(on);
      const session = await queueChat('proc-1', { onOpenThread: () => {} });
      deliver('process:queue', judged(mode));
      await typed(session, 'write a changelog for the last release', 5000);
      expect(sent('process:thread-hint')).toEqual([]);
    });
  });

  it('a host that keeps no queue (an older daemon) leaves Enter as it was', async () => {
    const session = await liveChat('proc-1');
    press('first', session);
    await settle();
    mockSend.mockClear();
    press('second', session);
    await settle();
    expect(sent('process:queue')).toEqual([]);
  });

  it('a restart of a recovered chat asks the daemon to adopt its queue', async () => {
    const session = createAiChatSession();
    session.open({ restartOf: 'old-proc' });
    mountChat(session);
    await settle();
    expect(sent('process:spawn')[0]).toMatchObject({ adoptQueueOf: 'old-proc' });
  });
});

/** The recovered chat a restart replaced is deleted once the CLI continues it, and never when the CLI refused it. */
describe('ClaudeChat whose message was refused', () => {
  const kept = { id: 'a', text: 'hello', state: 'queued', createdAt: 1, interrupt: false };
  const at = (id: string) => host!.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
  const tell = async (refusal: object | null, items: object[] = [kept]) => {
    deliver('process:queue', { processId: 'proc-1', queue: { items, paused: items.length ? 'Waits.' : null, heldForUpgrade: false, interrupting: null, refusal } });
    await settle();
  };

  it('says it is signed out, signs in on its own host, and is ready when the host says so', async () => {
    const session = await liveChat();
    await tell({ why: 'signed-out', until: null, goesOn: false });
    expect(session.status).toBe('Signed out');
    at('chat-sign-in')!.click();
    await settle();
    const asked = sent('claude-accounts:signIn')[0];
    expect(asked).toMatchObject({ processId: 'proc-1', sessionManagerId: 'sm-1' });
    expect(at('chat-sign-in')).toBeNull();

    at('chat-sign-in-cancel')!.click();
    await settle();
    expect(sent('claude-accounts:signInCancel')[0]).toMatchObject({ processId: 'proc-1' });
    deliver('claude-accounts:signIn:result', { correlationId: asked.correlationId, outcome: 'timed-out' });
    await settle();
    expect(at('chat-sign-in-problem')!.textContent).toContain('in time');
    expect(at('chat-sign-in')).not.toBeNull();

    // An app that was restarted meanwhile knows of no sign-in: nothing is waited for.
    at('chat-sign-in')!.click();
    await settle();
    at('chat-sign-in-cancel')!.click();
    await settle();
    const cancel = sent('claude-accounts:signInCancel')[1];
    deliver('claude-accounts:signInCancel:result', { correlationId: cancel.correlationId, cancelled: false });
    await settle();
    expect(at('chat-sign-in')).not.toBeNull();

    await tell(null, []);
    expect(at('chat-refusal')).toBeNull();
    expect(session.status).toBe('Ready');
  });

  it('takes /login for the button, and leaves it to Claude otherwise', async () => {
    const session = await liveChat();
    const type = async (text: string) => {
      session.inputValue = text;
      host!.querySelector('textarea')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
      await settle();
    };
    await tell({ why: 'signed-out', until: null, goesOn: false });
    await type('/login');
    expect(sent('claude-accounts:signIn')).toHaveLength(1);
    expect(inputs('proc-1').filter((r) => r.type === 'user')).toHaveLength(0);
    await tell(null, []);
    await type('/login');
    expect(sent('claude-accounts:signIn')).toHaveLength(1);
    expect(inputs('proc-1').filter((r) => r.type === 'user')).toHaveLength(1);
  });

  it('keeps saying so when something else is written there while nothing runs', async () => {
    const session = await liveChat();
    await tell({ why: 'signed-out', until: null, goesOn: false });
    session.updateStatus('Ready', '');
    await settle();
    expect(session.status).toBe('Signed out');
  });

  it('says until when the limit lasts, and goes on by itself only when that is chosen, until it is taken back', async () => {
    const session = await liveChat();
    const until = Date.now() + 3_600_000;
    await tell({ why: 'limit', until, goesOn: false });
    expect(session.status).toMatch(/^Limit reached until .*\d/);
    expect(sent('process:queue')).toHaveLength(0);
    at('chat-limit-go-on')!.click();
    await settle();
    expect(sent('process:queue')[0]).toMatchObject({ processId: 'proc-1', op: 'limitWait', text: 'on' });
    await tell({ why: 'limit', until, goesOn: true });
    at('chat-limit-cancel')!.click();
    await settle();
    expect(sent('process:queue')[1]).toMatchObject({ op: 'limitWait', text: 'off' });
  });

  it('offers no wait for a limit whose end is not known', async () => {
    const session = await liveChat();
    await tell({ why: 'limit', until: null, goesOn: false });
    expect(session.status).toBe('Limit reached');
    expect(at('chat-limit-go-on')).toBeNull();
    expect(at('chat-queue-resume')).not.toBeNull();
  });
});

describe('ClaudeChat that replaced a recovered chat', () => {
  const RESUME = ['claude', '--resume', 'cli-old'];
  const forgotten = () => sent('process:transcript').filter((p) => p.forget).map((p) => p.processId);
  const spawned = (n: number, processId: string) => deliver('process:spawned', {
    correlationId: sent('process:spawn')[n].correlationId, processId, pid: 1, sessionManagerId: 'sm-1'
  });
  const init = (processId: string) => output(processId, { type: 'system', subtype: 'init', session_id: 'cli-1', model: 'm' });

  async function restarted() {
    const session = createAiChatSession();
    session.open({ restartOf: 'old-proc' });
    mountChat(session, { resumeArgv: RESUME });
    await settle();
    spawned(0, 'proc-1');
    await settle();
    return session;
  }

  it('deletes it once the CLI is up in the same conversation', async () => {
    await restarted();
    expect(forgotten()).toEqual([]);
    init('proc-1');
    await settle();
    expect(forgotten()).toEqual(['old-proc']);
  });

  it('keeps it when the CLI refused the conversation, also after a remount and a close', async () => {
    const session = await restarted();
    deliver('process:exited', { processId: 'proc-1', exitCode: 1 });
    await settle();
    expect(sent('process:spawn')).toHaveLength(2);
    spawned(1, 'proc-2');
    init('proc-2');
    await settle();

    // The CLI announces itself on every turn, so a remount must not bring the deletion back.
    await destroy();
    mountChat(session, { resumeArgv: RESUME });
    await settle();
    init('proc-2');
    await settle();
    session.close();
    await destroy();
    await settle();

    // Only the refused spawn's own empty transcript went.
    expect(forgotten()).toEqual(['proc-1']);
  });

  it.each([
    ['after the chat was remounted', false],
    ['while no chat was mounted', true]
  ])('keeps it and starts a fresh conversation when the CLI refuses %s', async (_, hidden) => {
    const session = await restarted();
    await destroy();
    if (hidden) deliver('process:exited', { processId: 'proc-1', exitCode: 1 });
    mountChat(session, { resumeArgv: RESUME });
    await settle();
    if (!hidden) deliver('process:exited', { processId: 'proc-1', exitCode: 1 });
    await settle();

    expect(session.resumeRefused).toBe(true);
    expect(sent('process:spawn')).toHaveLength(2);
    expect(sent('process:spawn')[1].args).not.toContain('--resume');
    spawned(1, 'proc-2');
    init('proc-2');
    await settle();
    session.close();
    await destroy();
    await settle();
    expect(forgotten()).toEqual(['proc-1']);
  });

  it('a continuation held for the CLI survives a remount, and goes once the CLI is up', async () => {
    const session = createAiChatSession();
    session.open({ restartOf: 'old-proc' });
    mountChat(session, { resumeArgv: RESUME });
    await settle();
    deliver('process:spawned', {
      correlationId: sent('process:spawn')[0].correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1',
      continue: { text: 'Go on.' }
    });
    await settle();
    await destroy();
    mountChat(session, { resumeArgv: RESUME });
    await settle();
    const told = () => inputs('proc-1').filter((r) => r.type === 'user').length;
    expect(told()).toBe(0);
    init('proc-1');
    await settle();
    expect(told()).toBe(1);
  });

  it('says a CLI ended that exited while no chat was mounted', async () => {
    const session = await restarted();
    init('proc-1');
    await settle();
    await destroy();
    deliver('process:exited', { processId: 'proc-1', exitCode: 3 });
    mountChat(session, { resumeArgv: RESUME });
    await settle();
    expect(session.isConnected).toBe(false);
    expect(session.status).toBe('Exited (3)');
    expect(sent('process:spawn')).toHaveLength(1);
  });
});

/**
 * "Open in terminal" and "Back to chat" (design §4.5, D8). The daemon owns the sequence and the verdicts; the chat
 * sends the intent, asks the user before a running turn is stopped, and shows the standing notice with Back to chat
 * enabled only when the daemon says so.
 */
describe('ClaudeChat handover to a terminal', () => {
  const UUID = '0f8fad5b-d9cb-469f-a165-70867728950e';

  function openButton(): HTMLButtonElement {
    return host!.querySelector('[data-testid="claude-open-terminal"]') as HTMLButtonElement;
  }

  it('is disabled, with the reason, until the CLI has named its conversation', async () => {
    const session = openSession();
    mountChat(session);
    await settle();
    const spawn = sent('process:spawn')[0];
    deliver('process:spawned', { correlationId: spawn.correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });
    await settle();
    expect(openButton().disabled).toBe(true);
    expect(openButton().title).toMatch(/not started its conversation|not running/);

    output('proc-1', { type: 'system', subtype: 'init', session_id: UUID, model: 'm' });
    await settle();
    expect(openButton().disabled).toBe(false);
  });

  it('asks before stopping a running turn, then hands over and shows the terminal beside the chat', async () => {
    const onOpenTerminal = vi.fn();
    await liveChat('proc-1', { onOpenTerminal });
    openButton().click();
    await settle();
    const first = sent('process:handover')[0];
    expect(first).toMatchObject({ processId: 'proc-1', to: 'terminal' });
    expect(first.confirmStop).toBeUndefined();

    // The daemon never stops a turn on its own: it refuses, and the user is asked.
    deliver('process:handover:error', { correlationId: first.correlationId, error: 'Claude is answering.', code: 'turn-running' });
    await settle();
    const confirm = host!.querySelector('[data-testid="claude-handover-confirm-stop"]') as HTMLButtonElement;
    expect(confirm).not.toBeNull();
    confirm.click();
    await settle();
    const second = sent('process:handover')[1];
    expect(second).toMatchObject({ processId: 'proc-1', to: 'terminal', confirmStop: true });

    deliver('process:handover:result', {
      correlationId: second.correlationId, processId: 'proc-1',
      handover: { state: 'terminal', sessionId: UUID, cwd: '/w', terminalProcessId: 'term-1', terminalLive: true, canReturn: false, returnBlocked: 'Exit it there' }
    });
    await settle();
    expect(onOpenTerminal).toHaveBeenCalledWith('term-1', { sessionManagerId: 'sm-1', cwd: '/w' });
    expect(host!.textContent).toMatch(/Continuing in a terminal/);
    const back = host!.querySelector('[data-testid="restart-recovered"]') as HTMLButtonElement;
    expect(back.textContent).toContain('Back to chat');
    expect(back.disabled).toBe(true);
    expect(back.title).toBe('Exit it there');
    // The chat's CLI ending for the handover is not an exit to report.
    deliver('process:exited', { processId: 'proc-1', exitCode: 0 });
    await settle();
    expect(host!.textContent).not.toMatch(/Exited \(0\)/);
  });

  it('Back to chat still asks the daemon when the chat\'s own CLI exit arrived before the handover reply', async () => {
    // The order a real daemon sends: the chat's CLI is ended (process:exited) inside the handover, before its reply.
    const onRestart = vi.fn();
    await liveChat('proc-1', { onRestart });
    openButton().click();
    await settle();
    const ask = sent('process:handover')[0];
    deliver('process:exited', { processId: 'proc-1', exitCode: -1 });
    await settle();
    deliver('process:handover:result', {
      correlationId: ask.correlationId, processId: 'proc-1',
      handover: { state: 'terminal', sessionId: UUID, cwd: '/w', terminalProcessId: 'term-1', terminalLive: true, canReturn: false }
    });
    await settle();
    deliver('process:exited', { processId: 'term-1', exitCode: 0 });
    deliver('process:handover', { processId: 'proc-1', handover: { state: 'terminal-exited', sessionId: UUID, cwd: '/w', terminalProcessId: 'term-1', canReturn: true } });
    await settle();
    const back = host!.querySelector('[data-testid="restart-recovered"]') as HTMLButtonElement;
    expect(back.disabled).toBe(false);
    back.click();
    await settle();
    expect(sent('process:handover')[1]).toMatchObject({ processId: 'proc-1', to: 'chat' });
  });

  it('Back to chat is enabled when the daemon says the terminal exited, and reopens the chat on the resumed process', async () => {
    const onRestart = vi.fn();
    await liveChat('proc-1', { onRestart });
    openButton().click();
    await settle();
    const ask = sent('process:handover')[0];
    deliver('process:handover:result', {
      correlationId: ask.correlationId, processId: 'proc-1',
      handover: { state: 'terminal', sessionId: UUID, cwd: '/w', terminalProcessId: 'term-1', terminalLive: true, canReturn: false }
    });
    await settle();
    deliver('process:handover', { processId: 'proc-1', handover: { state: 'terminal-exited', sessionId: UUID, cwd: '/w', terminalProcessId: 'term-1', canReturn: true } });
    await settle();
    const back = host!.querySelector('[data-testid="restart-recovered"]') as HTMLButtonElement;
    expect(back.disabled).toBe(false);
    back.click();
    await settle();
    const request = sent('process:handover')[1];
    expect(request).toMatchObject({ processId: 'proc-1', to: 'chat' });
    deliver('process:handover:result', { correlationId: request.correlationId, processId: 'proc-1', chatProcessId: 'proc-2', cwd: '/w', handover: null });
    await settle();
    expect(onRestart).toHaveBeenCalledWith(expect.objectContaining({ attachProcessId: 'proc-2', cwd: '/w' }));
  });

  it('a resume that comes back as a fresh conversation says so', async () => {
    const session = await liveChat('proc-1');
    output('proc-1',
      { type: 'system', subtype: 'beagleterm_handover', session_id: UUID },
      { type: 'system', subtype: 'init', session_id: 'a-different-one', model: 'm' });
    await settle();
    expect(session.messages.some((m) => /could not resume the conversation/.test(m.content))).toBe(true);
  });

  it('a conversation picked in the resume list says that, and nothing of a terminal', async () => {
    const session = await liveChat('proc-1');
    output('proc-1',
      { type: 'system', subtype: 'beagleterm_handover', session_id: UUID, detail: 'Resumed here.' },
      { type: 'system', subtype: 'init', session_id: UUID, model: 'm' });
    await settle();
    expect(session.messages.at(-1)?.content).toBe('Resumed here.');
    expect(session.messages.some((m) => /terminal/.test(m.content))).toBe(false);
  });

  it('says that part of the chat is missing where the host could not keep it', async () => {
    const session = await liveChat('proc-1');
    deliver('process:output', { processId: 'proc-1', data: btoa('\n[earlier output is missing: 23 KB could not be kept]\n') });
    await settle();
    expect(session.messages.at(-1)?.content).toMatch(/23 KB could not be kept/);
  });

  it('a resume that names the same conversation says nothing more', async () => {
    const session = await liveChat('proc-1');
    output('proc-1',
      { type: 'system', subtype: 'beagleterm_handover', session_id: UUID },
      { type: 'system', subtype: 'init', session_id: UUID, model: 'm' });
    await settle();
    expect(session.messages.some((m) => /Continued in a terminal/.test(m.content))).toBe(true);
    expect(session.messages.some((m) => /could not resume/.test(m.content))).toBe(false);
  });
});

describe('ClaudeChat whose connection was replaced under a running CLI', () => {
  it('attaches again under the manager it has now, and stops nothing', async () => {
    const onRestart = vi.fn();
    const session = await liveChat('proc-1', { onRestart });
    mockSend.mockClear();
    session.requestRecheck('sm-2');
    await settle();
    expect(onRestart).toHaveBeenCalledTimes(1);
    expect(onRestart.mock.calls[0]).toEqual([expect.objectContaining({ attachProcessId: 'proc-1' }), { quiet: true, sessionManagerId: 'sm-2' }]);
    session.close();
    await destroy();
    expect(sent('process:kill')).toEqual([]);
    expect(sent('desktop:forgetAttachment')).toEqual([]);
  });

  it('waits for an attach that is still out, then attaches again: the answer may come from the connection that is gone', async () => {
    const onRestart = vi.fn();
    const session = openSession();
    mountChat(session, { attachProcessId: 'proc-1', onRestart });
    await settle();
    session.requestRecheck('sm-1');
    await settle();
    expect(onRestart).not.toHaveBeenCalled();
    deliver('process:attached', { processId: 'proc-1', status: 'running' });
    await settle();
    expect(onRestart).toHaveBeenCalledTimes(1);
    expect(session.recheckPending).toBe(false);
  });

  it('does not wait for an attach under a manager that has been replaced', async () => {
    const onRestart = vi.fn();
    const session = openSession();
    mountChat(session, { attachProcessId: 'proc-1', onRestart });
    await settle();
    session.requestRecheck('sm-2');
    await settle();
    expect(onRestart).toHaveBeenCalledWith(expect.objectContaining({ attachProcessId: 'proc-1' }), { quiet: true, sessionManagerId: 'sm-2' });
  });
});

/** A finished thread is stopped by its host and started again by its next message (docs/design/chat-threads.md §4.3). */
describe('ClaudeChat whose finished thread was stopped', () => {
  const rested = (state: string, more: { held?: boolean; rest?: unknown } = {}) => {
    const payload = { processId: 'proc-1', state, held: false, rest: { state } as unknown, ...more };
    // The store's own listener hears it first; this suite clears every listener after each test, that one too.
    claudeRests.set('proc-1', payload.rest);
    deliver('process:rest', payload);
  };
  const text = () => host!.textContent ?? '';

  function type(session: AiChatSession, value: string) {
    session.inputValue = value;
    host!.querySelector('textarea')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
  }

  afterEach(() => { claudeRests.forget('proc-1'); });

  it('stays usable: what is typed goes into the queue, never to the CLI that is gone', async () => {
    const session = await liveChat();
    rested('resting');
    deliver('process:exited', { processId: 'proc-1', exitCode: 0 });
    await settle();
    expect(session.isConnected).toBe(true);
    expect(host!.querySelector('[data-testid="recovered-transcript"]')).toBeNull();

    mockSend.mockClear();
    type(session, 'one more thing');
    await settle();
    expect(sent('process:queue')).toEqual([expect.objectContaining({ processId: 'proc-1', op: 'add', text: 'one more thing' })]);
    expect(inputs('proc-1')).toEqual([]);
    // Shown as a message only when the host really sends it.
    expect(session.messages.some((m) => m.role === 'user' && m.content === 'one more thing')).toBe(false);
  });

  it('goes on in place when it is started again, keeping its messages', async () => {
    const onRestart = vi.fn();
    const session = await liveChat('proc-1', { onRestart });
    session.messages = [...session.messages, { id: 'u1', role: 'user', content: 'typed before', timestamp: new Date() }];
    // The old CLI's last line was cut: it must not be glued to the new one's first.
    deliver('process:output', { processId: 'proc-1', data: btoa('{"type":"assi') });
    rested('resting');
    rested('waking');
    rested('started', { held: true, rest: { state: 'waking' } });
    mockSend.mockClear();
    rested('awake', { rest: null });
    deliver('process:queue', { processId: 'proc-1', queue: { items: [], paused: null, heldForUpgrade: false, interrupting: null }, sent: { id: 'q1', text: 'go on' } });
    output('proc-1',
      { type: 'system', subtype: 'init', session_id: 'cli-1', model: 'm' },
      { type: 'assistant', message: { role: 'assistant', content: [{ type: 'text', text: 'Going on.' }] } });
    await settle();
    expect(onRestart).not.toHaveBeenCalled();
    expect(session.messages.filter((m) => m.role === 'user').map((m) => m.content)).toEqual(['typed before', 'go on']);
    expect(text()).toContain('Going on.');
    expect(inputs('proc-1').map((r) => r.request?.subtype)).toContain('initialize');
  });

  it('opens anew, attached, when another connection held it', async () => {
    const onRestart = vi.fn();
    await liveChat('proc-1', { onRestart });
    rested('resting');
    rested('started', { rest: { state: 'waking' } });
    await settle();
    expect(onRestart).toHaveBeenCalledTimes(1);
    expect(onRestart.mock.calls[0][0]).toMatchObject({ attachProcessId: 'proc-1' });
    expect(onRestart.mock.calls[0][0].recovered).toBeUndefined();
  });

  it('says why it could not be started again, and still takes messages', async () => {
    const session = await liveChat();
    rested('resting', { rest: { state: 'resting', error: 'Claude could not be started again.' } });
    await settle();
    expect(session.status).toBe('Claude could not be started again.');
    expect(session.isConnected).toBe(true);
  });

  it('takes back a message its host refused because it was just stopping it, and queues it once', async () => {
    const session = await liveChat();
    mockSend.mockClear();
    type(session, 'late');
    await settle();
    const { correlationId } = sent('process:input')[0];
    deliver('process:error', { correlationId, processId: 'proc-1', code: 'resting', error: 'x' });
    await settle();
    expect(sent('process:queue')).toEqual([expect.objectContaining({ op: 'add', text: 'late' })]);
    expect(session.messages.some((m) => m.role === 'user' && m.content === 'late')).toBe(false);
  });

  it('ends, with a way back, when its conversation went on elsewhere', async () => {
    const session = await liveChat('proc-1', { onRestart: vi.fn() });
    rested('resting');
    rested('gone', { rest: null });
    await settle();
    expect(session.isConnected).toBe(false);
    expect(host!.querySelector('[data-testid="recovered-transcript"]')).not.toBeNull();
  });

  it('reopened after a reload it reads its conversation back and takes messages, with nothing to resume', async () => {
    const session = openSession();
    mountChat(session, { attachProcessId: 'proc-1', recovered: true, onRestart: vi.fn() });
    await settle();
    const { correlationId } = sent('process:transcript')[0];
    const line = JSON.stringify({ type: 'assistant', message: { role: 'assistant', content: [{ type: 'text', text: 'All done.' }] } }) + '\n';
    deliver('process:transcript:result', {
      correlationId,
      result: { found: true, chunks: [btoa(line)], rest: { state: 'resting' }, queue: { items: [], paused: null, heldForUpgrade: false, interrupting: null } }
    });
    await settle();
    await settle();
    expect(text()).toContain('All done.');
    expect(host!.querySelector('[data-testid="recovered-transcript"]')).toBeNull();
    expect(session.status).toBe('Finished, stopped to save memory');
    expect(session.isConnected).toBe(true);
    mockSend.mockClear();
    type(session, 'next');
    await settle();
    expect(sent('process:queue')).toEqual([expect.objectContaining({ op: 'add', text: 'next' })]);
  });

  it('an attach refused because it was stopped reads it back, and forgets nothing', async () => {
    const onRestart = vi.fn();
    mountChat(openSession(), { attachProcessId: 'proc-1', onRestart });
    await settle();
    const { correlationId } = sent('process:attach')[0];
    deliver('process:error', { correlationId, processId: 'proc-1', code: 'resting', error: 'x' });
    await settle();
    expect(onRestart.mock.calls[0][0]).toMatchObject({ attachProcessId: 'proc-1', recovered: true });
    expect(sent('desktop:forgetAttachment')).toEqual([]);
  });
});

/** `/resume` is the window's own: another conversation of the project opens in a chat of its own, and this one stays as it is. */
describe('ClaudeChat /resume', () => {
  const ID = '11111111-2222-4333-8444-555555555555';
  const props = () => ({ folder: '/home/dev/app', onResumed: vi.fn(), onShowConversation: vi.fn() });
  const list = () => host!.querySelector('[data-testid="claude-resume-list"]');

  function type(session: AiChatSession, value: string) {
    session.inputValue = value;
    host!.querySelector('textarea')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
  }

  it('opens the list and sends Claude nothing', async () => {
    const session = await liveChat('proc-1', props());
    mockSend.mockClear();
    type(session, '/resume parser');
    await settle();
    expect(list()).not.toBeNull();
    expect(sent('claudeconv:list')[0]).toMatchObject({ sessionManagerId: 'sm-1', cwd: '/home/dev/app', query: 'parser' });
    expect(inputs('proc-1')).toEqual([]);
    expect(session.messages.some((m) => m.role === 'user')).toBe(false);
    expect(session.inputValue).toBe('');
  });

  it('goes straight to a named conversation, and opens the chat the host started', async () => {
    const p = props();
    const session = await liveChat('proc-1', p);
    type(session, `/resume ${ID}`);
    await settle();
    const asked = sent('process:claude-resume')[0];
    expect(asked).toMatchObject({ conversationId: ID, command: 'claude', cwd: '/home/dev/app' });
    expect(asked.args).toEqual(expect.arrayContaining(['--print', '--model', 'm']));
    deliver('process:claude-resume:result', { correlationId: asked.correlationId, status: 'resumed', chatProcessId: 'proc-2', conversationId: ID, cwd: '/home/dev/app' });
    await settle();
    expect(p.onResumed).toHaveBeenCalledWith(expect.objectContaining({ chatProcessId: 'proc-2' }));
    expect(list()).toBeNull();
    expect(session.sessionId).toBe('proc-1');
  });

  async function resumeAnother(session: AiChatSession, p: { onResumed: ReturnType<typeof vi.fn> }) {
    type(session, `/resume ${ID}`);
    await settle();
    const asked = sent('process:claude-resume').at(-1)!;
    deliver('process:claude-resume:result', { correlationId: asked.correlationId, status: 'resumed', chatProcessId: 'proc-2', conversationId: ID, cwd: '/home/dev/app' });
    await settle();
    expect(p.onResumed).toHaveBeenCalledOnce();
  }

  it('gives its place to the resumed chat when nothing was said in it', async () => {
    const p = { ...props(), onEnd: vi.fn() };
    await resumeAnother(await liveChat('proc-1', p), p);
    expect(p.onEnd).toHaveBeenCalledOnce();
  });

  it('stays beside the resumed chat when something was said in it', async () => {
    const p = { ...props(), onEnd: vi.fn() };
    const session = await liveChat('proc-1', p);
    type(session, 'hello');
    await settle();
    output('proc-1', { type: 'result', subtype: 'success', is_error: false, result: 'hi' });
    await settle();
    await resumeAnother(session, p);
    expect(p.onEnd).not.toHaveBeenCalled();
  });

  it('is offered on a chat nobody has written in', async () => {
    await liveChat('proc-1', props());
    (host!.querySelector('[data-testid="claude-resume-entry"]') as HTMLButtonElement).click();
    await settle();
    expect(list()).not.toBeNull();
  });

  it('works in the folder its host names, not in the one the terminal has gone to', async () => {
    chatPlaces.stop();
    chatPlaces.start();
    try {
      const onRestart = vi.fn();
      const session = await liveChat('proc-1', { ...props(), args: ['--add-dir', '/a'], cwd: undefined, folder: '/work/other', onRestart });
      deliver('process:placeChanged', { processId: 'proc-1', place: { cwd: '/work/app', isLinkedWorktree: false, detached: false } });
      await settle();
      const box = host!.querySelector<HTMLTextAreaElement>('.input-area textarea')!;
      box.value = '@ap';
      box.setSelectionRange(3, 3);
      box.dispatchEvent(new Event('input', { bubbles: true }));
      await vi.waitFor(() => expect(sent('files:complete')[0]).toMatchObject({ cwd: '/work/app', query: 'ap' }));
      session.inputValue = '';
      host!.querySelector<HTMLButtonElement>('[aria-label="Remove /a"]')!.click();
      expect(onRestart.mock.calls[0][0]).toMatchObject({ cwd: '/work/app' });
    } finally {
      chatPlaces.stop();
      chatPlaces.reset();
    }
  });

  it('can be given extra folders until something is said, and Claude starts again as it is set now', async () => {
    const onRestart = vi.fn();
    const session = await liveChat('proc-1', { ...props(), args: ['--effort', 'high', '--add-dir', '/a'], onRestart });
    const form = () => host!.querySelector<HTMLFormElement>('[data-testid="claude-extra-folders"]');
    expect(form()!.textContent).toContain('/a');
    form()!.querySelector<HTMLButtonElement>('[aria-label="Remove /a"]')!.click();
    expect(onRestart).toHaveBeenCalledWith({ args: ['--effort', 'high', '--model', 'm'], cwd: '/home/dev/app' }, expect.anything());
    type(session, 'hello');
    await settle();
    expect(form()).toBeNull();
  });
});
