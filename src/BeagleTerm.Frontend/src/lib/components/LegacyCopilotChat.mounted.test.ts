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

import LegacyCopilotChat from './LegacyCopilotChat.svelte';
import { createAiChatSession, type AiChatSession } from '$lib/stores/ai-chat.svelte';
import { LEGACY_COPILOT_NOTICE, legacyTranscriptMessages } from '$lib/stores/legacy-copilot';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function mountChat(session: AiChatSession, props: Record<string, unknown> = {}) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(LegacyCopilotChat as never, {
    target: host,
    props: { session, sessionId: 'cp-1', sessionManagerId: 'sm-1', ...props }
  }) as Record<string, unknown>;
  return host;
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
  await Promise.resolve();
  await tick();
}

function answer(found: boolean) {
  const [req] = sent('copilot:transcript');
  deliver('copilot:transcript:result', {
    sessionManagerId: 'sm-1',
    correlationId: req.correlationId,
    result: {
      sessionId: 'cp-1',
      found,
      messages: found
        ? [
            { role: 'assistant', content: 'Run Get-ChildItem -Recurse.' },
            { role: 'tool', content: 'shell: ls' }
          ]
        : []
    }
  });
}

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
  handlers.clear();
  mockSend.mockReset();
});

describe('LegacyCopilotChat', () => {
  it('reads the transcript once, renders it read-only, and offers an ACP chat instead', async () => {
    const session = createAiChatSession();
    session.open({ attachSessionId: 'cp-1' });
    const onStartAcp = vi.fn();
    const root = mountChat(session, { onStartAcp });
    await settle();

    expect(sent('copilot:transcript')).toEqual([
      expect.objectContaining({ sessionManagerId: 'sm-1', sessionId: 'cp-1', correlationId: expect.any(String) })
    ]);
    answer(true);
    await settle();

    expect(session.messages.map((m) => [m.role, m.content])).toEqual([
      ['assistant', 'Run Get-ChildItem -Recurse.'],
      ['system', 'shell: ls']
    ]);
    // No sending: nothing runs behind a legacy chat.
    expect(session.isConnected).toBe(false);
    expect((root.querySelector('textarea') as HTMLTextAreaElement | null)?.disabled ?? true).toBe(true);

    const notice = root.querySelector('[data-testid="recovered-transcript"]');
    expect(notice?.textContent).toContain(LEGACY_COPILOT_NOTICE);
    const button = [...(notice?.querySelectorAll('button') ?? [])].find((b) => b.textContent?.includes('Start an ACP chat'));
    expect(button).toBeDefined();
    button!.click();
    expect(onStartAcp).toHaveBeenCalledTimes(1);
    // Never a copilot:* write (no create/send/close), and the record is not forgotten by a restart offer.
    expect(mockSend.mock.calls.map((c) => c[0]).filter((t) => t !== 'copilot:transcript' && t.startsWith('copilot:'))).toEqual([]);
    expect(sent('desktop:forgetAttachment')).toHaveLength(0);
  });

  it('says so when the host no longer has the transcript', async () => {
    const session = createAiChatSession();
    session.open({ attachSessionId: 'cp-1' });
    const root = mountChat(session);
    await settle();
    answer(false);
    await settle();

    expect(session.messages).toHaveLength(0);
    expect(root.querySelector('[data-testid="recovered-transcript"]')?.textContent).toMatch(/no longer on its host/);
  });

  it('close forgets the layout record only — no RPC, the transcript stays on the host', async () => {
    const session = createAiChatSession();
    session.open({ attachSessionId: 'cp-1' });
    mountChat(session);
    await settle();
    answer(true);
    await settle();
    mockSend.mockClear();

    session.close();
    await unmount(mounted!);
    mounted = null;

    expect(mockSend.mock.calls).toEqual([['desktop:forgetAttachment', { id: 'cp-1' }]]);
  });

  it('a desktop switch (unmount without close) forgets nothing', async () => {
    const session = createAiChatSession();
    session.open({ attachSessionId: 'cp-1' });
    mountChat(session);
    await settle();
    mockSend.mockClear();

    await unmount(mounted!);
    mounted = null;

    expect(sent('desktop:forgetAttachment')).toHaveLength(0);
  });
});

describe('legacyTranscriptMessages', () => {
  it('keeps assistant and user lines, shows tool lines as system, and drops empty ones', () => {
    const at = new Date(0);
    expect(legacyTranscriptMessages([
      { role: 'user', content: 'hi' },
      { role: 'assistant', content: 'hello' },
      { role: 'tool', content: 'read file' },
      { role: 'system', content: '' }
    ], at).map((m) => [m.role, m.content])).toEqual([
      ['user', 'hi'], ['assistant', 'hello'], ['system', 'read file']
    ]);
    expect(legacyTranscriptMessages(null)).toEqual([]);
  });
});
