// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const mockTryRequest = vi.fn((..._a: unknown[]) => Promise.resolve({ ok: true, value: {} }));
vi.mock('$lib/stores/rpc', () => ({ tryRequest: (...a: unknown[]) => mockTryRequest(...a) }));

import { mount, unmount, tick } from 'svelte';
import ActivityBadges from './ActivityBadges.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

beforeEach(() => mockTryRequest.mockClear());
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

async function render(props: Record<string, unknown>): Promise<HTMLElement> {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ActivityBadges, { target: host, props } as never) as Record<string, unknown>;
  await tick();
  return host;
}

const badges = [
  { key: 'proxy', value: ':3000', action: 'open-proxy', processId: 'dp-1', sessionManagerId: 'sm-1' },
  { key: 'errors', value: '2', processId: 'dp-1', sessionManagerId: 'sm-1' }
];

describe('ActivityBadges', () => {
  it('renders key=value with the full text on hover, and only a badge with an action as a button', async () => {
    const el = await render({ badges });
    const chips = [...el.querySelectorAll<HTMLElement>('[data-testid="activity-badge"]')];
    expect(chips.map((c) => c.textContent)).toEqual(['proxy=:3000', 'errors=2']);
    expect(chips[0].tagName).toBe('BUTTON');
    expect(chips[0].title).toBe('proxy=:3000 — click: open-proxy');
    expect(chips[1].tagName).toBe('SPAN');
    expect(chips[1].title).toBe('errors=2');
  });

  it('a click asks the daemon holding the terminal to tell its program; a badge without an action asks nothing', async () => {
    const el = await render({ badges });
    el.querySelector<HTMLElement>('[data-key="proxy"]')!.click();
    expect(mockTryRequest).toHaveBeenCalledWith('process:press-badge', { processId: 'dp-1', key: 'proxy', sessionManagerId: 'sm-1' });
    el.querySelector<HTMLElement>('[data-key="errors"]')!.click();
    expect(mockTryRequest).toHaveBeenCalledTimes(1);
  });

  it('inert: no focusable chips, hidden from assistive tech, pressed on mousedown', async () => {
    const el = await render({ badges, inert: true });
    expect(el.querySelector('button')).toBeNull();
    expect(el.querySelector('[data-testid="activity-badges"]')!.getAttribute('aria-hidden')).toBe('true');
    el.querySelector<HTMLElement>('[data-key="proxy"]')!.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    expect(mockTryRequest).toHaveBeenCalledWith('process:press-badge', { processId: 'dp-1', key: 'proxy', sessionManagerId: 'sm-1' });
  });

  it('renders nothing without badges', async () => {
    const el = await render({ badges: [] });
    expect(el.querySelector('[data-testid="activity-badges"]')).toBeNull();
  });
});
