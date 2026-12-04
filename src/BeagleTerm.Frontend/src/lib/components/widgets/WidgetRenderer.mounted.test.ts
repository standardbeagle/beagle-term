// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL renderer and widget; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

import { mount, unmount, tick } from 'svelte';
import WidgetRenderer from './WidgetRenderer.svelte';
import { HANG_MS } from '../../../test-setup/test-timeouts';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

/**
 * The widget module is a dynamic import, and the first one in a file is a cold transform that
 * takes hundreds of ms: wait for the pending branch to go (bounded), then a few turns more.
 */
async function settle(el: HTMLElement) {
  const deadline = Date.now() + HANG_MS;
  while ((!el.textContent?.trim() || el.textContent.includes('Loading widget...')) && Date.now() < deadline) {
    await tick();
    await new Promise((r) => setTimeout(r, 20));
  }
  for (let i = 0; i < 3; i++) { await tick(); await new Promise((r) => setTimeout(r, 5)); }
}

const client = { call: vi.fn(async () => ({ ok: false as const, error: { message: 'aborted', code: 'aborted' } })), abortAll: () => {} };
const node = (i: number, extra: Record<string, unknown> = {}) => ({
  Hash: `h${i}`, ShortHash: `s${i}`, Subject: `subject ${i}`, Author: 'a', AuthorDate: '2026-11-01T00:00:00Z',
  Parents: [`h${i + 1}`], Refs: [], Column: 0, ...extra
});

function render(data: Record<string, unknown> | null) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(WidgetRenderer as never, {
    target: host,
    props: { widget: { kind: 'gitDag', data }, client }
  }) as Record<string, unknown>;
  return host;
}

describe('WidgetRenderer', () => {
  it('renders a session-bound widget once its module loads', async () => {
    const el = render({ Nodes: [node(0), node(1)], Edges: [{ From: 'h0', To: 'h1' }], MaxColumns: 1 });
    await settle(el);
    expect(el.textContent).toContain('Commit Graph');
    expect(el.textContent).toContain('subject 1');
  });

  it('a widget that throws on its payload shows the error, not a spinner that never stops', async () => {
    // No payload at all: the widget reads `data.Nodes`, so this throws inside the widget's own
    // render. (A node missing Refs used to be the vector; GitDagWidget now normalises its nodes.)
    const el = render(null);
    await settle(el);
    expect(el.textContent).not.toContain('Loading widget...');
    expect(el.textContent).toContain('Widget render error (gitDag)');
  });
});
