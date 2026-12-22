// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL dialog and the real focus owner; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { flushSync, mount, unmount } from 'svelte';
import ShutdownDesktopDialog from './ShutdownDesktopDialog.svelte';
import { centerFocus } from '$lib/stores/center-focus.svelte';

let mounted: Record<string, unknown> | null = null;
const onAnswer = vi.fn();

function ask() {
  const host = document.body.appendChild(document.createElement('div'));
  mounted = mount(ShutdownDesktopDialog as never, {
    target: host,
    props: { question: { title: 'Shut down “api”?', lines: ['This ends 3 terminals.'], confirmLabel: 'Shut down', forgets: false }, onAnswer }
  } as never) as Record<string, unknown>;
  flushSync();
}
const focused = () => document.activeElement?.getAttribute('data-testid');

afterEach(async () => {
  if (mounted) await unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
  onAnswer.mockClear();
});

describe('ShutdownDesktopDialog', () => {
  it('asked from a button, its own Shut down has the keyboard', () => {
    document.body.appendChild(document.createElement('button')).focus();
    ask();
    expect(focused()).toBe('shutdown-desktop-confirm');
  });

  it('appearing over a terminal being typed in, it takes the keyboard from it, and gives it to Keep', () => {
    const terminal = document.body.appendChild(document.createElement('textarea'));
    terminal.focus();
    ask();
    expect(focused()).toBe('shutdown-desktop-keep');
    // Nor does "go to what waits for me" hand it to Shut down afterwards.
    expect(centerFocus.takeDeferredDialog()).toBe(false);
    expect(focused()).toBe('shutdown-desktop-keep');
    document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
    expect(onAnswer).toHaveBeenCalledExactlyOnceWith(false);
  });
});
