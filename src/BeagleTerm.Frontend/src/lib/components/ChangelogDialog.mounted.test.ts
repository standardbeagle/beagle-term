// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, flushSync } from 'svelte';
import ChangelogDialog from './ChangelogDialog.svelte';
import type { Changelog } from '$lib/utils/changelog';

const sha = (n: number) => String(n).repeat(40);
const LOG: Changelog = {
  head: sha(1),
  entries: [
    { c: sha(1), d: '2026-12-30T12:00:00Z', t: 'feat(menu): open `bctl` from the menu', pr: 41 },
    { c: sha(2), d: '2026-12-29T12:00:00Z', t: null },
    { c: sha(3), d: '2026-12-28T12:00:00Z', t: 'fix: the first line gets a terminal', pr: 40 },
    { c: sha(4), d: '2026-12-27T12:00:00Z', t: 'chore(deps): bump' }
  ]
};

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

async function render(load?: () => Promise<Changelog | null>) {
  const onClose = vi.fn();
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ChangelogDialog, { target: host, props: { onClose, load } }) as Record<string, unknown>;
  flushSync();
  const part = (id: string) => host!.querySelector(`[data-testid="changelog-${id}"]`) as HTMLElement | null;
  return { onClose, part };
}

afterEach(() => {
  if (mounted) void unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  vi.unstubAllGlobals();
});

describe('ChangelogDialog', () => {
  it('groups the changes as New, Fixes and a folded Other, with PR numbers and dates', async () => {
    const { part } = await render(async () => LOG);
    await vi.waitFor(() => expect(part('feat')).not.toBeNull());
    expect(part('feat')!.querySelector('h3')!.textContent).toBe('New');
    expect(part('feat')!.querySelectorAll('li')).toHaveLength(1);
    expect(part('feat')!.querySelector('code')!.textContent).toBe('bctl');
    expect(part('feat')!.textContent).toMatch(/#41 · .*2026/);
    expect(part('fix')!.querySelector('h3')!.textContent).toBe('Fixes');
    expect(part('fix')!.textContent).toContain('the first line gets a terminal');
    const other = part('other') as HTMLDetailsElement;
    expect(other.open).toBe(false);
    expect(other.querySelectorAll('li')).toHaveLength(1);
    expect(other.textContent).not.toContain('#');
  });

  it('says so when the build carries no list', async () => {
    const { part } = await render(async () => ({ head: null, entries: [] }));
    await vi.waitFor(() => expect(part('empty')).not.toBeNull());
    expect(part('failed')).toBeNull();
  });

  it('says so when the list cannot be loaded, or is not one', async () => {
    const { part } = await render(() => Promise.reject(new Error('offline')));
    await vi.waitFor(() => expect(part('failed')).not.toBeNull());
    void unmount(mounted!);
    host!.remove();

    vi.stubGlobal('fetch', async () => new Response('<!doctype html>'));
    const page = await render();
    await vi.waitFor(() => expect(page.part('failed')).not.toBeNull());
  });

  it("reads the list from the packaged window's scheme, which may give no HTTP status or content type", async () => {
    vi.stubGlobal('fetch', async () => ({ ok: false, status: 0, headers: new Headers(), text: async () => JSON.stringify(LOG) }));
    const { part } = await render();
    await vi.waitFor(() => expect(part('feat')).not.toBeNull());
  });

  it('takes the keyboard, and closes on Escape and on Close', async () => {
    const { onClose, part } = await render(async () => LOG);
    expect(host!.contains(document.activeElement)).toBe(true);
    const escape = new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true });
    document.activeElement!.dispatchEvent(escape);
    expect(escape.defaultPrevented).toBe(true);
    expect(onClose).toHaveBeenCalledTimes(1);
    part('close')!.click();
    expect(onClose).toHaveBeenCalledTimes(2);
  });
});
