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
import GitHistoryWidget from './GitHistoryWidget.svelte';
import { HANG_MS } from '../../../test-setup/test-timeouts';

if (typeof globalThis.ResizeObserver === 'undefined') {
  globalThis.ResizeObserver = class { observe() {} unobserve() {} disconnect() {} } as unknown as typeof ResizeObserver;
}

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

/** Bounded poll: a render that never comes fails the test with what it was waiting for. */
async function waitFor(cond: () => boolean, what: string, ms = HANG_MS) {
  const end = Date.now() + ms;
  while (!cond()) {
    if (Date.now() > end) throw new Error(`timed out waiting for ${what}`);
    await tick();
    await new Promise((r) => setTimeout(r, 5));
  }
}

function render(props: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(GitHistoryWidget as never, { target: host, props }) as Record<string, unknown>;
  return host;
}

const reply = (onto: string, outcome = 'replayed') => ({
  branch: 'feature', onto, newOnBase: 1, commitCount: 1, files: [], fileCount: 0,
  rows: [{ hash: 'a1'.repeat(20), subject: 'Add filter', author: 'A', outcome, conflictFiles: outcome === 'conflict' ? ['x.ts'] : [], branches: [], onRemote: false }],
});
const text = () => host!.textContent!.replace(/\s+/g, ' ');

function typeBase(name: string) {
  const input = host!.querySelector('input')!;
  input.value = name;
  input.dispatchEvent(new Event('input', { bubbles: true }));
}
async function submit(name: string) {
  typeBase(name);
  await tick();
  host!.querySelector('form')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }));
}

describe('GitHistoryWidget', () => {
  it('shows both columns, and no Apply for a host that keeps no draft', async () => {
    render({ data: reply('main', 'conflict'), client: { call: vi.fn() } });
    await waitFor(() => text().includes('After the rebase'), 'the columns');
    expect(text()).toContain('Conflict in x.ts');
    [...host!.querySelectorAll('button')].find((b) => b.textContent === 'Compare with your branch now')!.click();
    await tick();
    expect(text()).toContain('Your branch now');
    expect(text()).toContain('Preview only: nothing has been changed.');
    expect(text()).not.toContain('Apply');
  });

  it('keeps only the reply for the base asked for last', async () => {
    const pending: Record<string, (v: unknown) => void> = {};
    const call = vi.fn((_m: string, p: { onto: string }) => new Promise((r) => { pending[p.onto] = r; }));
    const onData = vi.fn();
    render({ data: reply('main'), client: { call }, onData });
    await submit('one');
    await submit('two');
    await waitFor(() => !!pending.two, 'the second request');
    pending.two({ ok: true, value: reply('two') });
    pending.one({ ok: true, value: reply('one') });
    await waitFor(() => onData.mock.calls.length > 0, 'the reply');
    await tick();
    expect(onData.mock.calls.map(([d]) => [d.onto, d.requestedOnto])).toEqual([['two', 'two']]);
  });

  it('says why a preview failed and keeps the last result', async () => {
    const call = vi.fn(async () => ({ ok: false, error: { code: 'x', message: 'Git command failed' } }));
    render({ data: reply('main'), client: { call }, onData: vi.fn() });
    await submit('other');
    await waitFor(() => !!host!.querySelector('[role=alert]'), 'the error');
    expect(text()).toContain('Git command failed');
    expect(text()).toContain('Add filter');
  });

  it('asks nothing while frozen', async () => {
    render({ data: reply('main'), client: { call: vi.fn() }, connected: false });
    await tick();
    expect(host!.querySelector('input')!.disabled).toBe(true);
  });
});
