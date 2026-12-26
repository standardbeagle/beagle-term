// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL bar; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({
  alerts: [] as Array<Record<string, unknown>>,
  choose: vi.fn(),
  keepTrying: vi.fn()
}));

vi.mock('$lib/stores/shutdown-alerts.svelte', () => ({
  shutdownAlerts: {
    get alerts() { return h.alerts; },
    choose: (...a: unknown[]) => h.choose(...a),
    keepTrying: (...a: unknown[]) => h.keepTrying(...a)
  }
}));
vi.mock('$lib/utils/host-name', () => ({ hostLabelOf: (k: string) => k }));

import { mount, unmount, flushSync } from 'svelte';
import ShutdownAlertBar from './ShutdownAlertBar.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function alert(over: Record<string, unknown> = {}) {
  return {
    hostKey: 'devbox', sessionId: 'sm-1', id: 'sd-1', action: 'replace', reason: 'newer build', requestedBy: 'window',
    state: 'pending', whenIdle: false, deadlineAt: Date.now() + 24_000, working: 1, busy: null, error: null,
    terminals: [
      { processId: 'p1', paneId: null, name: 'claude', state: 'working' },
      { processId: 'p2', paneId: null, name: 'bash', state: 'idle' }
    ],
    ...over
  };
}

function render() {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ShutdownAlertBar, { target: host, props: {} });
  flushSync();
  return host;
}

afterEach(() => {
  if (mounted) unmount(mounted);
  host?.remove();
  mounted = null;
  host = null;
  h.alerts = [];
  h.choose.mockClear();
  h.keepTrying.mockClear();
});

