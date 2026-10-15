// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL table; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { tryRequest } = vi.hoisted(() => ({ tryRequest: vi.fn() }));
vi.mock('$lib/stores/rpc', () => ({ tryRequest }));
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
vi.mock('$lib/stores/keybindings.svelte', () => ({ keybindingsStore: { matchTreeAction: () => null } }));
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: { desktops: [], activeDesktopId: 'd1', activeForegroundProcess: null, captureExecutionTarget: () => null }
}));
vi.mock('$lib/stores/transfer.svelte', () => ({
  transferStore: { get: () => undefined, run: vi.fn() },
  formatBytes: () => '',
  calculateSpeed: () => 0,
  formatSpeed: () => ''
}));
vi.mock('$lib/stores/overlay-manager.svelte', () => ({ getOverlayManager: () => ({}) }));
vi.mock('$lib/stores/session-manager.svelte', () => ({ sessionManagerStore: { getCwd: () => undefined, getSessionManager: () => undefined } }));

import { mount, unmount, tick } from 'svelte';
import ObjectTable from './ObjectTable.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

async function settle() {
  for (let i = 0; i < 4; i++) { await tick(); await Promise.resolve(); }
}

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
  tryRequest.mockReset();
});

const folder = {
  id: 'row-1', typeName: 'System.IO.DirectoryInfo', displayName: 'src', kind: 'directory',
  properties: {}, path: '/repo/src', isExpandable: true,
  columns: [{ name: 'Name', label: 'Name' }], columnValues: ['src']
};

describe('expanding a row whose children cannot be listed', () => {
  it('shows the failure under the row instead of only on the console, and a retry clears it', async () => {
    tryRequest.mockResolvedValueOnce({ ok: false, error: { message: 'The session is busy running a command' } });
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(ObjectTable as never, { target: host, props: { objects: [folder], sessionManagerId: 'sm-1' } }) as Record<string, unknown>;
    await settle();

    (host.querySelector('.tree-btn') as HTMLButtonElement).click();
    await settle();

    expect(tryRequest).toHaveBeenCalledWith('sm:children', { path: '/repo/src', sessionManagerId: 'sm-1' }, expect.anything());
    const error = host.querySelector('[data-testid="children-error"]');
    expect(error?.textContent).toContain('The session is busy running a command');
    // Collapsed again, so the arrow is the retry.
    expect(host.querySelector('[data-tree-row="row-1"]')?.getAttribute('aria-expanded')).toBe('false');

    tryRequest.mockResolvedValueOnce({ ok: true, value: { path: '/repo/src', children: [] } });
    (host.querySelector('.tree-btn') as HTMLButtonElement).click();
    await settle();

    expect(tryRequest).toHaveBeenCalledTimes(2);
    expect(host.querySelector('[data-testid="children-error"]')).toBeNull();
  });
});
