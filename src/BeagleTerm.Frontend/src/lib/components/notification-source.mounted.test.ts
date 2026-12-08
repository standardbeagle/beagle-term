// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL toast and Inbox › History; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

vi.mock('$lib/stores/messages', () => ({
  send: () => {},
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {},
  getConnectionStatus: () => 'connected'
}));

import { mount, unmount, flushSync } from 'svelte';
import NotificationToast from './NotificationToast.svelte';
import InboxHistory from './rail/InboxHistory.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import type { NotificationTarget } from '$lib/stores/notification-target';

const where = new Map<string, NotificationTarget>();
const focused: NotificationTarget[] = [];

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function render(component: unknown) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(component as never, { target: host, props: {} }) as Record<string, unknown>;
  flushSync();
  return host;
}

function buttonNamed(root: HTMLElement, text: string): HTMLButtonElement | undefined {
  return [...root.querySelectorAll('button')].find((b) => b.textContent?.trim() === text) as HTMLButtonElement | undefined;
}

beforeEach(() => {
  vi.useFakeTimers();
  notificationStore.dismissAll();
  where.clear();
  focused.length = 0;
  notificationStore.setSourceFocus({
    resolve: (n) => where.get(n.origin?.processId ?? '') ?? { kind: 'none' },
    focus: (t) => { focused.push(t); }
  });
});

afterEach(() => {
  if (mounted) unmount(mounted);
  host?.remove();
  host = null;
  mounted = null;
  notificationStore.setSourceFocus(null);
  vi.useRealTimers();
});

describe('toast: go to source', () => {
  it('is a real, labelled button that focuses the source and closes the toast', () => {
    where.set('p1', { kind: 'focus', desktopId: 'd1', desktopName: 'Main', processId: 'p1' });
    notificationStore.showToast('Connection failed', 'host down', 'error', { demand: 'Decide', origin: { processId: 'p1' } });
    const root = render(NotificationToast);

    const button = buttonNamed(root, 'Go to source');
    expect(button).toBeDefined();
    expect(button!.type).toBe('button');
    expect(button!.getAttribute('aria-label')).toContain('“Main”');

    button!.click();
    flushSync();

    expect(focused).toHaveLength(1);
    expect(notificationStore.toasts).toHaveLength(0);
    expect(root.querySelector('.toast')).toBeNull();
    expect(notificationStore.notifications[0].read).toBe(true);
  });

  it('says a detached desktop is detached, with no button', () => {
    where.set('p-away', { kind: 'detached', desktopId: 'away', desktopName: 'Away' });
    notificationStore.showToast('Interrupted', 'x', 'warning', { demand: 'Decide', origin: { processId: 'p-away' } });
    const root = render(NotificationToast);

    expect(buttonNamed(root, 'Go to source')).toBeUndefined();
    expect(root.textContent).toContain('detached desktop “Away”');
  });

  it('offers nothing for a notice about nothing in particular', () => {
    notificationStore.showToast('Settings saved', 'ok', 'info');
    const root = render(NotificationToast);

    expect(buttonNamed(root, 'Go to source')).toBeUndefined();
    expect(root.querySelector('.source-note')).toBeNull();
    // Dismiss is still there, and still a button.
    expect(root.querySelector('button[aria-label="Dismiss notification"]')).not.toBeNull();
  });
});

describe('Inbox › History: go to source', () => {
  it('focuses the source and keeps the entry listed', () => {
    where.set('p1', { kind: 'focus', desktopId: 'd1', desktopName: 'Main', processId: 'p1' });
    notificationStore.record('Something needs your input', 'Claude is asking', {
      severity: 'warning', demand: 'Blocked', origin: { processId: 'p1' }
    });
    const root = render(InboxHistory);
    expect(notificationStore.unreadCount).toBe(1);
    (root.querySelector('#inbox-sec-history') as HTMLButtonElement).click();
    flushSync();

    buttonNamed(root, 'Go to source')!.click();
    flushSync();

    expect(focused).toEqual([{ kind: 'focus', desktopId: 'd1', desktopName: 'Main', processId: 'p1' }]);
    expect(notificationStore.notifications[0].read).toBe(true);
    // Still listed: going to look is not the same as dismissing it.
    expect(notificationStore.notifications).toHaveLength(1);
  });
});
