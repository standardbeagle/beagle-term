// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL surface; force Svelte's client build (see SortableList.mounted.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const act = vi.fn(async (..._args: unknown[]) => null as string | null);
vi.mock('$lib/stores/surfaces.svelte', async () => {
  const actual = await vi.importActual<typeof import('$lib/stores/surfaces.svelte')>('$lib/stores/surfaces.svelte');
  return { ...actual, surfaces: { act: (...args: unknown[]) => act(...args) } };
});
vi.mock('$lib/utils/markdown-renderer.svelte', () => ({
  markdownRenderer: { renderSurface: null, render: null, error: null, ensure: () => Promise.resolve() }
}));

import { flushSync, mount, unmount, tick } from 'svelte';
import InterviewSurface from './InterviewSurface.svelte';
import { interviewState } from './interview-state.svelte';
import type { Surface } from '$lib/stores/surfaces.svelte';

let mounted: ReturnType<typeof mount> | null = null;
let host: HTMLElement | null = null;

function surfaceWith(data: Record<string, unknown>): Surface {
  return {
    id: 'iv-1', ownerProcessId: 'p1', kind: 'frame', placement: 'inline', actions: [], state: 'fresh', seq: 1,
    sessionManagerId: 'sm', data: { app: 'beagle-interview/1', html: '<p>page</p>', title: 'Plan', ...data }
  };
}

async function render(data: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(InterviewSurface, { target: host, props: { surface: surfaceWith(data) } });
  await tick();
  flushSync();
}

const $ = <T extends Element = HTMLElement>(sel: string) => host!.querySelector<T>(sel);
const $$ = (sel: string) => [...host!.querySelectorAll<HTMLElement>(sel)];
const button = (text: string) => $$('button').find((b) => b.textContent?.trim() === text) as HTMLButtonElement | undefined;
async function click(el: Element | null | undefined) {
  if (!el) throw new Error('nothing to click');
  el.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true }));
  (el as HTMLElement).click();
  await tick();
  flushSync();
}
const lastValues = () => act.mock.calls.at(-1)![2] as Record<string, any>;
const lastAction = () => act.mock.calls.at(-1)![1] as string;

