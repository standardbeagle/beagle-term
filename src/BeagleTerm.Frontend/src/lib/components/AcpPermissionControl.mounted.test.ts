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

import { mount, unmount, flushSync } from 'svelte';
import AcpPermissionControl from './AcpPermissionControl.svelte';
import { acpPermissionFields, acpPermissionDefault, type AcpPermissionLevel } from '$lib/stores/acp-permission.svelte';

let mounted: ReturnType<typeof mount> | null = null;
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
  acpPermissionDefault.apply('ask');
});

function render(level: AcpPermissionLevel | null, onchange = vi.fn(), disabled = false) {
  const target = document.createElement('div');
  document.body.appendChild(target);
  mounted = mount(AcpPermissionControl, { target, props: { level, disabled, onchange } });
  flushSync();
  return { target, onchange };
}

function choose(target: HTMLElement, value: string) {
  const select = target.querySelector<HTMLSelectElement>('[data-testid="acp-permission-select"]')!;
  select.value = value;
  select.dispatchEvent(new Event('change', { bubbles: true }));
  flushSync();
}

describe('AcpPermissionControl', () => {
  it('shows nothing until the host reports a level', () => {
    const { target } = render(null);
    expect(target.querySelector('[data-testid="acp-level-control"]')).toBeNull();
  });

  it('always shows the level the host reports', () => {
    const { target } = render('accept-edits');
    expect(target.querySelector<HTMLSelectElement>('[data-testid="acp-permission-select"]')!.value).toBe('accept-edits');
    expect(target.querySelector('[data-testid="acp-allow-all-badge"]')).toBeNull();
  });

  it('badges Allow all while it holds', () => {
    const { target } = render('allow-all');
    expect(target.querySelector('[data-testid="acp-allow-all-badge"]')?.textContent?.trim()).toBe('Allow all');
    expect(target.querySelector('[data-testid="acp-level-control"]')!.getAttribute('data-level')).toBe('allow-all');
  });

  it('sends a lower level at once', () => {
    const { target, onchange } = render('allow-all');
    choose(target, 'ask');
    expect(onchange).toHaveBeenCalledWith('ask');
  });

  it('asks before Allow all, and sends it only on the confirmation', () => {
    const { target, onchange } = render('ask');
    choose(target, 'allow-all');
    expect(onchange).not.toHaveBeenCalled();
    target.querySelector<HTMLButtonElement>('[data-testid="acp-allow-all-yes"]')!.click();
    flushSync();
    expect(onchange).toHaveBeenCalledWith('allow-all');
    expect(target.querySelector('[data-testid="acp-allow-all-confirm"]')).toBeNull();
  });

  it('sends nothing when Allow all is cancelled, and shows the level again', () => {
    const { target, onchange } = render('ask');
    choose(target, 'allow-all');
    target.querySelector<HTMLButtonElement>('[data-testid="acp-allow-all-no"]')!.click();
    flushSync();
    expect(onchange).not.toHaveBeenCalled();
    expect(target.querySelector<HTMLSelectElement>('[data-testid="acp-permission-select"]')!.value).toBe('ask');
  });

  it('says what BeagleTerm reviews cannot see before turning it on', () => {
    const { target, onchange } = render('ask');
    choose(target, 'review');
    expect(onchange).not.toHaveBeenCalled();
    const text = target.querySelector('[data-testid="acp-allow-all-confirm"]')!.textContent!;
    expect(text).toContain('It only sees what the agent asks for');
    expect(text).toContain('does not fence the agent in');
    target.querySelector<HTMLButtonElement>('[data-testid="acp-allow-all-yes"]')!.click();
    flushSync();
    expect(onchange).toHaveBeenCalledWith('review');
  });

  it('goes from Allow all down to reviews without another question', () => {
    const { target, onchange } = render('allow-all');
    choose(target, 'review');
    expect(onchange).toHaveBeenCalledWith('review');
  });

  it('is disabled while the chat is not connected', () => {
    const { target } = render('ask', vi.fn(), true);
    expect(target.querySelector<HTMLSelectElement>('[data-testid="acp-permission-select"]')!.disabled).toBe(true);
  });
});

describe('acpPermissionFields', () => {
  it('always carries the user default, so the host can fall back to it', () => {
    acpPermissionDefault.apply('accept-edits');
    expect(acpPermissionFields()).toEqual({ defaultPermission: 'accept-edits' });
  });

  it('carries a requested level', () => {
    expect(acpPermissionFields('accept-edits')).toEqual({ defaultPermission: 'ask', permission: 'accept-edits' });
  });

  it('tells the host a caller opened the chat, and leaves the decision to it', () => {
    expect(acpPermissionFields('accept-edits', true)).toEqual({ defaultPermission: 'ask', permission: 'accept-edits', openedByCaller: true });
    expect(acpPermissionFields('allow-all')).toEqual({ defaultPermission: 'ask', permission: 'allow-all' });
  });

  it('ignores a spelling it does not know', () => {
    expect(acpPermissionFields('yolo')).toEqual({ defaultPermission: 'ask' });
  });
});
