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
vi.mock('$lib/utils/markdown-renderer.svelte', () => ({
  markdownRenderer: { renderSurface: null, render: null, error: null, ensure: () => Promise.resolve() }
}));

// happy-dom has no canvas: the PNG is a stand-in, and painting does nothing.
vi.mock('./sketch-render', () => ({
  renderSketchPng: async () => ({ blob: new Blob([new Uint8Array([0x89, 0x50, 0x4e, 0x47])], { type: 'image/png' }), width: 800, height: 500 }),
  paint: () => {}
}));

import { flushSync, mount, unmount, tick, type Snippet } from 'svelte';
import InterviewSurface from './InterviewSurface.svelte';
import PanelActs from '$lib/components/posts/PanelActs.svelte';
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

async function render(data: Record<string, unknown>, bare = false) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(InterviewSurface, { target: host, props: { surface: surfaceWith(data), act, bare } });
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
/** A click on anything, SVG included (an SVG element has no .click()). */
async function press(el: Element | null | undefined, init: MouseEventInit = {}) {
  if (!el) throw new Error('nothing to press');
  el.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true }));
  el.dispatchEvent(new MouseEvent('click', { bubbles: true, ...init }));
  await tick();
  flushSync();
}
async function type(el: Element | null, value: string) {
  if (!el) throw new Error('nothing to type in');
  (el as HTMLInputElement).value = value;
  el.dispatchEvent(new Event('input', { bubbles: true }));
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
  it('says its title once: not again inside a container whose header already says it', async () => {
    await render({ ...round1, title: 'Billing service: open decisions' });
    expect($('[data-testid="interview"] header h3')?.textContent).toBe('Billing service: open decisions');
    unmount(mounted!);
    host!.remove();

    await render({ ...round1, title: 'Billing service: open decisions' }, true);
    expect($('[data-testid="interview"] header h3')).toBeNull();
    expect($('[data-testid="interview"] header .round')?.textContent).toBe('Round 1');
  });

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

  describe('an optional question', () => {
    const optional = (extra: Record<string, unknown>[]) => ({ ...round1, questions: [round1.questions[0], ...extra] });
    const marks = (sel: string) => $(sel)!.querySelectorAll('[data-testid="optional-mark"]').length;

    it('says Optional, is not counted, and the main button sends the round without it', async () => {
      await render(optional([
        { id: 'days', title: 'Keep how long?', kind: 'scale', min: 1, max: 9, required: false },
        { id: 'name', title: 'A name', kind: 'text', body: 'Any', required: false }
      ]));
      expect(marks('section[data-question="days"]')).toBe(1);
      expect(marks('section[data-question="name"]')).toBe(1);
      expect(marks('section[data-question="db"]')).toBe(0);
      expect($('section[data-question="days"]')!.classList.contains('done')).toBe(false); // the slider's own value is not an answer
      expect($('[data-testid="interview-count"]')!.textContent).toBe('0 of 1 answered');
      await click($('button[data-option="pg"]'));
      expect($('[data-testid="interview-count"]')!.textContent).toBe('1 of 1 answered');
      expect(button("Send what I've answered")).toBeUndefined();
      await click(button('Send answers'));
      expect(lastValues().answers).toEqual({
        db: { choice: 'pg', seconds: expect.any(Number) }, days: { leftEmpty: true, seconds: 0 }, name: { leftEmpty: true, seconds: 0 }
      });
    });

    it('"Anything else?" is the round\'s quiet last field, once, and its words go under its own id', async () => {
      await render(optional([{ id: 'more', title: 'Anything else I should know?', kind: 'text', required: false }]));
      expect($$('section.q').map((s) => s.dataset.question)).toEqual(['db']);
      expect($$('[data-testid="interview-own-words"]')).toHaveLength(1);
      expect($('.own-words')!.textContent).toContain('Anything else I should know?');
      expect(marks('.own-words')).toBe(1);
      await type($('[data-testid="interview-own-words"]'), 'use the old importer');
      // Words alone, with the required one still open: it goes back to be asked again.
      expect(button('Send answers')!.disabled).toBe(true);
      expect(button('Send only my words')).toBeDefined();
      await click($('button[data-option="pg"]'));
      expect(button('Send only my words')).toBeUndefined();
      await click(button('Send answers'));
      expect(lastValues().answers.more).toEqual({ text: 'use the old importer', seconds: expect.any(Number) });
      expect(lastValues().note).toBeUndefined();
    });

    it('left empty, the quiet field goes back as left empty also when only some are answered', async () => {
      await render({ ...round1, questions: [...round1.questions, { id: 'more', title: 'Anything else?', kind: 'text', required: false }] });
      await click($('button[data-option="pg"]'));
      await click(button("Send what I've answered"));
      expect(lastValues().answers).toMatchObject({ db: { choice: 'pg' }, name: { skipped: true }, more: { leftEmpty: true } });
    });

    it('a round with nothing required can be sent as it is', async () => {
      await render({ ...round1, questions: [{ id: 'more', title: 'Anything else?', kind: 'text', required: false }] });
      expect($('[data-testid="interview-count"]')!.textContent).toBe('Nothing here is required');
      await click(button('Send answers'));
      expect(lastValues().answers).toEqual({ more: { leftEmpty: true, seconds: 0 } });
    });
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
    expect($$('[role="alert"]').map((e) => e.textContent)).toEqual(['The surface is gone']);
    expect($('footer [role="alert"]'), 'beside the buttons, which stay in view').not.toBeNull();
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

  it('statechart: click a state, rename it; the answer is the corrections', async () => {
    await render({ round: 1, status: 'asking', questions: [{
      id: 'life', title: 'Lifecycle', kind: 'statechart',
      states: [{ id: 'q', label: 'Queued', initial: true }, { id: 'r', label: 'Running' }],
      arrows: [{ id: 'a1', from: 'q', to: 'r', label: 'picked', breaks: 'locks' }]
    }] });
    expect($$('[data-state]').map((e) => e.dataset.state)).toEqual(['q', 'r']);
    expect($('[data-arrow="a1"]')!.getAttribute('aria-label')).toContain('breaks locks');
    await press($('[data-state="r"]'));
    await type($('input[aria-label="New name"]'), 'Working');
    await click(button('Rename'));
    expect($('[data-state="r"] text')!.textContent).toBe('Working');
    expect($('ol[aria-label="Your corrections"]')!.textContent).toContain('rename state Running to “Working”');
    await click(button('Send answers'));
    expect(lastValues().answers.life).toEqual({
      confirmed: false, corrections: [{ op: 'rename', target: 'state', id: 'r', to: 'Working' }], seconds: expect.any(Number)
    });
  });

  it('statechart: "Looks right as drawn" confirms it', async () => {
    await render({ round: 1, status: 'asking', questions: [{
      id: 'life', title: 'Lifecycle', kind: 'statechart', states: [{ id: 'a', label: 'A' }, { id: 'b', label: 'B' }], arrows: [{ id: 'x', from: 'a', to: 'b' }]
    }] });
    await click(button('Looks right as drawn'));
    await click(button('Send answers'));
    expect(lastValues().answers.life).toMatchObject({ confirmed: true, corrections: [] });
  });

  it('tree: each answer reveals the next question, and the path goes back', async () => {
    await render({ round: 1, status: 'asking', questions: [{
      id: 'walk', title: 'Which store?', kind: 'tree', recommended: ['yes', 'time'],
      tree: { id: 'n1', title: 'Old events?', recommended: 'yes', branches: [
        { id: 'yes', label: 'Yes', next: { id: 'n2', title: 'By what?', branches: [{ id: 'time', label: 'Time', outcome: 'SQLite' }, { id: 'text', label: 'Text', outcome: 'FTS' }] } },
        { id: 'no', label: 'No', outcome: 'JSONL' }] }
    }] });
    expect($('button[data-option="time"]')).toBeNull(); // not yet asked
    expect($('button[data-option="yes"]')!.textContent).toContain('recommended');
    await click($('button[data-option="yes"]'));
    expect($('[data-node="n2"]')).not.toBeNull();
    await click($('button[data-option="text"]'));
    expect($('[data-testid="tree-outcome"]')!.textContent).toContain('FTS');
    await click(button('Send answers'));
    expect(lastValues().answers.walk).toEqual({ path: ['yes', 'text'], seconds: expect.any(Number) });
  });

  it('chart: click a point, tag it, give a verdict', async () => {
    await render({ round: 1, status: 'asking', questions: [{
      id: 'load', title: 'Load right?', kind: 'chart',
      chart: { type: 'bar', categories: ['Mon', 'Tue', 'Wed'], series: [{ id: 'cpu', label: 'CPU', values: [10, 90, 20] }] }
    }] });
    expect($$('[data-point]').map((e) => e.dataset.point)).toEqual(['cpu:0', 'cpu:1', 'cpu:2']);
    await press($('[data-point="cpu:1"]'));
    await press($('[data-point="cpu:2"]'), { shiftKey: true });
    await click(button('Why?'));
    await type($('input[aria-label="Annotation note"]'), 'that was the backup');
    await click(button('Add'));
    expect($('ol[aria-label="Your annotations"]')!.textContent).toContain('Tue–Wed');
    expect(button('Send answers')!.disabled).toBe(true); // no verdict yet
    await click($('button[data-option="off"]'));
    await click(button('Send answers'));
    expect(lastValues().answers.load).toEqual({
      verdict: 'off', annotations: [{ series: 'cpu', from: 1, to: 2, tag: 'why', note: 'that was the backup' }], seconds: expect.any(Number)
    });
  });

  it('sketch: the drawing goes up as upload parts before the answer names it', async () => {
    await render({ round: 2, status: 'asking', questions: [{ id: 'draw', title: 'Sketch it', kind: 'sketch' }] });
    const canvas = $('[data-testid="sketch-canvas"]')!;
    canvas.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, clientX: 10, clientY: 10, pointerId: 1 }));
    canvas.dispatchEvent(new PointerEvent('pointermove', { bubbles: true, clientX: 40, clientY: 30, pointerId: 1 }));
    canvas.dispatchEvent(new PointerEvent('pointerup', { bubbles: true, pointerId: 1 }));
    await tick();
    flushSync();
    expect(button('Send answers')!.disabled).toBe(false);
    await click(button('Send answers'));
    await vi.waitFor(() => expect(lastAction()).toBe('answer'));
    const upload = act.mock.calls.find((c) => c[1] === 'upload')![2] as Record<string, unknown>;
    expect(upload).toMatchObject({ round: 2, kind: 'sketch', mime: 'image/png', part: 0, parts: 1, data: 'iVBORw==' });
    expect(lastValues().answers.draw).toEqual({ sketch: { upload: upload.upload, bytes: 4, width: 800, height: 500 }, seconds: expect.any(Number) });
  });

  it('sketch: no microphone, so the user types instead', async () => {
    const md = Object.getOwnPropertyDescriptor(navigator, 'mediaDevices');
    Object.defineProperty(navigator, 'mediaDevices', { value: undefined, configurable: true });
    try {
      await render({ round: 1, status: 'asking', questions: [{ id: 'draw', title: 'Sketch it', kind: 'sketch' }] });
      expect($('textarea[aria-label="What you would say about the sketch"]')).toBeNull();
      await click($$('button').find((b) => b.textContent?.includes('Record what you want to say')));
      expect($('[role="alert"]')!.textContent).toContain('cannot record');
      await type($('textarea[aria-label="What you would say about the sketch"]'), 'a sticky header');
      await click(button('Send answers'));
      await vi.waitFor(() => expect(lastAction()).toBe('answer'));
      expect(act.mock.calls.some((c) => c[1] === 'upload')).toBe(false);
      expect(lastValues().answers.draw).toEqual({ text: 'a sticky header', seconds: expect.any(Number) });
    } finally {
      if (md) Object.defineProperty(navigator, 'mediaDevices', md);
      else delete (navigator as { mediaDevices?: unknown }).mediaDevices;
    }
  });
});