beforeEach(() => {
  act.mockClear();
  interviewState.reset();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

const round1 = {
  round: 1,
  status: 'asking',
  questions: [
    { id: 'db', title: 'Which database?', kind: 'choice', options: [{ id: 'pg', label: 'Postgres' }, { id: 'lite', label: 'SQLite' }], recommended: 'pg', confidence: 'high' },
    { id: 'name', title: 'What is it called?', kind: 'text' }
  ]
};

describe('InterviewSurface', () => {
  it('draws the questions in the window, not the page', async () => {
    await render(round1);
    expect($('iframe')).toBeNull();
    expect($$('section.q').map((s) => s.dataset.question)).toEqual(['db', 'name']);
    expect($('[data-testid="interview-count"]')!.textContent).toBe('0 of 2 answered');
    expect(button('Send answers')!.disabled).toBe(true);
  });

  it('answers with the page\'s action and shape, with the round, a press id and seconds', async () => {
    await render(round1);
    await click($('button[data-option="lite"]'));
    const name = $<HTMLTextAreaElement>('section[data-question="name"] textarea')!;
    name.value = 'Beagle';
    name.dispatchEvent(new Event('input', { bubbles: true }));
    await tick();
    flushSync();
    expect(button('Send answers')!.disabled).toBe(false);
    await click(button('Send answers'));
    expect(act).toHaveBeenCalledTimes(1);
    expect(lastAction()).toBe('answer');
    const v = lastValues();
    expect(v.round).toBe(1);
    expect(v.sid).toMatch(/^[0-9a-f]{16}$/);
    expect(v.answers).toEqual({ db: { choice: 'lite', seconds: expect.any(Number) }, name: { text: 'Beagle', seconds: expect.any(Number) } });
    // Sent: locked and waiting until the agent posts the next round.
    expect($('.banner')!.textContent).toContain('Waiting for the agent');
    expect(button('Send answers')!.disabled).toBe(true);
  });

  it('"Send what I\'ve answered" sends the rest back as skipped', async () => {
    await render(round1);
    expect(button("Send what I've answered")).toBeUndefined(); // nothing answered yet
    await click($('button[data-option="pg"]'));
    await click(button("Send what I've answered"));
    expect(lastAction()).toBe('answer');
    expect(lastValues().answers).toEqual({
      db: { choice: 'pg', seconds: expect.any(Number) },
      name: { skipped: true, seconds: expect.any(Number) }
    });
  });

  it('accepts every recommendation, and the 1-9 keys pick', async () => {
    await render(round1);
    await click(button('Accept all recommendations'));
    expect($('button[data-option="pg"]')!.getAttribute('aria-pressed')).toBe('true');
    $('section[data-question="db"]')!.dispatchEvent(new KeyboardEvent('keydown', { key: '2', bubbles: true }));
    await tick();
    flushSync();
    expect($('button[data-option="lite"]')!.getAttribute('aria-pressed')).toBe('true');
  });

  it('End interview sends what was typed so far', async () => {
    await render(round1);
    await click($('button[data-option="pg"]'));
    await click(button('End interview'));
    expect(lastAction()).toBe('end');
    expect(lastValues().answers.db.choice).toBe('pg');
  });

  it('keeps a half-answered round across a remount (a desktop switch)', async () => {
    await render(round1);
    await click($('button[data-option="lite"]'));
    unmount(mounted!);
    host!.remove();
    await render(round1);
    expect($('button[data-option="lite"]')!.getAttribute('aria-pressed')).toBe('true');
  });

  it('shows a refusal and stays answerable', async () => {
    act.mockResolvedValueOnce('The surface is gone');
    await render(round1);
    await click($('button[data-option="pg"]'));
    await click(button('End interview'));
    expect($('[role="alert"]')!.textContent).toBe('The surface is gone');
    expect(button('End interview')!.disabled).toBe(false);
  });

  it('rank: the shared sortable list, with Add', async () => {
    await render({ round: 1, status: 'asking', questions: [{ id: 'r', title: 'Order', kind: 'rank', options: [{ id: 'a', label: 'A' }, { id: 'b', label: 'B' }] }] });
    expect($$('[data-rank-id]').map((e) => e.dataset.rankId)).toEqual(['a', 'b']);
    expect($$('[data-testid="drag-handle"]')).toHaveLength(2);
    const box = $<HTMLInputElement>('input[aria-label="Add an item to rank"]')!;
    box.value = 'C';
    box.dispatchEvent(new Event('input', { bubbles: true }));
    box.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    await tick();
    flushSync();
    expect($$('[data-rank-id]').map((e) => e.dataset.rankId)).toEqual(['a', 'b', 'added-1']);
    await click(button('Send answers'));
    expect(lastValues().answers.r).toMatchObject({ order: ['a', 'b', 'added-1'], added: [{ id: 'added-1', label: 'C' }] });
  });

  it('pickorder: choose some, then only the chosen are ranked', async () => {
    await render({ round: 1, status: 'asking', questions: [{
      id: 'p', title: 'Top two', kind: 'pickorder', min: 2, max: 2,
      options: [{ id: 'a', label: 'A' }, { id: 'b', label: 'B' }, { id: 'c', label: 'C' }]
    }] });
    await click($('button[data-option="c"]'));
    await click($('button[data-option="a"]'));
    expect($$('[data-rank-id]').map((e) => e.dataset.rankId)).toEqual(['c', 'a']);
    expect($<HTMLButtonElement>('button[data-option="b"]')!.disabled).toBe(true); // at max
    await click(button('Send answers'));
    expect(lastValues().answers.p).toMatchObject({ order: ['c', 'a'] });
  });

  it('buckets: tap an item, then "Move here"; Alt+arrow moves it a column', async () => {
    await render({ round: 1, status: 'asking', questions: [{
      id: 'k', title: 'Scope', kind: 'buckets',
      buckets: [{ id: 'must', label: 'Must' }, { id: 'wont', label: "Won't" }],
      options: [{ id: 'a', label: 'A' }, { id: 'b', label: 'B' }]
    }] });
    const col = (id: string) => $(`[data-bucket="${id}"]`)!;
    expect([...col('').querySelectorAll<HTMLElement>('[data-item]')].map((e) => e.dataset.item)).toEqual(['a', 'b']);
    // Keyboard: Enter picks it up, then "Move here" on Must.
    $('[data-item="a"]')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    await tick();
    flushSync();
    await click(col('must').querySelector('button'));
    expect(col('must').querySelector('[data-item="a"]')).not.toBeNull();
    for (let i = 0; i < 2; i++) {
      $('[data-item="b"]')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', altKey: true, bubbles: true }));
      await tick();
      flushSync();
    }
    expect(col('wont').querySelector('[data-item="b"]')).not.toBeNull();
    await click(button('Send answers'));
    expect(lastValues().answers.k).toMatchObject({ buckets: { must: ['a'], wont: ['b'] } });
  });

  it('summary: Looks right confirms with the edited lines and the note', async () => {
    await render({ round: 3, status: 'summary', summary: { markdown: '', items: [{ id: 's1', text: 'Use Postgres' }, { id: 's2', text: 'Ship Friday' }] } });
    const lines = $$('textarea[aria-label="Summary line"]') as HTMLTextAreaElement[];
    lines[1].value = 'Ship Monday';
    lines[1].dispatchEvent(new Event('input', { bubbles: true }));
    await tick();
    flushSync();
    await click(button('Looks right'));
    expect(lastAction()).toBe('confirm');
    expect(lastValues()).toMatchObject({ round: 3, edits: [{ id: 's2', from: 'Ship Friday', to: 'Ship Monday' }] });
  });

  it('revisit names the question, and done shows the message and the log', async () => {
    await render({ ...round1, history: [{ id: 'old', title: 'Language', answer: 'Go' }] });
    await click(button('revisit'));
    expect(lastAction()).toBe('revisit');
    expect(lastValues().question).toBe('old');
    unmount(mounted!);
    host!.remove();
    await render({ round: 4, status: 'done', doneText: 'All set', history: [{ id: 'old', title: 'Language', answer: 'Go' }] });
    expect($('.banner')!.textContent).toContain('All set');
    expect($('details.log')!.textContent).toContain('Language');
    expect(button('Send answers')).toBeUndefined();
  });
});
