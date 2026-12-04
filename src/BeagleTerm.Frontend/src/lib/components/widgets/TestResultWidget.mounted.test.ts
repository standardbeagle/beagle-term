// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL widget; force Svelte's client build (see file-editor.test.ts).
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
import Widget from './TestResultWidget.svelte';
import { HANG_MS } from '../../../test-setup/test-timeouts';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

function render(data: Record<string, unknown>): HTMLElement {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(Widget as never, { target: host, props: { data } }) as Record<string, unknown>;
  return host;
}

function text(el: HTMLElement = host!): string {
  return (el.textContent ?? '').replace(/\s+/g, ' ').trim();
}

/** Bounded poll: textContent is empty right after mount, and a missed render must fail, not hang. */
async function until(pred: () => boolean, what: string, ms = HANG_MS): Promise<void> {
  const deadline = Date.now() + ms;
  while (!pred()) {
    if (Date.now() > deadline) throw new Error(`timed out waiting for ${what}; rendered: "${host ? text(host) : ''}"`);
    await tick();
    await new Promise((r) => setTimeout(r, 5));
  }
}

// Shape of TestResultPayload (NotificationTypes.cs) — the only producer of these field names.
describe('TestResultWidget', () => {
  it('a failing run: counts, proportional bar, file, failure class', async () => {
    const el = render({ passed: 6, failed: 3, skipped: 1, duration: '3.2s', file: 'tests/a.spec.ts' });
    await until(() => text(el).includes('Tests Failed'), 'the title');
    expect(text(el)).toContain('6 passed');
    expect(text(el)).toContain('3 failed');
    expect(text(el)).toContain('1 skipped');
    expect(text(el)).toContain('3.2s');
    expect(text(el)).toContain('tests/a.spec.ts');
    expect(el.querySelector('.test-result')?.classList.contains('failure')).toBe(true);
    expect((el.querySelector('.bar-segment.pass') as HTMLElement).style.width).toBe('60%');
    expect((el.querySelector('.bar-segment.fail') as HTMLElement).style.width).toBe('30%');
    expect((el.querySelector('.bar-segment.skip') as HTMLElement).style.width).toBe('10%');
  });

  it('a passing run draws no fail or skip segment', async () => {
    const el = render({ passed: 12, failed: 0 });
    await until(() => text(el).includes('Tests Passed'), 'the title');
    expect(el.querySelector('.bar-segment.fail')).toBeNull();
    expect(el.querySelector('.bar-segment.skip')).toBeNull();
    expect(text(el)).not.toContain('failed');
  });

  it('an empty payload renders as zero passed, without a bar or NaN', async () => {
    const el = render({});
    await until(() => text(el).includes('0 passed'), 'the count');
    expect(el.querySelector('.bar-segment')).toBeNull();
    expect(text(el)).not.toContain('NaN');
  });
});
