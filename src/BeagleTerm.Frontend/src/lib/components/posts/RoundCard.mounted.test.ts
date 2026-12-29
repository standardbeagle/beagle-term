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
import { resetPostDrafts } from '$lib/stores/post-drafts';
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
  resetPostDrafts();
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

describe('RoundCard', () => {
  it('says why a question is asked, where the round does', () => {
    expect(host.querySelector('[data-testid="post-round-why"]')).toBeNull();
    const p = post();
    (p.round as unknown as { questions: { why?: string }[] }).questions[0].why = 'The branch is ready';
    update(p);
    expect(host.querySelector('[data-testid="post-round-why"]')?.textContent).toBe('The branch is ready');
  });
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

  it('opened again after Esc, it has what was filled in, and Send waits again', async () => {
    const chosen = () => host.querySelector('[data-option="ship"]')!.getAttribute('aria-pressed') ?? host.querySelector('[data-option="ship"]')!.className;
    const before = chosen();
    pick();
    const picked = chosen();
    expect(picked).not.toBe(before);
    await unmount(card);
    card = mount(RoundCard, { target: host, props: { get post() { return current.get('post')!; } } });
    flushSync();
    expect(chosen()).toBe(picked);
    expect(send().disabled).toBe(true);
    pass(ARMING_MS + 50);
    expect(send().disabled).toBe(false);
  });

  it('a choice the program took away does not come back with the option', async () => {
    const without = () => {
      const p = post();
      const round = p.round as unknown as { questions: { options: unknown[] }[] };
      round.questions[0].options = [options[1], { id: 'later', label: 'Later' }];
      return p;
    };
    pick();
    update(without());
    await unmount(card);
    current.set('post', post());
    card = mount(RoundCard, { target: host, props: { get post() { return current.get('post')!; } } });
    flushSync();
    pass(ARMING_MS + 50);
    expect(send().disabled).toBe(true);
  });
});

describe("RoundCard's own words", () => {
  it('words neither take away the recommended option the user chose nor choose one', () => {
    const p = post();
    p.round = parseRound({
      protocol: 'question', id: 'q_1', state: 'open',
      questions: [{ id: 'a', kind: 'choice', prompt: 'Ship it now?', options, recommended: ['ship'], freeText: true, min: 1, max: 1, required: true }]
    }) as never;
    update(p);
    const words = () => host.querySelector<HTMLTextAreaElement>('[data-testid="post-round-text"]')!;
    const write = (t: string) => { words().value = t; words().dispatchEvent(new Event('input', { bubbles: true })); flushSync(); };
    const chosen = () => [...host.querySelectorAll('[data-option][aria-checked="true"]')].map((el) => el.getAttribute('data-option'));
    write('after lunch');
    expect(chosen()).toEqual([]);
    write('');
    expect(chosen()).toEqual([]);
    pick();
    write('after lunch');
    expect(chosen()).toEqual(['ship']);
  });
});

describe("RoundCard's own words beside options", () => {
  const ask = (kind: string, required: boolean) => {
    const p = post();
    p.round = parseRound({
      protocol: 'question', id: 'q_1', state: 'open',
      questions: [{ id: 'a', kind, prompt: 'Ship it now?', options, freeText: true, min: required ? 1 : 0, max: 1, required }]
    }) as never;
    update(p);
    return [...host.querySelectorAll('[data-testid="optional-mark"]')].map((m) => m.parentElement!.textContent!.replace(/\s+/g, ' ').trim());
  };

  it('a question that must be answered marks only its words as optional', () => {
    expect(ask('choice', true)).toEqual(['Something else, or anything to add Optional']);
    expect(ask('multi', true)).toEqual(['Anything to add Optional']);
  });

  it('a question that may be left empty says so once, at its title', () => {
    expect(ask('choice', false)).toEqual(['Ship it now? Optional']);
  });
});
