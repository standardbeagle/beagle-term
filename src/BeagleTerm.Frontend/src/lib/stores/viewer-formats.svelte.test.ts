// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { flushSync } from 'svelte';

// Client reactivity, or a changed preference (a SvelteMap) wakes no effect.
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

const sent: Array<{ type: string; payload: Record<string, unknown> }> = [];
const connection = new Set<(c: { status: string }) => void>();
vi.mock('./messages', () => ({
  on: () => () => {},
  send: (type: string, payload: Record<string, unknown>) => sent.push({ type, payload }),
  onConnectionChange: (h: (c: { status: string }) => void) => { connection.add(h); return () => connection.delete(h); },
  discardQueued: vi.fn(),
}));

const { createViewerFormatsStore, formatClock, formatLocale, formatTimeZone } = await import('./viewer-formats.svelte');
const { time, viewerFormats } = await import('$lib/utils/formats.svelte');

const reports = () => sent.filter((m) => m.type === 'formats:report').map((m) => m.payload);
const AT = Date.parse('2026-12-21T19:55:00Z');

describe('viewer formats', () => {
  let clock = 0;
  let store: ReturnType<typeof createViewerFormatsStore>;

  beforeEach(() => {
    clock = 1_000_000;
    store = createViewerFormatsStore(() => clock);
    store.start();
    sent.length = 0;
  });
  afterEach(() => {
    store.stop();
    for (const p of [formatLocale, formatTimeZone, formatClock]) p.reset();
    vi.restoreAllMocks();
  });

  it('a choice in Settings changes what the window shows and is told to the hosts at once', () => {
    formatTimeZone.set('Asia/Kolkata');
    formatLocale.set('en-GB');
    flushSync();
    expect(reports().at(-1)).toMatchObject({
      // Which of its two names a JavaScript engine gives the zone depends on its ICU; a host takes either.
      locale: 'en-GB', timeZone: expect.stringMatching(/^Asia\/(Kolkata|Calcutta)$/), hourCycle: 'h23', firstDay: 1,
    });
    expect(time(AT)).toBe('01:25');
    formatClock.set('h12');
    flushSync();
    expect(reports().at(-1)).toMatchObject({ hourCycle: 'h12' });
    expect(time(AT)).toMatch(/^1:25\s?am$/i);
  });

  it('a zone or locale nobody knows leaves the system\'s in place', () => {
    const before = viewerFormats();
    formatTimeZone.set('Mars/Olympus');
    formatLocale.set('not a locale');
    flushSync();
    expect(viewerFormats()).toEqual(before);
    expect(reports()).toEqual([]);
  });

  it('a window says it is in use when it gains focus, and while used at most every five minutes', () => {
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'a' }));
    expect(reports()).toHaveLength(1);
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'a' }));
    expect(reports()).toHaveLength(1);
    clock += 5 * 60_000;
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'a' }));
    expect(reports()).toHaveLength(2);
    window.dispatchEvent(new Event('focus'));
    expect(reports()).toHaveLength(3);
    expect(reports().every((r) => r.usedAgoMs === 0)).toBe(true);
  });

  it('a backend that came back is told when the window was last used, not that it is in use', () => {
    const back = () => { for (const h of connection) h({ status: 'connected' }); return reports().at(-1)!; };
    expect(back()).not.toHaveProperty('usedAgoMs');
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'a' }));
    clock += 60_000;
    expect(back()).toMatchObject({ usedAgoMs: 60_000 });
  });

  it('a choice that arrives while nobody uses the window is told all the same', () => {
    formatTimeZone.set('Asia/Kolkata');
    flushSync();
    expect(reports()).toHaveLength(1);
    expect(reports()[0]).toMatchObject({ timeZone: expect.stringMatching(/^Asia\/(Kolkata|Calcutta)$/) });
    expect(reports()[0]).not.toHaveProperty('usedAgoMs');
  });
});
