// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL picker; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, flushSync } from 'svelte';
import AcpAgentPicker from './AcpAgentPicker.svelte';
import type { AcpAgentMenu } from '$lib/utils/acp-command';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

const menu = (extra: Partial<AcpAgentMenu> = {}): AcpAgentMenu => ({
  agents: [
    { id: 'copilot', displayName: 'GitHub Copilot CLI', installHint: 'Install it with npm install -g @github/copilot' },
    { id: 'agy', displayName: 'Antigravity', installHint: null },
    { id: 'opencode', displayName: 'opencode', installHint: 'Install opencode' },
    { id: 'cursor', displayName: 'Cursor', installHint: null }
  ],
  lastAgentId: 'opencode',
  preselect: 'opencode',
  useEnvCommand: false,
  ...extra
});

function render(m: AcpAgentMenu) {
  const onPick = vi.fn();
  const onCancel = vi.fn();
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(AcpAgentPicker, { target: host, props: { menu: m, onPick, onCancel } });
  flushSync();
  const filter = host.querySelector('[data-testid="acp-agent-filter"]') as HTMLInputElement;
  return { onPick, onCancel, filter };
}

function key(el: HTMLElement, k: string) {
  el.dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true }));
  flushSync();
}

function type(input: HTMLInputElement, text: string) {
  input.value = text;
  input.dispatchEvent(new Event('input', { bubbles: true }));
  flushSync();
}

const selected = () => host!.querySelector('.picker-item.selected')?.getAttribute('data-agent-id');
const listed = () => [...host!.querySelectorAll('.picker-item')].map((b) => b.getAttribute('data-agent-id'));

describe('AcpAgentPicker', () => {
  it('opens on the preselected agent, so Enter alone starts the project\'s last agent', () => {
    const { onPick, filter } = render(menu());
    expect(selected()).toBe('opencode');
    expect(host!.querySelector('[data-testid="acp-agent-last"]')?.closest('.picker-item')?.getAttribute('data-agent-id'))
      .toBe('opencode');
    key(filter, 'Enter');
    expect(onPick).toHaveBeenCalledExactlyOnceWith('opencode');
  });

  it('shows each agent\'s display name and its install hint where the registry has one', () => {
    render(menu());
    const copilot = host!.querySelector('[data-agent-id="copilot"]')!;
    expect(copilot.textContent).toContain('GitHub Copilot CLI');
    expect(copilot.querySelector('.picker-hint')?.textContent).toContain('npm install -g @github/copilot');
    expect(host!.querySelector('[data-agent-id="agy"] .picker-hint')).toBeNull();
  });

  it('moves with the arrows, wrapping, and Enter starts the highlighted one', () => {
    const { onPick, filter } = render(menu());
    key(filter, 'ArrowDown');
    expect(selected()).toBe('cursor');
    key(filter, 'ArrowDown');
    expect(selected()).toBe('copilot');
    key(filter, 'ArrowUp');
    expect(selected()).toBe('cursor');
    key(filter, 'ArrowUp');
    key(filter, 'ArrowUp');
    expect(selected()).toBe('agy');
    key(filter, 'Enter');
    expect(onPick).toHaveBeenCalledExactlyOnceWith('agy');
  });

  it('filters as the user types and starts the first match when the preselect is filtered out', () => {
    const { onPick, filter } = render(menu());
    type(filter, 'cur');
    expect(listed()).toEqual(['cursor']);
    expect(selected()).toBe('cursor');
    key(filter, 'Enter');
    expect(onPick).toHaveBeenCalledExactlyOnceWith('cursor');
  });

  it('keeps the preselect highlighted while it still matches', () => {
    const { filter } = render(menu());
    type(filter, 'o');
    expect(listed()).toEqual(['copilot', 'opencode', 'cursor']);
    expect(selected()).toBe('opencode');
  });

  it('does nothing on Enter when nothing matches', () => {
    const { onPick, filter } = render(menu());
    type(filter, 'zzz');
    expect(listed()).toEqual([]);
    key(filter, 'Enter');
    expect(onPick).not.toHaveBeenCalled();
  });

  it('cancels on Escape without starting anything', () => {
    const { onPick, onCancel, filter } = render(menu());
    key(filter, 'Escape');
    expect(onCancel).toHaveBeenCalledOnce();
    expect(onPick).not.toHaveBeenCalled();
  });

  it('falls back to the first agent when the host preselected nothing', () => {
    const { onPick, filter } = render(menu({ lastAgentId: null, preselect: null }));
    expect(selected()).toBe('copilot');
    expect(host!.querySelector('[data-testid="acp-agent-last"]')).toBeNull();
    key(filter, 'Enter');
    expect(onPick).toHaveBeenCalledExactlyOnceWith('copilot');
  });
});
