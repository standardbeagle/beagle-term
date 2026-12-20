// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/**
 * The Inbox lens (spec v11 §3, phase 2a) mounted over the REAL stores: Inbox zero, request cards
 * that are status-only while their dialog is up, Show dialog for a put-off question, Enter that
 * opens and never answers, the roving stop, and an axe pass.
 */

// Force Svelte's client build and its client reactivity (the server build's SvelteMap/SvelteSet
// notify nobody, so the graph and the tree would never update).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});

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
  onConnectionChange: () => () => {},
  discardQueued: () => {},
  getConnectionStatus: () => 'connected'
}));

import { mount, unmount, tick, flushSync } from 'svelte';
import axe from 'axe-core';
import InboxLens from './InboxLens.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { railStore } from '$lib/stores/rail.svelte';
import { authPromptStore } from '$lib/stores/auth-prompts.svelte';
import { serverReplacePromptStore } from '$lib/stores/server-replace-prompt.svelte';
import { inboxStore } from '$lib/stores/inbox.svelte';
import { given } from '$lib/stores/given.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;
let unsubs: (() => void)[] = [];

function emit(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

function sent(type: string): unknown[] {
  return mockSend.mock.calls.filter(([t]) => t === type).map(([, p]) => p);
}

async function settle() {
  for (let i = 0; i < 3; i++) {
    flushSync();
    await tick();
    await Promise.resolve();
  }
}

async function render() {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(InboxLens, { target: host, props: { onFocusWork: vi.fn() } } as never) as Record<string, unknown>;
  await settle();
  return mounted as unknown as { focusFirst(): boolean; reveal(key: string): Promise<boolean> };
}

const card = (key: string) => host!.querySelector<HTMLElement>(`[data-inbox-key="${key}"]`);

beforeEach(() => {
  desktopStore.cleanup();
  desktopStore.initialize();
  emit('desktop:restored', {
    desktops: [{ id: 'dA', name: 'Alpha', sortOrder: 0, isActive: true, foregroundProcessId: null, processes: [], attachments: [] }]
  });
  flushSync();
  railStore.reset();
  authPromptStore.reset();
  serverReplacePromptStore.reset();
  inboxStore().reset();
  unsubs = authPromptStore.subscribe();
  mockSend.mockClear();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  unsubs.forEach((u) => u());
  authPromptStore.reset();
  serverReplacePromptStore.reset();
  railStore.reset();
  mockSend.mockReset();
});

describe('the Inbox lens (spec v11 §3)', () => {
  it('says Inbox zero when nothing needs you and nothing ended', async () => {
    await render();
    expect(host!.querySelector('[data-testid="inbox-zero"]')?.textContent).toContain('Inbox zero');
    expect(host!.querySelector('section')).toBeNull();
  });

  it('lists an answer that came too late only while no terminal on this computer brings its notice', async () => {
    const settledAt = new Date().toISOString();
    given.apply({ daemonInstanceId: 'lens', rev: 1, items: [{
      id: 'd-late', kind: 'answer', to: 'q', title: 'Ship it?', host: 'devbox', hostNames: ['u@devbox:22'], state: 'refused',
      note: 'The agent took the question back', at: settledAt, settledAt, choices: ['ship'], label: 'Ship'
    }] });
    const lost = () => host!.querySelector('[data-testid="given-lost-section"]');
    const managers = vi.spyOn(sessionManagerStore, 'managersOn');
    try {
      managers.mockReturnValue([]);
      await render();
      expect(lost()?.textContent).toContain('Ship it?');
      expect(lost()?.textContent).toContain('Your answer came too late: the agent took the question back.');
      expect(host!.querySelector('[data-testid="inbox-zero"]')).toBeNull();

      unmount(mounted!);
      host!.remove();
      managers.mockReturnValue([{ id: 'sm-here' }] as never);
      await render();
      expect(lost()).toBeNull();
    } finally {
      managers.mockRestore();
      given.apply({ daemonInstanceId: 'lens', rev: 2, items: [] });
    }
  });

  it('a credential is a status-only card: the dialog answers it, the card never does', async () => {
    emit('auth:required', { requestId: 'a1', prompt: 'Password', connectionKey: 'u@devbox:22', hostLabel: 'devbox' });
    emit('auth:required', { requestId: 'a2', prompt: 'Password', connectionKey: 'u@stage:22', hostLabel: 'stage' });
    await render();
    const first = card('auth:a1')!;
    expect(first.closest('section')?.getAttribute('aria-labelledby')).toBe('inbox-sec-needs');
    expect(first.textContent).toContain('devbox needs a password');
    expect(first.textContent).toContain('Authentication dialog open');
    expect(card('auth:a2')!.textContent).toContain('Waiting behind another password dialog');
    expect(first.querySelector('button')).toBeNull();

    first.focus();
    first.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
    await settle();
    expect(sent('auth:response')).toEqual([]);
    expect(sent('auth:cancel')).toEqual([]);
  });

  it('a credential card leads its meta line with the host\'s prompt and wears the needs orb', async () => {
    emit('auth:required', { requestId: 'a1', prompt: '[sudo] password for andy:', connectionKey: 'u@devbox:22', hostLabel: 'devbox' });
    await render();
    const c = card('auth:a1')!;
    expect(c.querySelector('.orb')?.getAttribute('data-s')).toBe('needs');
    // What it is beside how it is: a key tile, the needs orb as its badge.
    expect(c.querySelector('.lead .kind')?.getAttribute('data-icon')).toBe('key');
    expect(c.querySelector('.lead .badge .orb')).not.toBeNull();
    expect(c.textContent).toContain('[sudo] password for andy:');
    expect(c.textContent).not.toMatch(/\bcredential\b/);
  });

  it('a put-off replace question offers Show dialog, which brings the dialog back without answering', async () => {
    serverReplacePromptStore.request({ requestId: 'r1', connectionKey: 'u@stage:22', localVersion: 'b', remoteVersion: 'a', timeoutMs: 60_000 });
    serverReplacePromptStore.putOff();
    await render();
    const c = card('replace:r1')!;
    const btn = c.querySelector<HTMLButtonElement>('[data-testid="inbox-act"]')!;
    expect(btn.textContent).toBe('Show dialog');
    btn.click();
    await settle();
    expect(serverReplacePromptStore.dialogOpen).toBe(true);
    expect(sent('auth:response')).toEqual([]);
    // With the dialog up again the card is status-only.
    expect(card('replace:r1')!.querySelector('[data-testid="inbox-act"]')).toBeNull();
  });

  it('one roving tab stop; arrows, Home and End move it', async () => {
    emit('auth:required', { requestId: 'a1', prompt: 'Password', hostLabel: 'one' });
    emit('auth:required', { requestId: 'a2', prompt: 'Password', hostLabel: 'two' });
    emit('auth:required', { requestId: 'a3', prompt: 'Password', hostLabel: 'three' });
    const lens = await render();
    const stops = () => [...host!.querySelectorAll<HTMLElement>('li[tabindex="0"]')].map((e) => e.dataset.inboxKey);
    expect(stops()).toEqual(['auth:a1']);
    lens.focusFirst();
    await settle();
    const press = async (key: string) => {
      (document.activeElement as HTMLElement).dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true }));
      await settle();
    };
    await press('ArrowDown');
    expect((document.activeElement as HTMLElement).dataset.inboxKey).toBe('auth:a2');
    await press('End');
    expect((document.activeElement as HTMLElement).dataset.inboxKey).toBe('auth:a3');
    await press('Home');
    expect((document.activeElement as HTMLElement).dataset.inboxKey).toBe('auth:a1');
    expect(stops()).toEqual(['auth:a1']);
  });

  it('Ctrl+W on an item is consumed, never closing a desktop', async () => {
    emit('auth:required', { requestId: 'a1', prompt: 'Password', hostLabel: 'one' });
    const lens = await render();
    lens.focusFirst();
    await settle();
    const e = new KeyboardEvent('keydown', { key: 'w', ctrlKey: true, bubbles: true, cancelable: true });
    (document.activeElement as HTMLElement).dispatchEvent(e);
    expect(e.defaultPrevented).toBe(true);
  });

  it('passes axe with cards on screen', async () => {
    emit('auth:required', { requestId: 'a1', prompt: 'Password', hostLabel: 'one' });
    serverReplacePromptStore.request({ requestId: 'r1', connectionKey: 'u@stage:22', localVersion: 'b', remoteVersion: 'a', timeoutMs: 60_000 });
    serverReplacePromptStore.putOff();
    await render();
    const result = await axe.run(host!, {
      rules: { 'color-contrast': { enabled: false }, region: { enabled: false } }
    });
    expect(result.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target).join(' ')}`)).toEqual([]);
  });

  it('the store walks eligible items in order and wraps', async () => {
    emit('auth:required', { requestId: 'a1', prompt: 'Password', hostLabel: 'one' });
    emit('auth:required', { requestId: 'a2', prompt: 'Password', hostLabel: 'two' });
    await render();
    const inbox = inboxStore();
    expect(inbox.eligible.map((e) => e.key)).toEqual(['auth:a1', 'auth:a2']);
    expect(inbox.advance()?.key).toBe('auth:a1');
    expect(inbox.advance()?.key).toBe('auth:a2');
    expect(inbox.advance()?.key).toBe('auth:a1');
  });
});
