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

const { tryRequest, executeOn, setInputOf } = vi.hoisted(() => ({
  tryRequest: vi.fn(), executeOn: vi.fn(() => true), setInputOf: vi.fn()
}));
vi.mock('$lib/stores/rpc', () => ({ tryRequest }));
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
vi.mock('$lib/stores/keybindings.svelte', () => ({ keybindingsStore: { matchTreeAction: () => null } }));
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: {
    desktops: [{ id: 'd1', processes: [{ id: 'p1', sessionManagerId: 'sm-1' }] }],
    activeDesktop: { id: 'd1', processes: [{ id: 'p1', sessionManagerId: 'sm-1' }] },
    activeDesktopId: 'd1', activeForegroundProcess: null, captureExecutionTarget: () => null,
    executeOn, setInputOf, execute: vi.fn(), setInput: vi.fn()
  }
}));
vi.mock('$lib/stores/center-focus.svelte', () => ({ centerFocus: { request: vi.fn() } }));
vi.mock('$lib/stores/transfer.svelte', () => ({
  transferStore: { get: () => undefined, run: vi.fn() },
  formatBytes: () => '',
  calculateSpeed: () => 0,
  formatSpeed: () => ''
}));
vi.mock('$lib/stores/overlay-manager.svelte', () => ({ getOverlayManager: () => ({}) }));
vi.mock('$lib/stores/session-manager.svelte', () => ({ sessionManagerStore: { getCwd: () => undefined, getSessionManager: () => undefined } }));

import { mount, unmount, tick } from 'svelte';

import ObjectResult from './ObjectResult.svelte';
import { rememberView } from './styled-view';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

async function settle() {
  for (let i = 0; i < 6; i++) { await tick(); await Promise.resolve(); }
}

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

const columns = [{ name: 'Name', label: 'Name' }];
const rows = [{ id: 'r1', typeName: 'X', displayName: 'a', kind: 'generic', properties: { Name: 'a' }, columns, columnValues: ['a'] }];

describe('object result view switch', () => {
  it("the block's Grid action switches a Text result to the grid, and mounting is not a request", async () => {
    rememberView('k1', 'text');
    const props = $state({ objects: rows, sessionManagerId: 'sm-1', viewKey: 'k1', gridRequest: 3 });
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(ObjectResult as never, { target: host, props }) as Record<string, unknown>;
    await settle();
    expect(host.querySelector('[data-testid="plain-result"]')).not.toBeNull();
    expect(host.querySelector('.grid-filter')).toBeNull();

    props.gridRequest = 4;
    await settle();
    expect(host.querySelector('[data-testid="plain-result"]')).toBeNull();
    expect(host.querySelector('.grid-filter')).not.toBeNull();
  });
});
