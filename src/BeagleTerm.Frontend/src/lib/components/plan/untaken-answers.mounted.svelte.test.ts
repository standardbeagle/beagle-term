// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL components; force Svelte's client build (see file-editor.test.ts).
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
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(), on: () => () => {}, getConnectionStatus: () => 'connected', onConnectionChange: () => () => {}, discardQueued: () => {}
}));
const opened = vi.hoisted(() => [] as string[]);
vi.mock('$lib/utils/post-open', () => ({ openPostInColumn: (p: { id: string }) => { opened.push(p.id); } }));

import axe from 'axe-core';
import { flushSync, mount, tick, unmount } from 'svelte';
import UntakenAnswers from './UntakenAnswers.svelte';
import { parsePost, posts } from '$lib/stores/posts.svelte';

const NOW = Date.UTC(2026, 11, 28, 12);
const raw = (id: string, extra: Record<string, unknown> = {}) => ({
  id, projectKey: 'folder:/w/app', title: `Question ${id}`, kind: 'action', from: { processId: 'p-1', name: 'neon' },
  question: { options: [{ id: 'yes', label: 'Yes' }], recommended: [], multiple: false, freeText: false },
  answer: { actionId: 'answer', choices: ['yes'], via: 'event', at: new Date(NOW - 5 * 60_000).toISOString() }, ...extra
});

let host: HTMLElement;
let page: Record<string, unknown> | null = null;
let held: ReturnType<typeof raw>[] = [];
const words = (e?: Element | null) => e?.textContent?.replace(/\s+/g, ' ').trim() ?? '';

async function show() {
  const list = held.map((r) => parsePost(r, 'local', 'sm-1')!);
  vi.spyOn(posts, 'forProject').mockImplementation((key) => list.filter((p) => p.windowKey === key));
  page = mount(UntakenAnswers, { target: host, props: { windowKey: list[0].windowKey, now: NOW } });
  flushSync();
  await tick();
}

beforeEach(() => { host = document.body.appendChild(document.createElement('div')); opened.length = 0; });
afterEach(async () => {
  if (page) await unmount(page);
  page = null;
  vi.restoreAllMocks();
  host.remove();
});

describe('the answers nobody has taken yet', () => {
  it('are listed with what was answered, and one opens its question', async () => {
    held = [raw('n-1', { untaken: true }), raw('n-2'), raw('n-3', { handed: { itemId: 'bl_1', title: 'The task' } })];
    await show();
    expect(words(host.querySelector('.sec'))).toBe('Answers nobody has taken yet1 answer');
    expect([...host.querySelectorAll('[data-testid="untaken-answer"] > span')].map(words)).toEqual(['Question n-1You answered Yes, 5 min ago. neon has not read it.']);
    host.querySelector('button')!.click();
    expect(opened).toEqual(['n-1']);
    expect((await axe.run(host, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false } } })).violations).toEqual([]);
  });

  it('take no room when each was taken', async () => {
    held = [raw('n-2')];
    await show();
    expect(host.querySelector('section')).toBeNull();
  });
});
