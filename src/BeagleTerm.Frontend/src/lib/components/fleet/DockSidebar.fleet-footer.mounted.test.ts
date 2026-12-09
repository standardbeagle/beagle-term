// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL dock rail; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({ available: true }));

vi.mock('$lib/stores/messages', async (importOriginal) => ({
  ...(await importOriginal<typeof import('$lib/stores/messages')>()),
  on: () => () => {},
  send: vi.fn(),
  onConnectionChange: () => () => {},
  discardQueued: vi.fn()
}));
vi.mock('$lib/stores/rpc', async (importOriginal) => ({
  ...(await importOriginal<typeof import('$lib/stores/rpc')>()),
  request: () => new Promise(() => {}),
  tryRequest: () => new Promise(() => {})
}));
vi.mock('$lib/stores/overlay-manager.svelte', () => ({ getOverlayManager: () => undefined }));
vi.mock('$lib/stores/fleet-allocation.svelte', async () => {
  const { fixtureSnapshot } = await import('$lib/components/fleet/fleet-fixtures');
  const snapshot = fixtureSnapshot();
  return {
    fleetAllocationStore: {
      get available() { return h.available; },
      get snapshot() { return h.available ? snapshot : null; },
      start: () => () => {}
    },
    fleetPanel: { open: vi.fn() }
  };
});

import { mount, unmount, flushSync } from 'svelte';
import DockSidebar from '../DockSidebar.svelte';
import type { Desktop } from '$lib/types/desktop';

const desktop: Desktop = {
  id: 'd1', name: 'Desktop 1', processes: [], foregroundProcessId: null, outputStream: [], createdAt: '2026-01-01T00:00:00Z'
};

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function render() {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(DockSidebar, { target: host, props: { desktop, onForeground: () => {} } });
  flushSync();
  return host;
}

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  h.available = true;
});

describe('DockSidebar fleet summary', () => {
  it('is pegged below the Background column\'s scrolling list, never inside it', () => {
    const root = render();
    const column = root.querySelector('[data-testid="dock-background"]')!;
    const summary = root.querySelector('[data-testid="dock-fleet-summary"]')!;
    expect(summary).not.toBeNull();
    // In the column's own footer, after its scrolling body: the body scrolls, it does not.
    const footer = summary.parentElement!;
    expect(footer.classList.contains('dock-footer')).toBe(true);
    expect(footer.parentElement).toBe(column);
    expect(summary.closest('.dock-column-body')).toBeNull();
    const body = column.querySelector(':scope > .dock-column-body')!;
    expect(body.compareDocumentPosition(footer) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it('is absent until the fleet answers', () => {
    h.available = false;
    const root = render();
    expect(root.querySelector('[data-testid="dock-fleet-summary"]')).toBeNull();
  });
});
