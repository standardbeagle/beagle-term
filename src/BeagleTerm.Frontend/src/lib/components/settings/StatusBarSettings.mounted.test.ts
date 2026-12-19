// @vitest-environment happy-dom
/**
 * Settings → Status bar: the configured commands can be put in the order the bar shows them, by dragging a row or
 * from the keyboard (the row's Move up / Move down, or Alt+↑ / Alt+↓), and the order is saved with the list.
 */
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
const { mockSend, stored } = vi.hoisted(() => ({ mockSend: vi.fn(), stored: { value: '' } }));
vi.mock('$lib/stores/messages', () => ({
  on: () => () => {},
  send: (...args: unknown[]) => mockSend(...args),
  onConnectionChange: () => () => {},
  discardQueued: () => {},
  getConnectionStatus: () => 'connected',
}));
vi.mock('$lib/stores/ui-prefs', () => ({
  loadUiPrefs: async (keys: string[], onValue: (k: string, v: string | null) => void) => {
    await Promise.resolve(); // the stored value answers later, as the real request does
    for (const k of keys) onValue(k, stored.value);
    return true;
  },
}));
vi.mock('$lib/stores/status-items-wiring', () => ({
  statusItemsDeps: { connectedSessionManagers: () => [], hostOf: () => null, configured: () => [] },
}));

import { mount, unmount, tick } from 'svelte';
import StatusBarSettings from './StatusBarSettings.svelte';
import { statusCommands } from '$lib/stores/status-commands.svelte';

const three = [
  { id: 'a', label: 'Alpha', command: 'alpha', host: 'local', intervalSeconds: 30 },
  { id: 'b', label: 'Beta', command: 'beta', host: 'local', intervalSeconds: null },
  { id: 'c', label: 'Gamma', command: 'gamma', host: 'local', intervalSeconds: 60 },
];

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

beforeEach(() => {
  stored.value = JSON.stringify(three);
  statusCommands.resetForTests();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  host?.remove();
  host = null;
  mounted = null;
  mockSend.mockReset();
});

async function render() {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(StatusBarSettings, { target: host }) as Record<string, unknown>;
  await statusCommands.whenLoaded();
  await tick();
}

const order = () => [...host!.querySelectorAll<HTMLElement>('li.sk-item')].map((li) => li.dataset.skKey);
const savedOrder = () => {
  const sets = mockSend.mock.calls.filter((c) => c[0] === 'ui:pref:set');
  return (JSON.parse(sets.at(-1)![1].value) as { id: string }[]).map((c) => c.id);
};
const button = (label: string) => host!.querySelector<HTMLButtonElement>(`button[aria-label="${label}"]`)!;

describe('reordering the status-bar commands', () => {
  it('Move down / Move up move a command one place and save the list in its new order', async () => {
    await render();
    expect(order()).toEqual(['a', 'b', 'c']);
    // The first cannot go up, the last cannot go down.
    expect(button('Move Alpha up').disabled).toBe(true);
    expect(button('Move Gamma down').disabled).toBe(true);

    button('Move Alpha down').click();
    await tick(); await tick();
    expect(order()).toEqual(['b', 'a', 'c']);
    expect(savedOrder()).toEqual(['b', 'a', 'c']);
    // Focus stays on the moved command.
    await vi.waitFor(() => expect(document.activeElement?.closest('li')?.dataset.skKey).toBe('a'));

    button('Move Gamma up').click();
    await tick(); await tick();
    expect(savedOrder()).toEqual(['b', 'c', 'a']);
  });

  it('Alt+↑ / Alt+↓ anywhere in a row move it, and the new place is read out', async () => {
    await render();
    const row = host!.querySelector<HTMLElement>('li[data-sk-key="c"]')!;
    button('Edit Gamma').dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowUp', altKey: true, bubbles: true }));
    await tick(); await tick();
    expect(order()).toEqual(['a', 'c', 'b']);
    await vi.waitFor(() => expect(host!.querySelector('[role="status"]')?.textContent).toContain('Moved Gamma to position 2 of 3'));
    // Without Alt the arrows are left alone.
    row.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowUp', bubbles: true }));
    await tick();
    expect(order()).toEqual(['a', 'c', 'b']);
  });

  it('dragging a row by its handle onto another puts it in that place', async () => {
    await render();
    const handles = host!.querySelectorAll<HTMLElement>('[data-testid="collection-drag-handle"]');
    expect(handles).toHaveLength(3);
    handles[0].dispatchEvent(new Event('dragstart', { bubbles: true }));
    const target = host!.querySelector<HTMLElement>('li[data-sk-key="c"]')!;
    const over = new Event('dragover', { bubbles: true, cancelable: true });
    target.dispatchEvent(over);
    expect(over.defaultPrevented).toBe(true);
    target.dispatchEvent(new Event('drop', { bubbles: true, cancelable: true }));
    await tick(); await tick();
    expect(order()).toEqual(['b', 'c', 'a']);
    expect(savedOrder()).toEqual(['b', 'c', 'a']);
  });

  it('a drag that never started moves nothing', async () => {
    await render();
    const target = host!.querySelector<HTMLElement>('li[data-sk-key="a"]')!;
    const over = new Event('dragover', { bubbles: true, cancelable: true });
    target.dispatchEvent(over);
    expect(over.defaultPrevented).toBe(false);
    target.dispatchEvent(new Event('drop', { bubbles: true, cancelable: true }));
    await tick();
    expect(order()).toEqual(['a', 'b', 'c']);
    expect(mockSend.mock.calls.some((c) => c[0] === 'ui:pref:set')).toBe(false);
  });

  it('a list of one offers no reorder controls', async () => {
    stored.value = JSON.stringify([three[0]]);
    await render();
    expect(host!.querySelector('[data-testid="collection-drag-handle"]')).toBeNull();
    expect(host!.querySelector('[data-sk-move]')).toBeNull();
  });
});
