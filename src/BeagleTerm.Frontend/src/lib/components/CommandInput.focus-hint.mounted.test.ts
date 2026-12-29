// @vitest-environment happy-dom
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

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
import { desktopStore } from '$lib/stores/desktop.svelte';
import { connectionStore } from '$lib/stores/connection.svelte';

/**
 * The hint that names the way back to the entry lies over the entry, in a short one over its middle. It is text, not a control
 * of its own. That a click on it reaches the entry needs a real layout: cli-frame.spec.ts.
 */
let host: HTMLElement;
let mounted: Record<string, unknown>;

const input = () => host.querySelector<HTMLTextAreaElement>('textarea.input')!;
const hint = () => host.querySelector<HTMLElement>('[data-testid="focus-hint"]');
const wrapper = () => host.querySelector<HTMLElement>('.input-wrapper')!;

beforeEach(async () => {
  vi.spyOn(desktopStore, 'isSessionReady', 'get').mockReturnValue(true);
  // While the link is down the bar says that instead of the hints.
  vi.spyOn(connectionStore, 'bridgeStatus', 'get').mockReturnValue('connected');
  host = document.createElement('div');
  document.body.appendChild(host);
  const overlay = { activeOverlay: null, openOverlay: vi.fn(), closeOverlay: vi.fn() };
  mounted = mount(CommandInput, { target: host, props: { desktopId: 'd1' } as never, context: new Map([['overlay-manager', overlay]]) }) as Record<string, unknown>;
  await tick();
  input().blur();
  await tick();
});

afterEach(() => {
  unmount(mounted);
  host.remove();
  vi.restoreAllMocks();
});

describe('the hint that names the way back to the command entry', () => {
  it('is text, with no control in it that could take a click from the entry', () => {
    expect(hint()?.querySelector('kbd')?.textContent).toBeTruthy();
    expect(hint()!.closest('button, a, [role="button"], [tabindex]')).toBeNull();
    expect(hint()!.querySelector('button, a, [role="button"], [tabindex]')).toBeNull();
  });

  it('has its tooltip on the entry, and both go once the entry has the keyboard', async () => {
    expect(wrapper().title).toBe(`Focus command input (${hint()!.querySelector('kbd')!.textContent})`);
    input().focus();
    await tick();
    expect(hint()).toBeNull();
    expect(wrapper().hasAttribute('title')).toBe(false);
  });
});
