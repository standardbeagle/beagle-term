// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({ record: vi.fn() }));
vi.mock('$lib/utils/client-diagnostics', () => ({
  recordDiagnostic: (...a: unknown[]) => h.record(...a)
}));

import { mount, unmount, flushSync } from 'svelte';
import Fixture, { probe } from './IsolatedRegion.fixture.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function render(isolated: boolean) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(Fixture, { target: host, props: { isolated } });
  flushSync();
}

afterEach(() => {
  probe.broken = false;
  probe.counter = 0;
  try { if (mounted) unmount(mounted); } catch { /* a broken control may not unmount cleanly */ }
  mounted = null;
  host?.remove();
  host = null;
  h.record.mockClear();
});

/**
 * A store write runs every effect of the page in one flush. A region that throws while drawing must
 * fail on its own: the store's `flushSync()` must not throw to its caller (a reconnect continuation
 * that then never opened its tab's session), and the rest of the window must keep drawing.
 */
describe('IsolatedRegion', () => {
  it('without it, one region that throws makes the store write throw (the bug it exists for)', () => {
    render(false);
    expect(() => flushSync(() => { probe.broken = true; })).toThrow('region draw failed');
  });

  it('keeps the failure inside the region: the flush goes on, siblings draw, and the error is logged', () => {
    render(true);
    expect(host!.querySelector('[data-testid="region"]')!.textContent).toBe('drawn');

    expect(() => flushSync(() => { probe.broken = true; probe.counter = 1; })).not.toThrow();

    expect(host!.querySelector('[data-testid="region-failed"]')).not.toBeNull();
    expect(host!.querySelector('[data-testid="sibling"]')!.textContent).toBe('1');
    expect(h.record).toHaveBeenCalledWith('render', '[probe]', expect.any(Error));

    // Later writes flush normally.
    expect(() => flushSync(() => { probe.counter = 2; })).not.toThrow();
    expect(host!.querySelector('[data-testid="sibling"]')!.textContent).toBe('2');
  });

  it('Retry draws the region again once it can', () => {
    render(true);
    flushSync(() => { probe.broken = true; });
    probe.broken = false;
    (host!.querySelector('[data-testid="region-failed"] button') as HTMLButtonElement).click();
    flushSync();
    expect(host!.querySelector('[data-testid="region-failed"]')).toBeNull();
    expect(host!.querySelector('[data-testid="region"]')!.textContent).toBe('drawn');
  });
});
