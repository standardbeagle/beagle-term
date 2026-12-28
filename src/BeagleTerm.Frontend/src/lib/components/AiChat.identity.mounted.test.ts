// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL chats; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, tick } from 'svelte';

const { handlers, sent } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  sent: [] as [string, Record<string, unknown>][]
}));
vi.mock('$lib/stores/messages', () => ({
  send: (type: string, payload: Record<string, unknown>) => sent.push([type, payload]),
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
import ClaudeChat from './ClaudeChat.svelte';
import LegacyCopilotChat from './LegacyCopilotChat.svelte';
import { createAiChatSession } from '$lib/stores/ai-chat.svelte';
import { agentFace } from '$lib/utils/dock-identity';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function show(chat: unknown, props: Record<string, unknown> = {}) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(chat as never, {
    target: host,
    props: { session: createAiChatSession(), sessionManagerId: 'sm-1', ...props }
  }) as Record<string, unknown>;
}

const shown = () => ({
  agent: host!.querySelector<HTMLElement>('[data-testid="agent-icon"]')!.dataset.agent,
  icon: host!.querySelector<HTMLElement>('[data-testid="agent-icon"]')!,
  title: host!.querySelector('.title')!.textContent,
  fill: host!.querySelector<HTMLElement>('.ai-chat')!.style.getPropertyValue('--provider-fill')
});

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
  handlers.clear();
  sent.length = 0;
});

describe('a chat looks like the agent it connects to', () => {
  it.each([
    ['claude', ClaudeChat, {}, 'Claude Chat'],
    ['codex', AcpChat, { command: 'codex' }, 'Codex (ACP)'],
    ['codex', AcpChat, { command: 'codex-acp' }, 'Codex (ACP)'],
    ['agy', AcpChat, { command: 'agy --model x' }, 'Antigravity (ACP)'],
    ['copilot', AcpChat, { command: 'copilot' }, 'Copilot (ACP)'],
    ['copilot', LegacyCopilotChat, { sessionId: 'c1' }, 'Copilot (legacy)']
  ])('%s', (agent, chat, props, title) => {
    show(chat, props);
    const face = agentFace(agent);
    expect(shown()).toMatchObject({ agent, title, fill: face.color });
    expect(shown().icon.textContent).toBe(face.mark);
  });

  it('opencode wears its own logo, shipped with the app', () => {
    show(AcpChat, { command: 'opencode' });
    expect(shown()).toMatchObject({ agent: 'opencode', fill: agentFace('opencode').color });
    expect((shown().icon as HTMLImageElement).src).toMatch(/^data:image\/svg\+xml/);
  });

  it('an agent nobody has heard of gets the face made from its name', () => {
    show(AcpChat, { command: '/opt/frobnicator --serve' });
    expect(shown()).toMatchObject({ agent: 'frobnicator', title: 'frobnicator (ACP)' });
    expect(shown().icon.textContent).toBe('Fr');
  });

  it('a chat brought back without its command takes the agent the host names', async () => {
    show(AcpChat, { attachSessionId: 'acp-1' });
    expect(shown().agent).toBe('acp');
    await tick(); // the attach goes out on mount
    const attach = sent.find(([type]) => type === 'acp:attach')![1];
    const deliver = (type: string, payload: object) => {
      for (const h of [...(handlers.get(type) ?? [])]) h({ sessionId: 'acp-1', correlationId: attach.correlationId, ...payload });
    };
    deliver('acp:created', {});
    deliver('acp:attached', { recovered: true, exited: true, command: 'agy' });
    await tick();
    expect(shown()).toMatchObject({ agent: 'agy', title: 'Antigravity (ACP)', fill: agentFace('agy').color });
  });
});
