// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/**
 * Inbox › History mounted over the real notification feed: folded with an unread count, opening it
 * reads it, a fact raised again is one row counted ×N, and × / Clear take rows away.
 */

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { mockSend } = vi.hoisted(() => ({ mockSend: vi.fn() }));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {},
  getConnectionStatus: () => 'connected'
}));

import { mount, unmount, flushSync } from 'svelte';
import InboxHistory from './InboxHistory.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function q(sel: string): HTMLElement | null {
  return host!.querySelector(sel);
}

function all(sel: string): HTMLElement[] {
  return [...host!.querySelectorAll<HTMLElement>(sel)];
}

beforeEach(() => {
  notificationStore.dismissAll();
  host = document.createElement('div');
  document.body.appendChild(host);
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  notificationStore.dismissAll();
});

describe('Inbox › History', () => {
  it('renders nothing when nothing was ever said', () => {
    mounted = mount(InboxHistory, { target: host! });
    flushSync();
    expect(q('[data-testid="inbox-history"]')).toBeNull();
  });

  it('is folded with an unread count, and opening it reads every entry', () => {
    notificationStore.record('Connection failed', 'host-b is down', { severity: 'error' });
    notificationStore.record('Settings saved', 'ok');
    mounted = mount(InboxHistory, { target: host! });
    flushSync();

    expect(q('[data-testid="inbox-history"]')).not.toBeNull();
    expect(all('[data-testid="inbox-history-entry"]')).toHaveLength(0);
    expect(q('[data-testid="inbox-history-unread"]')?.textContent).toContain('2 new');

    (q('#inbox-sec-history') as HTMLButtonElement).click();
    flushSync();

    expect(all('[data-testid="inbox-history-entry"]').map((e) => e.textContent)).toEqual([
      expect.stringContaining('Settings saved'),
      expect.stringContaining('Connection failed')
    ]);
    expect(notificationStore.unreadCount).toBe(0);
    expect(q('[data-testid="inbox-history-unread"]')).toBeNull();
  });

  it('shows a fact raised again as one row counted ×N', () => {
    for (let i = 0; i < 5; i++) {
      notificationStore.record('Session server left running', 'host-a kept its server', { dedupeKey: 'expired:host-a' });
    }
    mounted = mount(InboxHistory, { target: host! });
    flushSync();
    (q('#inbox-sec-history') as HTMLButtonElement).click();
    flushSync();

    const rows = all('[data-testid="inbox-history-entry"]');
    expect(rows).toHaveLength(1);
    expect(rows[0].textContent).toContain('×5');
  });

  it('dismisses one row with × and every row with Clear', () => {
    notificationStore.record('A', 'a');
    notificationStore.record('B', 'b');
    mounted = mount(InboxHistory, { target: host! });
    flushSync();
    (q('#inbox-sec-history') as HTMLButtonElement).click();
    flushSync();

    (q('button[aria-label="Dismiss B"]') as HTMLButtonElement).click();
    flushSync();
    expect(all('[data-testid="inbox-history-entry"]')).toHaveLength(1);

    (q('[data-testid="inbox-history-clear"]') as HTMLButtonElement).click();
    flushSync();
    expect(notificationStore.notifications).toHaveLength(0);
    expect(q('[data-testid="inbox-history"]')).toBeNull();
  });
});