describe('InterviewSurface: a new interview under the same surface id', () => {
  async function sendRound1() {
    await render(round1);
    await click(button('Accept all recommendations'));
    await type($('section[data-question="name"] textarea'), 'Beagle');
    await click(button('Send answers'));
    expect($('.banner')!.textContent).toContain('Waiting for the agent');
  }

  function remount(data: Record<string, unknown>) {
    if (mounted) unmount(mounted);
    mounted = null;
    host?.remove();
    return render(data);
  }

  it('is not locked as "sent" when the agent starts again at round 1 with other questions', async () => {
    await sendRound1();
    // The user closed the old page; the agent asks again under the same id, numbering from 1.
    await remount({
      round: 1, status: 'asking',
      questions: [{ id: 'look', title: 'Which look?', kind: 'choice', options: [{ id: 'a', label: 'A' }, { id: 'b', label: 'B' }] }]
    });
    expect($('.banner')?.textContent ?? '').not.toContain('Waiting for the agent');
    await click($('button[data-option="b"]'));
    expect(button('Send answers')!.disabled).toBe(false);
  });

  it('stays waiting when the same round is painted again (the agent is still thinking)', async () => {
    await sendRound1();
    await remount(round1);
    expect($('.banner')!.textContent).toContain('Waiting for the agent');
    expect(button('Send answers')!.disabled).toBe(true);
  });
});

