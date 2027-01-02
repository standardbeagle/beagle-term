// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({
  update: { phase: 'idle', currentVersion: '1.4.1' } as Record<string, unknown>,
  check: vi.fn(),
  download: vi.fn(),
  apply: vi.fn()
}));
vi.mock('$lib/stores/update.svelte', () => ({
  updateStore: {
    get state() { return h.update; },
    check: h.check,
    download: h.download,
    apply: h.apply
  }
}));
vi.mock('$lib/stores/keybindings.svelte', () => ({
  keybindingsStore: {
    getKeysForAction: (a: string) => ({ 'app:settings': 'Ctrl+,', 'help:toggle': 'F1', 'desktop:close': 'Ctrl+W' } as Record<string, string>)[a] ?? null
  }
}));

import { mount, unmount, flushSync, tick } from 'svelte';
import AppMenu from './AppMenu.svelte';

// The ≡ menu replaced the status bar's ⚙ Settings and ⏻ Exit…: one menu button, keyboard first.
let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function render(confirmAction = vi.fn(() => true), desktopName: string | null = 'Desktop 1') {
  const onAct = vi.fn();
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(AppMenu, { target: host, props: { onAct, confirmAction, desktopName } }) as Record<string, unknown>;
  flushSync();
  const button = host.querySelector('[data-testid="app-menu"]') as HTMLButtonElement;
  const menu = () => document.querySelector('[data-testid="app-menu-list"]') as HTMLElement | null;
  const item = (id: string) => document.querySelector(`[data-testid="${id}"]`) as HTMLButtonElement;
  const key = async (target: Element, k: string) => {
    target.dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true }));
    flushSync();
    await tick();
  };
  return { onAct, confirmAction, button, menu, item, key };
}

beforeEach(() => {
  h.update = { phase: 'idle', currentVersion: '1.4.1' };
  h.check.mockClear(); h.download.mockClear(); h.apply.mockClear();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

describe('AppMenu', () => {
  it('is a menu button that only opens a menu', async () => {
    const { button, menu, onAct } = render();
    expect(button.getAttribute('aria-haspopup')).toBe('menu');
    expect(button.getAttribute('aria-expanded')).toBe('false');
    button.click(); flushSync(); await tick();
    expect(button.getAttribute('aria-expanded')).toBe('true');
    expect(menu()?.getAttribute('role')).toBe('menu');
    expect(onAct).not.toHaveBeenCalled();
    expect([...menu()!.querySelectorAll('[role="menuitem"]')].map((i) => i.getAttribute('data-testid'))).toEqual([
      'app-menu-settings', 'app-menu-shortcuts', 'app-menu-help',
      'app-menu-desktop-close', 'app-menu-desktop-shutdown',
      'app-menu-build', 'app-menu-update', 'app-menu-changelog', 'app-menu-report', 'app-menu-feedback',
      'app-reload', 'app-exit', 'app-close-all'
    ]);
  });

  it('opened by the leader, it starts on the first item, ignores the held Space, and Esc goes back to where the user was', async () => {
    const { button, item, key, menu, onAct } = render();
    const terminal = document.createElement('textarea');
    host!.appendChild(terminal);
    terminal.focus();
    (mounted as unknown as { openFromKeyboard(): void }).openFromKeyboard();
    flushSync(); await tick(); await tick();
    expect(document.activeElement).toBe(item('app-menu-settings'));
    const held = new KeyboardEvent('keydown', { key: ' ', repeat: true, bubbles: true, cancelable: true });
    item('app-menu-settings').dispatchEvent(held);
    expect(held.defaultPrevented).toBe(true);
    await key(document.activeElement!, 'Escape');
    expect(menu()).toBeNull();
    expect(onAct).not.toHaveBeenCalled();
    expect(document.activeElement).toBe(terminal);

    // Opened from its button afterwards, it returns to the button.
    await key(button, 'ArrowDown');
    await key(document.activeElement!, 'Escape');
    expect(document.activeElement).toBe(button);
  });

  it('opens on ↓ at the first item and on ↑ at the last, and arrows, Home and End move', async () => {
    const { button, item, key, menu } = render();
    await key(button, 'ArrowDown');
    expect(document.activeElement).toBe(item('app-menu-settings'));
    await key(document.activeElement!, 'ArrowDown');
    expect(document.activeElement).toBe(item('app-menu-shortcuts'));
    await key(document.activeElement!, 'End');
    expect(document.activeElement).toBe(item('app-close-all'));
    await key(document.activeElement!, 'ArrowDown');
    expect(document.activeElement).toBe(item('app-menu-settings'));
    await key(document.activeElement!, 'ArrowUp');
    expect(document.activeElement).toBe(item('app-close-all'));
    await key(document.activeElement!, 'Home');
    expect(document.activeElement).toBe(item('app-menu-settings'));
    await key(document.activeElement!, 'Escape');
    expect(menu()).toBeNull();

    await key(button, 'ArrowUp');
    expect(document.activeElement).toBe(item('app-close-all'));
  });

  it('closes on Escape and gives the focus back to the button', async () => {
    const { button, key, menu } = render();
    await key(button, 'ArrowDown');
    await key(document.activeElement!, 'Escape');
    expect(menu()).toBeNull();
    expect(document.activeElement).toBe(button);
    expect(button.getAttribute('aria-expanded')).toBe('false');
  });

  it('runs an act and closes', async () => {
    const { button, item, menu, onAct } = render();
    button.click(); flushSync(); await tick();
    item('app-menu-settings').click(); flushSync();
    expect(onAct).toHaveBeenCalledWith('settings');
    expect(menu()).toBeNull();
  });

  it('asks before Close all, and a no ends nothing', async () => {
    const confirmAction = vi.fn(() => false);
    const { button, item, onAct } = render(confirmAction);
    button.click(); flushSync(); await tick();
    item('app-close-all').click(); flushSync();
    expect(confirmAction).toHaveBeenCalledWith(expect.stringMatching(/Stop every session/));
    expect(onAct).not.toHaveBeenCalled();
  });

  it('leaves out the desktop section when no desktop is active', async () => {
    const { button, item } = render(undefined, null);
    button.click(); flushSync(); await tick();
    expect(item('app-menu-desktop-close')).toBeNull();
    expect(item('app-menu-settings')).not.toBeNull();
  });

  it('dots the button while an update is ready, and the row starts it', async () => {
    h.update = { phase: 'available', currentVersion: '1.4.1', availableVersion: '1.4.2' };
    const { button, item, onAct } = render();
    expect(host!.querySelector('[data-testid="app-menu-dot"]')).not.toBeNull();
    expect(button.getAttribute('aria-label')).toMatch(/update/);
    button.click(); flushSync(); await tick();
    expect(item('app-menu-update').textContent).toContain('Update to 1.4.2');
    item('app-menu-update').click(); flushSync();
    expect(h.download).toHaveBeenCalled();
    expect(onAct).not.toHaveBeenCalled();
  });
});
