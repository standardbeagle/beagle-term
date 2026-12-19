// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, tick, flushSync } from 'svelte';
import ActivityAge from './ActivityAge.svelte';
import { humanClock } from '$lib/stores/human-clock.svelte';

/** The visible "last activity" age: formatted on the shared tick, amber past the daemon's threshold, absent without a time. */
let mounted: Record<string, unknown> | null = null;
beforeEach(() => { vi.useFakeTimers(); vi.setSystemTime(Date.parse('2026-12-19T10:00:00Z')); });
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
  vi.useRealTimers();
});

function render(props: Record<string, unknown>) {
  const host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ActivityAge, { target: host, props: props as never }) as Record<string, unknown>;
  return host;
}

describe('ActivityAge', () => {
  it('reads the age on the shared tick and turns amber past the threshold', async () => {
    const now = Date.now();
    const host = render({ why: { level: 'working', rank: 3, headline: 'Working', ageStyle: 'trailing', ageFrom: now - 5_000, quietAfterMs: 20_000 } });
    await tick();
    const age = () => host.querySelector('[data-testid="activity-age"]') as HTMLElement;
    expect(age().textContent).toBe('now');
    expect(age().hasAttribute('data-alarm')).toBe(false);
    expect(humanClock.holders).toBe(1);
    vi.advanceTimersByTime(20_000);
    flushSync();
    expect(age().textContent).toBe('20s');
    expect(age().hasAttribute('data-alarm')).toBe(true);
  });

  it('shows nothing without a time to measure from, and holds no clock', async () => {
    const host = render({ why: { level: 'needs-you', rank: 0, headline: 'Waiting on you' } });
    await tick();
    expect(host.querySelector('[data-testid="activity-age"]')).toBeNull();
    expect(humanClock.holders).toBe(0);
  });
});
