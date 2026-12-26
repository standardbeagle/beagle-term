// @vitest-environment happy-dom
import { afterEach, beforeEach, expect, it, vi } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { createRawSnippet, flushSync, mount, unmount } from 'svelte';
import { HOLD_MS } from '$lib/utils/question-hold.svelte';
import OverEverything from './OverEverything.svelte';

let mounted: Record<string, unknown> | null = null;
const children = createRawSnippet(() => ({ render: () => '<button id="in-sheet">Open on the computer</button>' }));
const show = (onclose = vi.fn()) => {
  mounted = mount(OverEverything, { target: document.body, props: { onclose, children } });
  flushSync();
  return onclose;
};
const close = () => { if (mounted) void unmount(mounted); mounted = null; flushSync(); };
const shield = () => document.querySelector('[data-testid="sheet-shield"]');

beforeEach(() => vi.useFakeTimers());
afterEach(() => { close(); document.body.replaceChildren(); vi.useRealTimers(); });

it('lies over its sheet until the second tap of a double tap is past', () => {
  show();
  vi.advanceTimersByTime(HOLD_MS - 1);
  flushSync();
  expect(shield()).not.toBeNull();
  vi.advanceTimersByTime(1);
  flushSync();
  expect(shield()).toBeNull();
});

it('Escape closes it alone: a sheet below does not hear the key', () => {
  const below = vi.fn();
  window.addEventListener('keydown', below);
  const onclose = show();
  document.getElementById('in-sheet')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
  window.removeEventListener('keydown', below);
  expect(onclose).toHaveBeenCalledOnce();
  expect(below).not.toHaveBeenCalled();
});

it("gives the focus back, to the page's Back button when what had it is gone", () => {
  document.body.innerHTML = '<button id="opener"></button><button id="back" data-testid="page-full" aria-pressed="true"></button>';
  const opener = document.getElementById('opener')!;
  opener.focus();
  show();
  document.getElementById('in-sheet')!.focus();
  close();
  expect(document.activeElement).toBe(opener);
  show();
  opener.remove();
  close();
  expect(document.activeElement?.id).toBe('back');
});
