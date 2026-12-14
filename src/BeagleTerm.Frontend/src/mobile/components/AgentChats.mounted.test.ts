// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, tick } from 'svelte';
import type { RpcOutcome } from '$lib/stores/rpc';
import type { MobileTransport } from '../transport';
import { ALLOW_ALL_NEEDS_TERMINAL, createAgentChats } from '../agent-chats.svelte';
import AgentChats from './AgentChats.svelte';
import MobilePermissionLevel from './MobilePermissionLevel.svelte';

function fakeTransport(initial: string, waiting = 0) {
  let level = initial;
  const sent: Array<{ method: string; payload: Record<string, unknown> }> = [];
  const transport: Pick<MobileTransport, 'request' | 'onLink'> = {
    request: async <T,>(method: string, payload: Record<string, unknown> = {}): Promise<RpcOutcome<T>> => {
      sent.push({ method, payload });
      if (method === 'acp:setPermission') {
        level = payload.level as string;
        return { ok: true, value: { sessionId: payload.sessionId, level, answered: [] } as T };
      }
      return {
        ok: true,
        value: { chats: [{ sessionId: 'acp_1', agent: 'agy', project: 'web', folder: '/w/web', level, attached: true, waiting }] } as T
      };
    },
    onLink: () => () => {}
  };
  return { transport, sent };
}

let mounted: Record<string, unknown> | null = null;

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
});

const settle = () => new Promise((r) => setTimeout(r, 0));

async function render(level: string, canAllowAll: boolean, waiting = 0) {
  const t = fakeTransport(level, waiting);
  const chats = createAgentChats(t.transport);
  chats.start();
  await settle();
  const host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(AgentChats as never, { target: host, props: { chats, canAllowAll } }) as Record<string, unknown>;
  await tick();
  return { t, host };
}

const q = (host: HTMLElement, id: string) => host.querySelector<HTMLElement>(`[data-testid="${id}"]`);
const levelButton = (host: HTMLElement, level: string) =>
  host.querySelector<HTMLButtonElement>(`[data-testid="mobile-permission-level"][data-level="${level}"]`)!;
const sets = (t: { sent: Array<{ method: string; payload: Record<string, unknown> }> }) => t.sent.filter((s) => s.method === 'acp:setPermission');

describe('Agent chats on the phone', () => {
  it('shows each chat’s level and how many requests wait on the user', async () => {
    const { host } = await render('accept-edits', true, 1);
    expect(q(host, 'mobile-agent-chat')?.dataset.level).toBe('accept-edits');
    expect(levelButton(host, 'accept-edits').getAttribute('aria-checked')).toBe('true');
    expect(levelButton(host, 'ask').getAttribute('aria-checked')).toBe('false');
    expect(q(host, 'mobile-agent-chat-waiting')?.textContent).toBe('1 waiting');
    expect(q(host, 'mobile-permission-allow-all')).toBeNull();
  });

  it('wears an Allow all badge when the chat is at Allow all', async () => {
    const { host } = await render('allow-all', true);
    expect(q(host, 'mobile-permission-allow-all')?.textContent).toBe('Allow all');
  });

  it('sends a change to the chat’s host', async () => {
    const { t, host } = await render('ask', true);
    levelButton(host, 'accept-edits').click();
    await settle();
    await tick();
    expect(sets(t).map((s) => s.payload)).toEqual([{ sessionId: 'acp_1', level: 'accept-edits' }]);
    expect(q(host, 'mobile-agent-chat')?.dataset.level).toBe('accept-edits');
  });

  it('asks once more before Allow all, and Cancel sends nothing', async () => {
    const { t, host } = await render('ask', true);
    levelButton(host, 'allow-all').click();
    await tick();
    expect(q(host, 'mobile-permission-confirm')).not.toBeNull();
    expect(sets(t)).toHaveLength(0);
    q(host, 'mobile-permission-confirm-no')!.click();
    await tick();
    expect(q(host, 'mobile-permission-confirm')).toBeNull();
    expect(sets(t)).toHaveLength(0);

    levelButton(host, 'allow-all').click();
    await tick();
    q(host, 'mobile-permission-confirm-yes')!.click();
    await settle();
    await tick();
    expect(sets(t).map((s) => s.payload.level)).toEqual(['allow-all']);
    expect(q(host, 'mobile-permission-allow-all')).not.toBeNull();
  });

  it('says why the host refused, and keeps the level it had', async () => {
    const t = fakeTransport('ask');
    const request = t.transport.request;
    t.transport.request = (async (method: string, payload?: Record<string, unknown>) =>
      method === 'acp:setPermission'
        ? { ok: false, error: Object.assign(new Error('Not allowed'), { payload: { code: 'forbidden' } }) }
        : request(method, payload)) as unknown as typeof t.transport.request;
    const chats = createAgentChats(t.transport);
    chats.start();
    await settle();
    const host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(AgentChats as never, { target: host, props: { chats, canAllowAll: true } }) as Record<string, unknown>;
    await tick();
    levelButton(host, 'allow-all').click();
    await tick();
    q(host, 'mobile-permission-confirm-yes')!.click();
    await settle();
    await tick();
    expect(q(host, 'mobile-agent-chat-error')?.textContent).toBe(ALLOW_ALL_NEEDS_TERMINAL);
    expect(q(host, 'mobile-agent-chat')?.dataset.level).toBe('ask');
  });

  it('disables Allow all without Full terminal and says why', async () => {
    const { t, host } = await render('ask', false);
    const allowAll = levelButton(host, 'allow-all');
    expect(allowAll.disabled).toBe(true);
    expect(allowAll.title).toBe(ALLOW_ALL_NEEDS_TERMINAL);
    expect(q(host, 'mobile-agent-chats-scope')?.textContent).toBe(ALLOW_ALL_NEEDS_TERMINAL);
    expect(levelButton(host, 'accept-edits').disabled).toBe(false);
    allowAll.click();
    await tick();
    expect(q(host, 'mobile-permission-confirm')).toBeNull();
    expect(sets(t)).toHaveLength(0);
  });
});

describe('MobilePermissionLevel on its own (a chat view’s header)', () => {
  it('shows the level it is given and reports a choice', async () => {
    const chosen: string[] = [];
    const host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(MobilePermissionLevel as never, {
      target: host,
      props: { level: 'accept-edits', canAllowAll: true, agent: 'agy', onchange: (l: string) => void chosen.push(l) }
    }) as Record<string, unknown>;
    await tick();
    expect(q(host, 'mobile-permission')?.dataset.level).toBe('accept-edits');
    levelButton(host, 'accept-edits').click();
    levelButton(host, 'ask').click();
    await tick();
    expect(chosen).toEqual(['ask']);
    levelButton(host, 'allow-all').click();
    await tick();
    expect(q(host, 'mobile-permission-confirm')?.textContent).toContain('agy will run commands');
    expect(chosen).toEqual(['ask']);
    q(host, 'mobile-permission-confirm-yes')!.click();
    await tick();
    expect(chosen).toEqual(['ask', 'allow-all']);
  });

  it('chooses nothing while a change is in flight', async () => {
    const chosen: string[] = [];
    const host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(MobilePermissionLevel as never, {
      target: host,
      props: { level: 'ask', canAllowAll: true, busy: true, onchange: (l: string) => void chosen.push(l) }
    }) as Record<string, unknown>;
    await tick();
    expect(levelButton(host, 'accept-edits').disabled).toBe(true);
    levelButton(host, 'accept-edits').click();
    expect(chosen).toEqual([]);
  });
});
