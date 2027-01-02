// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({ handlers: new Map<string, (p: unknown) => void>(), send: vi.fn((..._a: unknown[]): string => 'sent') }));
vi.mock('$lib/stores/messages', () => ({
  on: (t: string, fn: (p: unknown) => void) => { h.handlers.set(t, fn); return () => h.handlers.delete(t); },
  send: (...a: unknown[]) => h.send(...a),
  onConnectionChange: () => () => {}
}));

import { flushSync, mount, unmount } from 'svelte';
import UpdateWarning from './UpdateWarning.svelte';
import { time } from '$lib/utils/formats.svelte';

const START = Date.parse('2027-01-01T12:00:00Z');
const LIMIT = START + 3_600_000;
let host: HTMLElement;
let mounted: Record<string, unknown>;

function push(seconds: number, more: Record<string, unknown> = {}) {
  h.handlers.get('update:notice')!({
    id: 'n1', goesAt: new Date(Date.now() + seconds * 1000).toISOString(), limitAt: new Date(LIMIT).toISOString(), choice: null, ...more
  });
  flushSync();
}
const el = (id: string) => host.querySelector<HTMLButtonElement>(`[data-testid="${id}"]`);
const press = (id: string) => { el(id)!.click(); flushSync(); };
const pass = (seconds: number) => { vi.advanceTimersByTime(seconds * 1000); flushSync(); };

beforeEach(() => {
  vi.useFakeTimers();
  vi.setSystemTime(START);
  host = document.body.appendChild(document.createElement('div'));
  mounted = mount(UpdateWarning, { target: host, props: {} });
  flushSync();
});
afterEach(() => {
  h.handlers.get('update:notice')!({ id: null });
  unmount(mounted);
  host.remove();
  h.send.mockClear();
  vi.useRealTimers();
});

describe('UpdateWarning', () => {
  it('takes no room without a notice, and goes when the notice does', () => {
    expect(host.querySelector('*')).toBeNull();
    push(60);
    expect(el('update-warning')).not.toBeNull();
    h.handlers.get('update:notice')!({ id: null });
    flushSync();
    expect(host.querySelector('*')).toBeNull();
  });

  it('counts down, and names the limit in the viewer’s time', () => {
    push(60);
    expect(el('update-countdown')!.textContent).toBe('In 1:00.');
    pass(18);
    expect(el('update-countdown')!.textContent).toBe('In 0:42.');
    expect(el('update-limit')!.textContent).toContain('1 hour');
    expect(el('update-limit')!.textContent).toContain(time(LIMIT));
  });

  it('keeps the countdown out of the alert, which would be read out every second', () => {
    push(60);
    expect(host.querySelector('[role="alert"]')!.contains(el('update-countdown'))).toBe(false);
  });

  it.each([['update-now', 'now'], ['update-delay', 'delay'], ['update-wait', 'wait']])('%s sends its choice once', (button, choice) => {
    push(60);
    press(button);
    expect(h.send.mock.calls).toEqual([['update:notice:answer', { id: 'n1', choice }]]);
    for (const id of ['update-now', 'update-delay', 'update-wait']) expect(el(id)!.disabled).toBe(true);
  });

  it('offers another delay, and the change from waiting to a delay', () => {
    push(900, { choice: 'delay' });
    expect(el('update-countdown')!.textContent).toBe('In 15:00.');
    expect(el('update-delay')!.disabled).toBe(false);
    push(3600, { choice: 'wait' });
    expect(el('update-countdown')!.textContent).toBe('At the latest in 60:00.');
    expect(el('update-wait')!.getAttribute('aria-pressed')).toBe('true');
    expect([el('update-now')!.disabled, el('update-delay')!.disabled, el('update-wait')!.disabled]).toEqual([false, false, true]);
  });

  it('offers no delay past the limit', () => {
    pass(3000);
    push(600, { choice: 'delay' });
    expect(el('update-delay')!.disabled).toBe(true);
  });

  it('offers nothing once the time is over', () => {
    push(2);
    pass(3);
    expect(el('update-countdown')).toBeNull();
    expect(host.textContent).toContain('BeagleTerm is updating');
    expect(el('update-now')!.disabled).toBe(true);
  });

  it('says that a choice was not saved, and takes another', () => {
    push(60);
    press('update-delay');
    push(60, { notSaved: true });
    expect(el('update-not-saved')).not.toBeNull();
    expect(el('update-delay')!.disabled).toBe(false);
  });
});
