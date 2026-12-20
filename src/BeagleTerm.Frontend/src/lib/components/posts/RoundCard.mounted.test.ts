// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/**
 * A round's Send is disarmed for a moment when the round appears or changes, and only for that moment: an update of
 * the post that changes nothing in the round (its agent ended, say) neither ends the wait early nor makes it endless.
 */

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
  send: () => {},
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {},
  getConnectionStatus: () => 'connected'
}));

import { mount, unmount, flushSync } from 'svelte';
import { SvelteMap } from 'svelte/reactivity';
import RoundCard from './RoundCard.svelte';
import { ARMING_MS, parseRound } from '$lib/utils/post-round';
import type { Post } from '$lib/stores/posts.svelte';

const options = [{ id: 'ship', label: 'Ship it' }, { id: 'hold', label: 'Hold' }];
/** The post as the daemon sends it again: every object new, whatever changed. */
const post = (extra: Record<string, unknown> = {}, prompt = 'Ship it now?') => ({
  id: 'p1', title: 'Ship it now?', answerable: true, state: 'open',
  round: parseRound({
    protocol: 'question', id: 'q_1', state: 'open',
    questions: [{ id: 'a', kind: 'choice', prompt, options, min: 1, max: 1, required: true }]
  }),
  ...extra
}) as unknown as Post;

let host: HTMLElement;
let card: Record<string, unknown>;
const current = new SvelteMap<'post', Post>();
const send = () => host.querySelector<HTMLButtonElement>('[data-testid="post-round-send"]')!;
const pick = () => { host.querySelector<HTMLButtonElement>('[data-option="ship"]')!.click(); flushSync(); };
const update = (p: Post) => { current.set('post', p); flushSync(); };
const pass = (ms: number) => { vi.advanceTimersByTime(ms); flushSync(); };

beforeEach(() => {
  vi.useFakeTimers();
  current.set('post', post());
  host = document.body.appendChild(document.createElement('div'));
  card = mount(RoundCard, { target: host, props: { get post() { return current.get('post')!; } } });
  flushSync();
});
afterEach(async () => {
  await unmount(card);
  host.remove();
  vi.useRealTimers();
});

describe('RoundCard arming', () => {
  it('disarms Send for a moment, then takes the answer', () => {
    pick();
    expect(send().disabled).toBe(true);
    pass(ARMING_MS + 50);
    expect(send().disabled).toBe(false);
  });

  it('arms although the post was updated, and an option picked, while it waited', () => {
    pass(ARMING_MS / 2);
    update(post({ updatedAt: 'later' }));
    pick();
    expect(send().disabled).toBe(true);
    pass(ARMING_MS);
    expect(send().disabled).toBe(false);
  });

  it('waits again when the round itself changed', () => {
    pass(ARMING_MS + 50);
    pick();
    update(post({}, 'Ship it tomorrow?')); // the option picked is carried over
    expect(send().disabled).toBe(true);
    pass(ARMING_MS + 50);
    expect(send().disabled).toBe(false);
  });
});
