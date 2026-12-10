// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, flushSync } from 'svelte';
import StatusPowerMenu from './StatusPowerMenu.svelte';

// The power control was a bare ⏻ with a two-item menu. It is named now, it opens a menu that says
// what each act does, nothing acts from the button itself, and the act that ends work asks first.
let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function render(confirmAction = vi.fn(() => true)) {
  const onAction = vi.fn();
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(StatusPowerMenu, { target: host, props: { onAction, confirmAction } }) as Record<string, unknown>;
  flushSync();
  const button = host.querySelector('[data-testid="status-power"]') as HTMLButtonElement;
  const open = () => { button.click(); flushSync(); };
  const item = (id: string) => host!.querySelector(`[data-testid="${id}"]`) as HTMLButtonElement;
  return { onAction, confirmAction, button, open, item };
}

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

describe('StatusPowerMenu', () => {
  it('is a named control that only opens a menu', () => {
    const { button, open, onAction } = render();
    expect(button.querySelector('.status-label')?.textContent).toBe('Exit…');
    expect(button.getAttribute('aria-label')).toMatch(/^Exit…/);
    expect(button.getAttribute('aria-haspopup')).toBe('menu');
    open();
    expect(button.getAttribute('aria-expanded')).toBe('true');
    expect(onAction).not.toHaveBeenCalled();
    const items = [...host!.querySelectorAll('[role="menuitem"]')];
    expect(items.map((i) => i.getAttribute('data-testid'))).toEqual(['app-reload', 'app-exit', 'app-close-all']);
    for (const i of items) expect(i.querySelector('small')?.textContent?.length).toBeGreaterThan(10);
  });

  it('runs Exit and Reload at once, and closes the menu', () => {
    const { open, item, onAction, confirmAction } = render();
    open();
    item('app-exit').click();
    flushSync();
    expect(onAction).toHaveBeenCalledWith('exit');
    expect(confirmAction).not.toHaveBeenCalled();
    expect(host!.querySelector('[data-testid="power-menu"]')).toBeNull();
    open();
    item('app-reload').click();
    expect(onAction).toHaveBeenLastCalledWith('reload');
  });

  it('asks before Close all, and a "no" ends nothing', () => {
    const no = vi.fn(() => false);
    const { open, item, onAction } = render(no);
    open();
    expect(item('app-close-all').textContent).toContain('Close all…');
    item('app-close-all').click();
    expect(no).toHaveBeenCalledWith(expect.stringMatching(/Stop every session/));
    expect(onAction).not.toHaveBeenCalled();
  });

  it('a "yes" closes everything', () => {
    const { open, item, onAction } = render(vi.fn(() => true));
    open();
    item('app-close-all').click();
    expect(onAction).toHaveBeenCalledWith('close-all');
  });

  it('Escape closes the menu', () => {
    const { open, button } = render();
    open();
    button.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    flushSync();
    expect(host!.querySelector('[data-testid="power-menu"]')).toBeNull();
  });
});
