// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { flushSync, mount, tick, unmount } from 'svelte';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const tryRequest = vi.hoisted(() => vi.fn());
vi.mock('$lib/stores/rpc', () => ({ tryRequest }));

import SignInStartSetting from './SignInStartSetting.svelte';

const HELD = "Windows has BeagleTerm turned off in its own list. Turn it on in Windows Settings > Apps > Startup.";
let app: Record<string, unknown> | undefined;

async function show(status: unknown) {
  tryRequest.mockResolvedValueOnce({ ok: true, value: status });
  app = mount(SignInStartSetting, { target: document.body });
  await settle();
}
async function settle() { for (let i = 0; i < 4; i++) await tick(); flushSync(); }
const toggle = () => document.querySelector<HTMLButtonElement>('[role="switch"]');

describe('SignInStartSetting', () => {
  beforeEach(() => tryRequest.mockReset());
  afterEach(() => { if (app) void unmount(app); app = undefined; document.body.innerHTML = ''; });

  it('shows nothing where Windows would not start this app', async () => {
    await show({ offered: false, on: false });
    expect(toggle()).toBeNull();
  });

  it('shows what Windows answered, with the reason it still will not start', async () => {
    await show({ offered: true, on: false });
    tryRequest.mockResolvedValueOnce({ ok: true, value: { offered: true, on: true, heldBack: HELD } });
    toggle()!.click();
    await settle();
    expect(tryRequest).toHaveBeenLastCalledWith('signin:set', { on: true });
    expect(toggle()!.getAttribute('aria-checked')).toBe('true');
    expect(document.body.textContent).toContain('Apps > Startup');
  });

  it('stays off and says why when the change is refused', async () => {
    await show({ offered: true, on: false });
    tryRequest.mockResolvedValueOnce({ ok: false, error: { message: 'Nothing was changed.' } });
    toggle()!.click();
    await settle();
    expect(toggle()!.getAttribute('aria-checked')).toBe('false');
    expect(document.querySelector('[role="alert"]')?.textContent).toBe('Nothing was changed.');
  });
});