describe('InterviewSurface: its buttons in the row of the panel that holds it', () => {
  const asking = {
    round: 1, status: 'asking',
    questions: [{ id: 'look', title: 'Which look?', kind: 'choice', options: [{ id: 'a', label: 'A' }, { id: 'b', label: 'B' }], recommended: 'a' }]
  };

  it('draws them there and not under the questions, and they do what they say', async () => {
    const given: (Snippet | null)[] = [];
    host = document.createElement('div');
    document.body.appendChild(host);
    const target = host.appendChild(document.createElement('div'));
    const row = host.appendChild(document.createElement('div'));
    mounted = mount(InterviewSurface, { target, props: { surface: surfaceWith(asking), act, bare: true, onacts: (acts: Snippet | null) => given.push(acts) } });
    flushSync();
    const none = { offered: () => [], press: async () => {}, pressing: () => false, marked: () => null, isSettled: () => false, change: () => null };
    const panel = mount(PanelActs, { target: row, props: { card: { ...none, appActs: () => given.at(-1) ?? null } } });
    await tick();
    flushSync();
    expect($$('footer')).toHaveLength(0);
    const inRow = [...row.querySelectorAll('button')].map((b) => b.textContent?.trim());
    expect(inRow).toEqual(['Send answers', 'Accept all recommendations', 'End interview']);
    act.mockClear();
    const accept = button('Accept all recommendations')!;
    await click(accept);
    expect(act).not.toHaveBeenCalled();
    const ctrlEnter = () => new KeyboardEvent('keydown', { key: 'Enter', ctrlKey: true, bubbles: true, cancelable: true });
    accept.parentElement!.appendChild(document.createElement('button')).dispatchEvent(ctrlEnter());
    await tick();
    expect(act, 'Ctrl+Enter on a button that is the holder\'s').not.toHaveBeenCalled();
    act.mockResolvedValueOnce('The host is not there.');
    await click(button('Send answers'));
    await tick();
    flushSync();
    expect(row.querySelector('[role="alert"]')?.textContent, 'a refusal is said beside the button').toBe('The host is not there.');
    expect(target.querySelector('[role="alert"]')).toBeNull();
    act.mockClear();
    accept.dispatchEvent(ctrlEnter());
    await tick();
    expect(act, 'Ctrl+Enter on a button of the row').toHaveBeenCalledTimes(1);
    expect((act.mock.calls as unknown[][])[0][1]).toBe('answer');
    await unmount(panel);
    await unmount(mounted!);
    mounted = null;
    expect(given.at(-1), 'the row keeps no buttons of an interview that is gone').toBeNull();
  });
});
