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

vi.mock('$lib/stores/rpc', () => ({ tryRequest: vi.fn() }));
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
});

function generic(n: number) {
  const columns = [{ name: 'Id', label: 'Id' }, { name: 'Name', label: 'Name' }];
  return Array.from({ length: n }, (_, i) => ({
    id: `obj-${i}`, typeName: 'System.Management.Automation.PSCustomObject', displayName: `item${i}`, kind: 'generic',
    properties: {}, columns, columnValues: [String(i), `item${i}`]
  }));
}

async function mountTable(objects: unknown[]) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ObjectTable as never, { target: host, props: { objects, sessionManagerId: 'sm-1' } }) as Record<string, unknown>;
  await settle();
  return host;
}

describe('a big generic table keeps only the rows near the viewport', () => {
  it('renders a window of 5,000 rows between spacers that stand in for the rest', async () => {
    const el = await mountTable(generic(5000));
    const rows = el.querySelectorAll('.row[data-tree-row]');
    expect(rows.length).toBeGreaterThan(0);
    expect(rows.length).toBeLessThan(400);
    expect(rows[0].getAttribute('data-tree-row')).toBe('obj-0');
    const spacers = el.querySelectorAll<HTMLElement>('.grid-spacer');
    expect(spacers).toHaveLength(2);
    // Unmeasured rows are sized at 22px: the bottom spacer is every row not rendered.
    expect(spacers[1].style.height).toBe(`${(5000 - rows.length) * 22}px`);
  });

  it('a small table renders every row, with no spacers', async () => {
    const el = await mountTable(generic(50));
    expect(el.querySelectorAll('.row[data-tree-row]')).toHaveLength(50);
    expect(el.querySelectorAll('.grid-spacer')).toHaveLength(0);
  });

  it('a big list of objects without columns is windowed too', async () => {
    const plain = Array.from({ length: 5000 }, (_, i) => ({
      id: `p-${i}`, typeName: 'System.Management.Automation.PSCustomObject', displayName: `item${i}`, kind: 'generic',
      properties: { Id: i }
    }));
    const el = await mountTable(plain);
    const rows = el.querySelectorAll('.fallback-row');
    expect(rows.length).toBeGreaterThan(0);
    expect(rows.length).toBeLessThan(400);
    expect(el.querySelectorAll('.grid-spacer')).toHaveLength(2);
  });
});

