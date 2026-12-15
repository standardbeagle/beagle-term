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
import { RpcError, type RpcOutcome } from '$lib/stores/rpc';
import type { MobileTransport } from '../transport';
import { ALLOW_ALL_NEEDS_TERMINAL } from '../chat-permission';
import ChatPermission from './ChatPermission.svelte';

let mounted: Record<string, unknown> | null = null;
afterEach(() => { if (mounted) unmount(mounted); mounted = null; document.body.innerHTML = ''; });

function render(level: string, scopes: string[], refuse = false) {
  const sent: Array<[string, Record<string, unknown>]> = [];
  const transport: Pick<MobileTransport, 'request'> = {
    request: async <T,>(method: string, payload: Record<string, unknown> = {}) => {
      sent.push([method, payload]);
      return (refuse ? { ok: false, error: new RpcError('backend', method, 'c', 'That chat is closing') } : { ok: true, value: { level: payload.level } }) as RpcOutcome<T>;
    }
  };
  const host = document.body.appendChild(document.createElement('div'));
  mounted = mount(ChatPermission as never, { target: host, props: { transport, chatId: 'acp_1', via: 'host:box', level, scopes, disabled: false, agent: 'Antigravity' } }) as Record<string, unknown>;
  const pick = (l: string) => host.querySelector<HTMLButtonElement>(`[data-testid="mobile-permission-level"][data-level="${l}"]`)!;
  const by = (id: string) => host.querySelector<HTMLElement>(`[data-testid="${id}"]`);
  return { host, sent, pick, by };
}
const settle = async () => { await new Promise((r) => setTimeout(r, 0)); await tick(); };

describe('ChatPermission', () => {
  it('sends a change to the chat’s own host', async () => {
    const t = render('ask', ['observe', 'respond', 'terminal']);
    t.pick('accept-edits').click();
    await settle();
    expect(t.sent).toEqual([['acp:setPermission', { sessionId: 'acp_1', level: 'accept-edits', sessionManagerId: 'host:box' }]]);
  });

  it('asks once more before Allow all', async () => {
    const t = render('ask', ['terminal']);
    t.pick('allow-all').click();
    await settle();
    expect(t.sent).toEqual([]);
    t.by('mobile-permission-confirm-yes')!.click();
    await settle();
    expect(t.sent[0][1]).toMatchObject({ level: 'allow-all' });
  });

  it('offers no Allow all without Full terminal, and says why', async () => {
    const t = render('ask', ['observe', 'respond', 'chats']);
    expect(t.pick('allow-all').disabled).toBe(true);
    expect(t.host.textContent).toContain(ALLOW_ALL_NEEDS_TERMINAL);
  });

  it('says why a change was refused, and still shows the level the chat has', async () => {
    const t = render('ask', ['terminal'], true);
    t.pick('accept-edits').click();
    await settle();
    expect(t.by('chat-permission-error')!.textContent).toBe('That chat is closing');
    expect(t.pick('ask').getAttribute('aria-checked')).toBe('true');
  });
});
