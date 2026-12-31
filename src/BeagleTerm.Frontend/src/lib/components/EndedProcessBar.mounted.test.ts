// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL bar; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, flushSync } from 'svelte';
import type { DesktopProcess } from '$lib/types/desktop';
import EndedProcessBar from './EndedProcessBar.svelte';

let bar: ReturnType<typeof mount> | null = null;
afterEach(async () => { if (bar) await unmount(bar); bar = null; document.body.innerHTML = ''; });

function words(over: Partial<DesktopProcess>): string {
  const process = { id: 'p', name: 'p', command: 'p', startedAt: '', state: 'running', type: 'pty', ...over } as DesktopProcess;
  bar = mount(EndedProcessBar, { target: document.body, props: { process, action: { run: vi.fn(), label: 'Close', removesProcess: true } } });
  flushSync();
  return document.querySelector('[data-testid="ended-process-bar"] .label')!.textContent!;
}

describe('EndedProcessBar', () => {
  it('blames no restart for a chat: its agent may have ended by itself', () => {
    expect(words({ type: 'agent' })).toMatch(/has no agent running$/);
  });

  it('says which terminal a restart took, and with which code one exited', async () => {
    expect(words({})).toMatch(/lost its session when the session daemon restarted$/);
    await unmount(bar!); bar = null; document.body.innerHTML = '';
    expect(words({ state: 'exited', exitCode: 3 })).toMatch(/exited with code 3$/);
  });
});
