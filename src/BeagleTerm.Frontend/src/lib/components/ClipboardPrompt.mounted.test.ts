// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({
  current: null as null | { kind: 'read' | 'write'; preview?: string; truncated?: boolean },
  answer: vi.fn()
}));

vi.mock('$lib/stores/clipboard-prompt.svelte', () => ({
  clipboardPrompt: {
    get current() { return h.current; },
    answer: (...a: unknown[]) => h.answer(...a)
  }
}));

import { mount, unmount, tick } from 'svelte';
import ClipboardPrompt from './ClipboardPrompt.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function pressEscape(): KeyboardEvent {
  const e = new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true });
  document.body.dispatchEvent(e);
  return e;
}

beforeEach(async () => {
  h.current = null;
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ClipboardPrompt, { target: host } as never) as Record<string, unknown>;
  await tick();
  h.answer.mockClear();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

describe('ClipboardPrompt Escape', () => {
  it('leaves Escape alone when no question is showing, so every other dialog can close', () => {
    const e = pressEscape();
    expect(e.defaultPrevented).toBe(false);
    expect(h.answer).not.toHaveBeenCalled();
  });

  it('refuses the question on screen', () => {
    h.current = { kind: 'read' };
    const e = pressEscape();
    expect(e.defaultPrevented).toBe(true);
    expect(h.answer).toHaveBeenCalledWith(false);
  });
});
