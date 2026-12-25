// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { flushSync, mount, unmount } from 'svelte';
import ThreadModePicker from './ThreadModePicker.svelte';
import type { ChatJudge, ThreadMode } from '$lib/stores/chat-queue';

let mounted: Record<string, unknown> | null = null;
let host: HTMLElement | null = null;

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  vi.useRealTimers();
});

function render(judge: ChatJudge): { el: HTMLElement; chosen: ThreadMode[] } {
  const chosen: ThreadMode[] = [];
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ThreadModePicker, { target: host, props: { judge, onChoose: (m: ThreadMode) => chosen.push(m) } });
  flushSync();
  return { el: host, chosen };
}

describe('ThreadModePicker', () => {
  it('shows what the host says, and asks it for a change', () => {
    const { el, chosen } = render({ mode: 'ask', restsUntil: null });
    const select = el.querySelector('select')!;
    expect(select.value).toBe('ask');
    select.value = 'auto';
    select.dispatchEvent(new Event('change', { bubbles: true }));
    expect(chosen).toEqual(['auto']);
    expect(select.value).toBe('ask');
    expect(el.textContent).not.toContain('Check paused');
  });

  it('says that the check is paused, until it is not', () => {
    vi.useFakeTimers();
    const { el } = render({ mode: 'auto', restsUntil: Date.now() + 60_000 });
    expect(el.textContent).toContain('Check paused until');
    vi.advanceTimersByTime(60_001);
    flushSync();
    expect(el.textContent).not.toContain('Check paused');
  });

  it('says nothing about a pause when it is off', () => {
    expect(render({ mode: 'off', restsUntil: Date.now() + 60_000 }).el.textContent).not.toContain('Check paused');
  });
});
