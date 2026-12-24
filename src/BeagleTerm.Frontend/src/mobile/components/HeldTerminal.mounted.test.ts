// @vitest-environment happy-dom
/**
 * A terminal the computer's window has open: wherever the phone types from, it says the same and offers the same
 * "Type anyway", which repeats exactly what was refused with the holder named.
 */
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL components; force Svelte's client build (see file-editor.test.ts).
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
import { createMobileInbox, type MobileInboxStore } from '../mobile-inbox.svelte';
import InboxItem from './InboxItem.svelte';

const NOW = Date.parse('2026-12-24T12:00:00Z');
type Sent = { method: string; payload: Record<string, unknown> };
type Handler = (payload: Record<string, unknown>) => RpcOutcome<unknown>;

const ok = (value: unknown): RpcOutcome<unknown> => ({ ok: true, value });
const heldBy = (method: string, holderClientId: string): RpcOutcome<unknown> =>
  ({ ok: false, error: new RpcError('backend', method, 'c1', 'refused', { code: 'held', holderClientId }) });

function fakeTransport(handlers: Record<string, Handler>) {
  const sent: Sent[] = [];
  const transport: MobileTransport = {
    name: 'dev',
    start: async () => ({ kind: 'ready' }),
    saveFile: async () => ({ name: '', size: 0 }),
    scopes: async () => ['observe', 'respond'],
    request: async <T,>(method: string, payload: Record<string, unknown> = {}) => {
      sent.push({ method, payload });
      return (handlers[method]?.(payload) ?? ok({})) as RpcOutcome<T>;
    },
    on: () => () => {},
    onLink: () => () => {},
    linkStatus: () => 'connected'
  };
  return { transport, typed: () => sent.filter((s) => s.method === 'msg:send' || s.method.startsWith('screen:input')).map((s) => s.payload) };
}

let mounted: Record<string, unknown> | null = null;
let store: MobileInboxStore | null = null;
beforeEach(() => localStorage.clear());
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  store?.stop();
  store = null;
  document.body.innerHTML = '';
});

const accept = (host: HTMLElement) => host.querySelector<HTMLButtonElement>('[data-testid="terminal-type-anyway"]');

async function inboxRow(handlers: Record<string, Handler>) {
  const t = fakeTransport({
    'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [] }),
    'process:listActivity': () => ok({ processes: [{ processId: 'p-ask', sessionManagerId: 'sm-1', state: 'needs-input', agent: 'claude' }] }),
    ...handlers
  });
  const s = (store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false }));
  s.start();
  await vi.waitFor(() => expect(s.inbox.needs).toHaveLength(1));
  const host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(InboxItem as never, { target: host, props: { store: s, row: s.inbox.needs[0] } }) as Record<string, unknown>;
  await tick();
  return { host, ...t };
}

describe('a terminal the computer’s window has open, on the phone', () => {
  it('an inbox card’s quick reply refused as held can be accepted there, and repeats exactly what was refused', async () => {
    const { host, typed } = await inboxRow({
      'msg:send': (p) => (p.force === 'win-1' ? ok({ status: 'delivered' }) : heldBy('msg:send', 'win-1'))
    });
    const reply = host.querySelector<HTMLButtonElement>('[data-testid="mobile-quick-reply"]')!;
    const words = reply.textContent;
    reply.click();
    await vi.waitFor(() => expect(host.textContent).toContain('has this terminal open. Type here anyway?'));
    expect(accept(host), 'the question has no button to answer it').not.toBeNull();

    accept(host)!.click();
    await vi.waitFor(() => expect(typed()).toHaveLength(2));
    expect(typed()).toEqual([{ processId: 'p-ask', text: words }, { processId: 'p-ask', text: words, force: 'win-1' }]);
    await vi.waitFor(() => expect(host.textContent).not.toContain('Type here anyway?'));
  });
});
