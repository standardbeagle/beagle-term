// @vitest-environment happy-dom
import { flushSync, mount, unmount } from 'svelte';
import { afterEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL button; force Svelte's client build (see file-editor.test.ts).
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

const state = vi.hoisted(() => ({ answer: null as string | null, asked: 0 }));
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: { runAgain: async () => { state.asked++; return state.answer; } }
}));

import RunAgain from './RunAgain.svelte';

let shown: ReturnType<typeof mount> | undefined;
afterEach(() => { if (shown) unmount(shown); shown = undefined; document.body.innerHTML = ''; });

describe('Run it again', () => {
  it('says why nothing was typed, and can be pressed again', async () => {
    state.answer = 'Not typed: there is unsent text in this terminal. Send or clear it first.';
    shown = mount(RunAgain, { target: document.body, props: { executionId: 'e-1', line: 'npm run dev' } });
    const button = document.querySelector<HTMLButtonElement>('[data-testid="run-again"]')!;
    button.click();
    await vi.waitFor(() => { flushSync(); expect(document.querySelector('[data-testid="run-again-refused"]')?.textContent).toBe(state.answer); });
    expect(button.disabled).toBe(false);
    state.answer = null;
    button.click();
    await vi.waitFor(() => { flushSync(); expect(document.querySelector('[data-testid="run-again-refused"]')).toBeNull(); });
    expect(state.asked).toBe(2);
  });
});
