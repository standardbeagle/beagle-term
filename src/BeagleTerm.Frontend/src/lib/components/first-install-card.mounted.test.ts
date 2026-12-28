// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL card; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { flushSync, mount, unmount } from 'svelte';
import FirstInstallCard from './FirstInstallCard.svelte';

let mounted: ReturnType<typeof mount> | null = null;

function show(props: Record<string, unknown>) {
  mounted = mount(FirstInstallCard, { target: document.body, props: props as never });
  flushSync();
}
const button = (id: string) => document.querySelector<HTMLButtonElement>(`[data-testid="${id}"]`)!;

afterEach(() => {
  if (mounted) void unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
});

describe('the first connect to a host without the helper', () => {
  it('says how much goes where, and does nothing until one of two answers is pressed', () => {
    const onSend = vi.fn();
    const onPlain = vi.fn();
    show({ host: 'devbox', setup: { kind: 'firstinstall', reason: 'r', sizeMb: 71 }, onSend, onPlain });
    const text = document.body.textContent!;
    expect(text).toContain('devbox');
    expect(text).toContain('71 MB');
    expect(text).toContain('~/.beagle-term');
    expect(onSend).not.toHaveBeenCalled();
    button('first-install-send').click();
    expect(onSend).toHaveBeenCalledOnce();
    expect(onPlain).not.toHaveBeenCalled();
    button('first-install-plain').click();
    expect(onPlain).toHaveBeenCalledOnce();
  });

  it('leaves the size out when the app does not know it', () => {
    show({ host: 'devbox', setup: { kind: 'firstinstall', reason: 'r', sizeMb: null }, onPlain: () => {} });
    expect(document.body.textContent).toContain('helper is a session server');
  });

  it('shows the sending, with plain SSH still one press away', () => {
    const onPlain = vi.fn();
    show({ host: 'devbox', progress: 'Uploading session server... 38MB / 71MB (53%)', onPlain });
    expect(document.querySelector('[role="status"]')!.textContent).toContain('38MB / 71MB');
    button('first-install-switch').click();
    expect(onPlain).toHaveBeenCalledOnce();
  });

  it('offers no way back once the helper is being put in place', () => {
    show({ host: 'devbox', progress: 'Deploying session server...' });
    expect(button('first-install-switch')).toBeNull();
  });
});
