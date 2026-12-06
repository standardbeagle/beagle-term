// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL block; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

// The store keeps SvelteMaps: they must be the client build too, or nothing re-renders on a change.
vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});

// The terminal itself drags in xterm, which no unit test may import (AGENTS.md); the header is what
// is under test here, so the children render nothing.
vi.mock('./InlinePtyTerminal.svelte', () => ({ default: () => {} }));
vi.mock('./PaneInterruptionMarker.svelte', () => ({ default: () => {} }));
vi.mock('./ObjectTable.svelte', () => ({ default: () => {} }));
vi.mock('./OutputBlock.svelte', () => ({ default: () => {} }));
vi.mock('./SlotStartAgain.svelte', () => ({ default: () => {} }));
vi.mock('$lib/stores/session-manager.svelte', () => ({ sessionManagerStore: { getSessionManager: () => undefined } }));
import { mount, unmount, tick } from 'svelte';
import ExecutionBlock from './ExecutionBlock.svelte';

/**
 * A full-screen terminal (the user's Fullscreen, or a docked terminal brought to the front, which
 * fills by itself) says when it covers blocks of its pane that need the user — a failed reattach
 * used to sit hidden under it until the user happened to press Standard.
 */

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function render(props: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  const execution = {
    id: 'e1', command: 'claude', sessionId: 'sm-1', sessionManagerId: 'sm-1', startTime: new Date(),
    outputs: [{ type: 'pty', command: 'claude', args: [], attachSessionId: 'p-1', sessionManagerId: 'sm-1' }]
  };
  mounted = mount(ExecutionBlock, { target: host, props: { execution, isFullscreen: false, ...props } } as never) as Record<string, unknown>;
}

function clear() {
  if (mounted) unmount(mounted);
  host?.remove();
  host = null;
  mounted = null;
}

const q = (sel: string) => host?.querySelector(sel) as HTMLElement | null;

afterEach(clear);

describe('a full-screen terminal block over blocks that need the user', () => {
  it('says how many, and pressing it leaves full screen', async () => {
    const onToggleFullscreen = vi.fn();
    render({ isFullscreen: true, hiddenAttention: 1, onToggleFullscreen });
    await tick();
    const btn = q('[data-testid="hidden-attention"]');
    expect(btn?.textContent?.trim()).toBe('1 terminal needs you');
    btn!.click();
    expect(onToggleFullscreen).toHaveBeenCalledTimes(1);
  });

  it('says nothing when it covers nothing that needs the user, or is not full screen', async () => {
    render({ isFullscreen: true, hiddenAttention: 0 });
    await tick();
    expect(q('[data-testid="hidden-attention"]')).toBeNull();
    clear();
    render({ isFullscreen: false, hiddenAttention: 2 });
    await tick();
    expect(q('[data-testid="hidden-attention"]')).toBeNull();
  });
});
