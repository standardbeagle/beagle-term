// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL input; force Svelte's client build (see file-editor.test.ts).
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

import { mount, unmount, tick } from 'svelte';
import CommandInput from './CommandInput.svelte';
import { settingsStore } from '$lib/stores/settings.svelte';

/**
 * The shell's command entry is inset in the console pane's frame, at the bottom or at the top (Settings → input
 * position): the component owns its inset for both, so the frame around it needs no rule of its own.
 */
let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(() => {
  if (mounted) unmount(mounted);
  host?.remove();
  host = null;
  mounted = null;
  settingsStore.setInputPosition('bottom');
});

async function render() {
  host = document.createElement('div');
  document.body.appendChild(host);
  const overlay = { activeOverlay: null, openOverlay: vi.fn(), closeOverlay: vi.fn() };
  mounted = mount(CommandInput, { target: host, props: { desktopId: 'd1' } as never, context: new Map([['overlay-manager', overlay]]) }) as Record<string, unknown>;
  await tick();
  return host.querySelector<HTMLElement>('.command-input')!;
}

describe('the command entry, inset in the shell frame', () => {
  it('at the bottom: the inset entry, not mirrored', async () => {
    settingsStore.setInputPosition('bottom');
    const el = await render();
    expect(el).not.toBeNull();
    expect(el.classList.contains('at-top')).toBe(false);
  });

  it('at the top: the same inset entry, mirrored, and it follows the setting live', async () => {
    settingsStore.setInputPosition('top');
    const el = await render();
    expect(el.classList.contains('at-top')).toBe(true);
    settingsStore.setInputPosition('bottom');
    await tick();
    expect(el.classList.contains('at-top')).toBe(false);
  });
});