describe('ShutdownAlertBar', () => {
  it('renders nothing when no host has a shutdown pending', () => {
    expect(render().querySelector('[data-testid="shutdown-alert"]')).toBeNull();
  });

  it('shows one alert per host with the countdown and which terminals are still working', () => {
    h.alerts = [alert()];
    const el = render();
    expect(el.querySelectorAll('[data-testid="shutdown-alert"]')).toHaveLength(1);
    expect(el.querySelector('[data-testid="shutdown-summary"]')!.textContent).toMatch(/devbox will be replaced in 0:2\d - 1 still working/);
    const rows = [...el.querySelectorAll('[data-testid="shutdown-terminal"]')];
    expect(rows.map((r) => r.getAttribute('data-state'))).toEqual(['working', 'idle']);
  });

  it('asks about the shells whose text is not saved: names them, and offers to go on, to keep trying or to keep the server', () => {
    const unsaved = [{ processId: 'p2', paneId: null, name: 'bash', cwd: '~/work', state: 'idle' }];
    h.alerts = [alert({ unsaved, waitsFor: [] })];
    const el = render();
    const press = (id: string) => el.querySelector<HTMLButtonElement>(`[data-testid="${id}"]`)!.click();
    expect([...el.querySelectorAll('[data-testid="shutdown-terminal"] .name')].map((n) => n.textContent)).toEqual(['bash in ~/work']);
    expect(el.querySelector('details')!.open).toBe(true);
    expect(el.querySelector('[data-testid="shutdown-now"]')).toBeNull();
    expect(el.querySelector('[data-testid="shutdown-idle"]')).toBeNull();
    press('shutdown-go-on');
    press('shutdown-cancel');
    expect(h.choose.mock.calls).toEqual([['devbox', 'goOn'], ['devbox', 'cancel']]);
    press('shutdown-keep-trying');
    expect(h.keepTrying).toHaveBeenCalledWith('devbox');
  });

  it('asks again when a shell the user did not choose to wait for is not saved either', () => {
    const shell = (id: string) => ({ processId: id, paneId: null, name: id, cwd: null, state: 'idle' });
    h.alerts = [
      alert({ hostKey: 'waits', unsaved: [shell('a')], waitsFor: ['a'] }),
      alert({ hostKey: 'asks', unsaved: [shell('a'), shell('b')], waitsFor: ['a'] })
    ];
    const el = render();
    const has = (host: string) => el.querySelector(`[data-host="${host}"] [data-testid="shutdown-keep-trying"]`) !== null;
    expect([has('waits'), has('asks')]).toEqual([false, true]);
  });

  it('offers Replace now (saying what it stops), Replace when idle and Keep older server, each sent for that host', () => {
    h.alerts = [alert()];
    const el = render();
    const now = el.querySelector<HTMLButtonElement>('[data-testid="shutdown-now"]')!;
    const idle = el.querySelector<HTMLButtonElement>('[data-testid="shutdown-idle"]')!;
    const cancel = el.querySelector<HTMLButtonElement>('[data-testid="shutdown-cancel"]')!;
    expect(now.textContent).toBe('Replace now — stops 2 terminals');
    expect(idle.textContent).toBe('Drain, then replace');
    expect(cancel.textContent).toBe('Keep older server');
    now.click();
    idle.click();
    cancel.click();
    expect(h.choose.mock.calls).toEqual([['devbox', 'now'], ['devbox', 'idle'], ['devbox', 'cancel']]);
  });

  it('words a stop as Stop, and disables when-idle once it is chosen', () => {
    h.alerts = [alert({ action: 'stop', untilIdle: true })];
    const el = render();
    expect(el.querySelector('[data-testid="shutdown-now"]')!.textContent).toBe('Stop now — stops 2 terminals');
    expect(el.querySelector<HTMLButtonElement>('[data-testid="shutdown-idle"]')!.disabled).toBe(true);
  });

  it('shows no choices once the daemon is proceeding, and a refusal in words', () => {
    h.alerts = [alert({ state: 'proceeding', error: 'too late' })];
    const el = render();
    expect(el.querySelector('[data-testid="shutdown-now"]')).toBeNull();
    expect(el.querySelector('[data-testid="shutdown-error"]')!.textContent).toBe('too late');
    expect(el.querySelector('[data-testid="shutdown-summary"]')!.textContent).toContain('now');
  });

  it('shows an until-idle replace with no countdown, naming where each terminal runs', () => {
    h.alerts = [alert({
      untilIdle: true, needsInput: 1,
      terminals: [
        { processId: 'p1', paneId: null, name: 'claude', state: 'working', cwd: '~/work/core/agnt' },
        { processId: 'p2', paneId: null, name: 'codex', state: 'needs-input', cwd: null }
      ]
    })];
    const el = render();
    const summary = el.querySelector('[data-testid="shutdown-summary"]')!.textContent!;
    expect(summary).toBe('Drain: the session server on devbox will be replaced when its terminals are idle - waiting on 1 working, 1 waiting for you. New terminals wait; running ones continue');
    expect(summary).not.toMatch(/\d:\d\d/);
    expect(el.querySelector('[data-testid="shutdown-terminal"]')!.textContent).toContain('claude in ~/work/core/agnt');
    expect(el.querySelector<HTMLButtonElement>('[data-testid="shutdown-idle"]')!.disabled).toBe(true);
  });

  it('is one alert per host, not one per terminal', () => {
    h.alerts = [alert(), alert({ hostKey: 'other', id: 'sd-9' })];
    expect(render().querySelectorAll('[data-testid="shutdown-alert"]')).toHaveLength(2);
  });

  it('an until-idle replace with nothing left to wait for shows progress, not the choices', () => {
    h.alerts = [alert({ untilIdle: true, working: 0, needsInput: 0, reason: 'replaced by a newer build', terminals: [] })];
    const el = render();
    const bar = el.querySelector('[data-testid="shutdown-alert"]')!;
    expect(bar.getAttribute('data-phase')).toBe('going');
    expect(el.querySelector('[data-testid="shutdown-summary"]')!.textContent).toBe('Replacing the session server on devbox now - every terminal is idle');
    expect(el.querySelector('[data-testid="shutdown-now"]')).toBeNull();
    expect(el.querySelector('[data-testid="shutdown-idle"]')).toBeNull();
    expect(el.querySelector('[data-testid="shutdown-cancel"]')).toBeNull();
    // "replaced by a newer build" beside "Replacing … now" said the same thing twice, and read as already done.
    expect(el.querySelector('.reason')).toBeNull();
  });

  it('a draining replace offers its three choices', () => {
    h.alerts = [alert({ untilIdle: true, working: 2, needsInput: 0 })];
    const el = render();
    expect(el.querySelector('[data-testid="shutdown-alert"]')!.getAttribute('data-phase')).toBe('choose');
    expect(el.querySelector('[data-testid="shutdown-now"]')).not.toBeNull();
    expect(el.querySelector('[data-testid="shutdown-cancel"]')!.textContent).toBe('Keep older server');
  });
});
