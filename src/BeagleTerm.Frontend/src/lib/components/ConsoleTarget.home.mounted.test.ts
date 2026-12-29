// @vitest-environment happy-dom
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

vi.mock('$lib/stores/messages', async (original) => ({
  ...(await original<typeof import('$lib/stores/messages')>()),
  send: vi.fn(),
  on: () => () => {},
  discardQueued: vi.fn(),
  onConnectionChange: () => () => {}
}));

// Mounts the REAL dialog; force Svelte's client build (see file-editor.test.ts).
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
import ConsoleTarget from './ConsoleTarget.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { consoleStore } from '$lib/stores/console.svelte';
import { restoreStatus } from '$lib/stores/restore-status.svelte';
import type { DesktopProcess } from '$lib/types/desktop';

let host: HTMLElement;
let mounted: Record<string, unknown> | undefined;
const rebind = vi.fn((..._args: unknown[]) => Promise.resolve(null));

async function open(over: Partial<DesktopProcess> = {}) {
  const cli: DesktopProcess = { id: 'cli', type: 'powershell', name: 'Console', command: 'pwsh', state: 'running', startedAt: '', cliRole: 'cli', ...over };
  mounted = mount(ConsoleTarget, { target: host, props: { cli, fallbackBash: false, psBashLoaded: true } }) as Record<string, unknown>;
  host.querySelector<HTMLButtonElement>('[data-testid="console-target"]')!.click();
  await tick();
}
const row = () => host.querySelector<HTMLElement>('[data-testid="console-machine-row"]')!;
const retry = () => row().querySelector<HTMLButtonElement>('[data-testid="console-machine-retry"]');

beforeEach(() => {
  rebind.mockClear();
  vi.spyOn(desktopStore, 'rebindProcess').mockImplementation(rebind as never);
  host = document.createElement('div');
  document.body.appendChild(host);
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = undefined;
  restoreStatus.reset();
  consoleStore._reset();
  host.remove();
  vi.restoreAllMocks();
});

describe("the console's own machine in the target dialog", () => {
  it('says that its connect failed, and Retry connects it again as the user', async () => {
    restoreStatus.reportConnectFailure({ processId: 'cli', desktopId: 'd1', message: 'bridge down', retry: () => {} });
    await open();
    expect(row().dataset.status).toBe('failed');
    expect(row().textContent).toContain("couldn't connect");
    retry()!.click();
    expect(rebind).toHaveBeenCalledExactlyOnceWith('cli', true);
  });

  // As an older build stored it: the home machine again under its key with the port, and that one the target.
  it('held twice: the button shows the target\'s state, and each row not connected can be tried again', async () => {
    consoleStore.applyRow('cli', { hosts: [{ hostKey: 'u@home', number: 1 }, { hostKey: 'u@home:22', number: 3, processId: 'm3' }], target: 'u@home:22', shell: 'pwsh' });
    await open({ sessionManagerId: 'sm-1', source: { kind: 'ssh', uri: 'workspace://u@home' } });
    const rows = [...host.querySelectorAll<HTMLElement>('[data-testid="console-machine-row"]')];
    expect(rows.map((r) => r.dataset.status)).toEqual(['ready', 'failed']);
    expect(host.querySelector<HTMLElement>('[data-testid="console-target"]')!.dataset.status).toBe('failed');
    rows[1].querySelector<HTMLButtonElement>('[data-testid="console-machine-retry"]')!.click();
    await tick();
    expect(rows[1].dataset.status).toBe('connecting');
    expect(rows[1].querySelector('[data-testid="console-machine-cancel"]')).not.toBeNull();
    expect(rebind).not.toHaveBeenCalled();
  });

  it('offers Retry while it has no session, and none once it is connected', async () => {
    await open();
    expect(row().dataset.status).toBe('connecting');
    retry()!.click();
    expect(rebind).toHaveBeenCalledExactlyOnceWith('cli', true);
    unmount(mounted!);
    await open({ sessionManagerId: 'sm-1' });
    expect(row().dataset.status).toBe('ready');
    expect(retry()).toBeNull();
  });
});
