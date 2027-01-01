// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

/** An agent that waits for the answer to a question it put on a card: the chat needs the user, and says for what. */

// Mounts the REAL chat; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, tick } from 'svelte';

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  getConnectionStatus: () => 'connected',
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
// No xterm in unit tests (AGENTS.md): an agent terminal's block attaches one.
vi.mock('./InlinePtyTerminal.svelte', () => ({ default: () => {} }));

import AcpChat from './AcpChat.svelte';
import { chatActivityState, chatStatusText, createAiChatSession } from '$lib/stores/ai-chat.svelte';
import { surfaces } from '$lib/stores/surfaces.svelte';

const SESSION = 'acp-1';
let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

const deliver = (type: string, payload: Record<string, unknown> = {}) => {
  for (const h of [...(handlers.get(type) ?? [])]) h({ sessionId: SESSION, ...payload });
};

async function settle() {
  await tick();
  await Promise.resolve();
  await tick();
}

/** A chat that a window attaches to while a turn runs; `statement` is what the daemon says is live. */
async function attached(statement: Record<string, unknown> = {}) {
  const session = createAiChatSession();
  session.open({});
  host = document.body.appendChild(document.createElement('div'));
  mounted = mount(AcpChat as never, { target: host, props: { session, sessionManagerId: 'sm-1', attachSessionId: SESSION } } as never) as Record<string, unknown>;
  await settle();
  const attach = mockSend.mock.calls.find((c) => c[0] === 'acp:attach')![1];
  deliver('acp:created', { correlationId: attach.correlationId });
  deliver('acp:attached', { busy: true, pendingPermissionIds: [], ...statement });
  await settle();
  const now = () => [chatActivityState(session, Date.now()), chatStatusText(session), session.pendingInputRequest?.question];
  return { session, now };
}

const WAITS = ['needs-input', 'Waiting for you', 'Which database?'];
const WORKS = ['working', 'Responding...', undefined];

afterEach(async () => {
  if (mounted) await unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  handlers.clear();
  mockSend.mockReset();
  surfaces.reset();
});

describe('an /acp chat whose agent waits on a card', () => {
  it('needs the user while the wait lasts, and works again after it', async () => {
    const { now } = await attached();
    expect(now()).toEqual(WORKS);
    deliver('acp:waitingOn', { sessionId: 'another', waitingOn: 'Not mine?' });
    expect(now()).toEqual(WORKS);
    deliver('acp:waitingOn', { waitingOn: 'Which database?' });
    expect(now()).toEqual(WAITS);
    deliver('acp:waitingOn', { waitingOn: null });
    expect(now()).toEqual(WORKS);
  });

  it('is told of a wait already open when it attaches, and of one that ended meanwhile', async () => {
    const { now } = await attached({ waitingOn: 'Which database?' });
    expect(now()).toEqual(WAITS);
    deliver('acp:created', { correlationId: 'the-other-window' });
    deliver('acp:attached', { busy: true, pendingPermissionIds: [], waitingOn: null });
    await settle();
    expect(now()).toEqual(WORKS);
  });

  it.each(['acp:exited', 'acp:displaced'])('asks nothing any more after %s', async (end) => {
    const { session } = await attached({ waitingOn: 'Which database?' });
    deliver(end);
    await settle();
    expect(session.pendingInputRequest).toBeNull();
  });

  it('a wait of the turn the user stopped is not put to them', async () => {
    const { session } = await attached();
    session.settleTurnLocally('Stopped.');
    deliver('acp:waitingOn', { waitingOn: 'Which database?' });
    expect(session.blockedOnUser).toBe(false);
  });
});

describe('what the agent of an /acp chat asks on a surface', () => {
  const asks = (id: string, ownerProcessId: string, extra: Record<string, unknown> = {}) => surfaces.changed({
    sessionId: 'sm-1',
    surface: {
      id, ownerProcessId, kind: 'markdown', placement: 'panel', state: 'fresh', seq: 1, title: id, actions: [],
      emitter: { name: 'Antigravity chat' }, data: { markdown: id }, review: { state: 'pending', since: '2026-12-01T09:00:00Z' }, ...extra
    }
  });
  const interview = { kind: 'frame', data: { app: 'beagle-interview/1', status: 'asking', questions: [] } };
  const shown = (testid: string) => host!.querySelector(`[data-testid="${testid}"]`);

  it('marks the chat that asks, and no other', async () => {
    await attached();
    asks('plan', 'acp-another');
    asks('round', 'acp-another', interview);
    await settle();
    expect(shown('post-marker')).toBeNull();
    expect(shown('interview-chip')).toBeNull();
    asks('plan', `acp-${SESSION}`);
    asks('round', `acp-${SESSION}`, interview);
    await settle();
    expect(shown('post-marker')).not.toBeNull();
    expect(shown('interview-chip')).not.toBeNull();
  });

  it('draws a report nobody is asked about above the transcript', async () => {
    await attached();
    asks('report', `acp-${SESSION}`, { review: undefined, data: { markdown: 'Three tables moved' } });
    await settle();
    expect(shown('agent-carousel')?.textContent).toContain('report');
  });
});
