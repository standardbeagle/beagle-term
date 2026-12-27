// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL strip, chip and popup; force Svelte's client build (see SortableList.mounted.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const mockTryRequest = vi.hoisted(() => vi.fn());
vi.mock('$lib/stores/rpc', () => ({ tryRequest: (...a: unknown[]) => mockTryRequest(...a) }));
vi.mock('$lib/utils/markdown-renderer.svelte', () => ({
  markdownRenderer: { renderSurface: null, render: null, error: null, ensure: () => Promise.resolve() }
}));

// happy-dom has no canvas: a sketch's PNG is a stand-in, and painting does nothing.
vi.mock('./sketch-render', () => ({
  renderSketchPng: async () => ({ blob: new Blob([new Uint8Array([0x89, 0x50, 0x4e, 0x47])], { type: 'image/png' }), width: 800, height: 500 }),
  paint: () => {}
}));
const mockToast = vi.hoisted(() => vi.fn());
vi.mock('$lib/stores/notifications.svelte', async (orig) => {
  const real = await orig<typeof import('$lib/stores/notifications.svelte')>();
  real.notificationStore.showToast = mockToast;
  return real;
});

import { mount, unmount, tick, flushSync } from 'svelte';
import SurfaceStrip from '../SurfaceStrip.svelte';
import NoticeColumn from '$lib/components/NoticeColumn.svelte';
import { surfaces } from '$lib/stores/surfaces.svelte';
import { noticeColumn, surfaceItemKey } from '$lib/stores/notice-column.svelte';
import { interviewState } from './interview-state.svelte';
import { surfaceKey } from '$lib/utils/surface-key';
import { performInboxAct } from '$lib/utils/inbox-open';

const interview = (over: Record<string, unknown> = {}, data: Record<string, unknown> = {}) => ({
  id: 'iv-1', ownerProcessId: 'p1', kind: 'frame', placement: 'panel', actions: [], state: 'fresh', seq: 1,
  title: 'Plan',
  data: {
    app: 'beagle-interview/1', html: '<p>page</p>', title: 'Plan', status: 'asking', round: 1,
    questions: [
      { id: 'name', title: 'What is it called?', kind: 'text' },
      { id: 'why', title: 'Why?', kind: 'text' }
    ],
    ...data
  },
  ...over
});

const note = { id: 'n1', ownerProcessId: 'p1', kind: 'markdown', placement: 'panel', data: { markdown: 'hello' },
  actions: [], state: 'fresh', seq: 2 };

const mounts: Record<string, unknown>[] = [];
let host: HTMLElement | null = null;

async function settle() {
  for (let i = 0; i < 8; i++) {
    await tick();
    await Promise.resolve();
    flushSync();
  }
}

async function render(): Promise<HTMLElement> {
  host = document.createElement('div');
  document.body.appendChild(host);
  const pane = document.createElement('div');
  pane.className = 'pane';
  const layer = document.createElement('div');
  host.append(pane, layer);
  mounts.push(mount(SurfaceStrip, { target: pane, props: { processId: 'p1' } }) as Record<string, unknown>);
  mounts.push(mount(NoticeColumn, { target: layer }) as Record<string, unknown>);
  await settle();
  return host;
}

const $ = <T extends Element = HTMLElement>(sel: string) => document.querySelector<T>(sel);
const chip = () => $<HTMLButtonElement>('.pane [data-testid="interview-chip"]');
const popup = () => $('[data-testid="notice-column"]');
const dismissCalls = () => mockTryRequest.mock.calls.filter((c) => c[0] === 'surface:dismiss');

async function type(el: Element | null, value: string) {
  if (!el) throw new Error('nothing to type in');
  (el as HTMLTextAreaElement).value = value;
  el.dispatchEvent(new Event('input', { bubbles: true }));
  await settle();
}

beforeEach(() => {
  surfaces.reset();
  noticeColumn.reset();
  interviewState.reset();
  mockToast.mockReset();
  mockTryRequest.mockReset();
  mockTryRequest.mockResolvedValue({ ok: true, value: {} });
});

afterEach(() => {
  while (mounts.length) unmount(mounts.pop()!);
  host?.remove();
  host = null;
});

describe('an interview of a host from before posts, in the panel', () => {
  it('draws nothing of the interview in the pane: a button there, the other panels as before', async () => {
    surfaces.changed({ sessionId: 'sm', surface: interview() });
    surfaces.changed({ sessionId: 'sm', surface: note });
    await render();
    expect(chip()).not.toBeNull();
    expect(chip()!.textContent).toContain('Questions · round 1 · 2 to answer');
    expect(chip()!.dataset.tone).toBe('needs');
    expect($('.pane [data-testid="interview"]')).toBeNull();
    expect($('.pane [data-testid="surface-iv-1"]')).toBeNull();
    expect($('.pane [data-testid="surface-n1"]')).not.toBeNull();
    expect(popup()).toBeNull();
  });

  it('the button opens the panel, focus moves in, and Esc closes it without dismissing; focus returns', async () => {
    surfaces.changed({ sessionId: 'sm', surface: interview() });
    await render();
    chip()!.focus();
    chip()!.click();
    await settle();
    expect(popup()).not.toBeNull();
    expect(chip()!.getAttribute('aria-expanded')).toBe('true');
    await vi.waitFor(() => expect(popup()!.querySelector('section[data-question="name"] textarea')).not.toBeNull());
    await settle();
    expect(popup()!.contains(document.activeElement)).toBe(true);

    document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
    await settle();
    expect(popup()).toBeNull();
    expect(dismissCalls()).toHaveLength(0);
    expect(surfaces.all).toHaveLength(1);
    expect(document.activeElement).toBe(chip());
  });

  it('the × closes it too, and does not dismiss', async () => {
    surfaces.changed({ sessionId: 'sm', surface: interview() });
    await render();
    chip()!.click();
    await settle();
    $<HTMLButtonElement>('[data-testid="notice-column-close"]')!.click();
    await settle();
    expect(popup()).toBeNull();
    expect(dismissCalls()).toHaveLength(0);
  });

  it('what was typed survives closing and reopening, and the button counts it', async () => {
    surfaces.changed({ sessionId: 'sm', surface: interview() });
    await render();
    chip()!.click();
    await settle();
    await vi.waitFor(() => expect(popup()!.querySelector('section[data-question="name"] textarea')).not.toBeNull());
    await type(popup()!.querySelector('section[data-question="name"] textarea'), 'Beagle');
    $<HTMLButtonElement>('[data-testid="notice-column-close"]')!.click();
    await settle();
    expect(chip()!.textContent).toContain('1 to answer');
    chip()!.click();
    await settle();
    await vi.waitFor(() => expect(popup()!.querySelector('section[data-question="name"] textarea')).not.toBeNull());
    expect(popup()!.querySelector<HTMLTextAreaElement>('section[data-question="name"] textarea')!.value).toBe('Beagle');
  });

  it('Dismiss is the explicit removal: the emitter is told and the panel goes with the surface', async () => {
    surfaces.changed({ sessionId: 'sm', surface: interview() });
    await render();
    chip()!.click();
    await settle();
    $<HTMLButtonElement>('[data-testid="notice-column-dismiss"]')!.click();
    await settle();
    expect(dismissCalls()).toHaveLength(1);
    expect(popup()).toBeNull();
    expect(noticeColumn.isOpen).toBe(false);
  });

  it('a new round changes the button and never opens the panel by itself', async () => {
    surfaces.changed({ sessionId: 'sm', surface: interview() });
    await render();
    surfaces.changed({ sessionId: 'sm', surface: interview({ seq: 2 }, {
      round: 2, questions: [{ id: 'more', title: 'More?', kind: 'text' }]
    }) });
    await settle();
    expect(chip()!.textContent).toContain('round 2 · 1 to answer');
    expect(popup()).toBeNull();
    expect(document.activeElement).not.toBe(chip());
  });

  it('a sent round reads as waiting for the agent, even once the daemon files the answer', async () => {
    surfaces.changed({ sessionId: 'sm', surface: interview() });
    await render();
    chip()!.click();
    await settle();
    await vi.waitFor(() => expect(popup()!.querySelector('section[data-question="name"] textarea')).not.toBeNull());
    await type(popup()!.querySelector('section[data-question="name"] textarea'), 'Beagle');
    await type(popup()!.querySelector('section[data-question="why"] textarea'), 'Because');
    const send = [...popup()!.querySelectorAll<HTMLButtonElement>('button')].find((b) => b.textContent?.trim() === 'Send answers')!;
    send.click();
    await settle();
    expect(mockTryRequest.mock.calls.some((c) => c[0] === 'surface:action' && (c[1] as { actionId: string }).actionId === 'answer')).toBe(true);
    // The daemon marks the review answered: other panels leave the strip, the interview's button stays.
    surfaces.changed({ sessionId: 'sm', surface: interview({ seq: 3, review: { state: 'submitted', since: '2026-01-01T00:00:00Z' } }) });
    await settle();
    expect(chip()!.textContent).toContain('Sent — waiting for the agent');
    expect(chip()!.dataset.tone).toBe('waiting');
  });

  const choice = { questions: [{ id: 'look', title: 'Which look?', kind: 'choice', options: [{ id: 'a', label: 'A' }, { id: 'b', label: 'B' }] }] };
  const actCalls = () => mockTryRequest.mock.calls.filter((c) => c[0] === 'surface:action');
  const inPanel = (label: string) =>
    [...popup()!.querySelectorAll<HTMLButtonElement>('button')].find((b) => b.textContent?.trim() === label);
  /** Marked by its host as waiting for the user: only then does the panel take its keys as a question's. */
  const waits = { review: { state: 'pending', since: '2026-01-01T00:00:00Z' } };
  const enter = () => new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true });

  it('Enter in the panel confirms no summary: only its own button does', async () => {
    surfaces.changed({ sessionId: 'sm', surface: interview(waits, {
      status: 'summary', questions: [], summary: { items: [{ id: 's1', text: 'Postgres' }] }
    }) });
    await render();
    chip()!.click();
    await vi.waitFor(async () => { await settle(); expect(inPanel('Looks right')?.disabled).toBe(false); });
    expect(popup()!.dataset.asking).toBe('true');
    popup()!.focus(); // not in a field of the summary, where Enter is a new line
    expect(document.activeElement).toBe(popup());
    popup()!.dispatchEvent(enter());
    await settle();
    expect(actCalls()).toHaveLength(0);
    inPanel('Looks right')!.click();
    await settle();
    expect(actCalls()).toHaveLength(1);
  });

  it('Enter on an option is left to that option, and presses no other', async () => {
    surfaces.changed({ sessionId: 'sm', surface: interview(waits, choice) });
    await render();
    chip()!.click();
    const option = (id: string) => popup()!.querySelector<HTMLButtonElement>(`button[data-option="${id}"]`);
    await vi.waitFor(async () => { await settle(); expect(option('b')).not.toBeNull(); });
    expect(popup()!.dataset.asking).toBe('true');
    option('b')!.focus();
    const press = enter();
    option('b')!.dispatchEvent(press);
    await settle();
    expect(press.defaultPrevented, "the browser's own press of the focused button").toBe(false);
    expect(option('a')!.getAttribute('aria-pressed')).toBe('false');
  });

  it('a refusal goes with its round, and one that comes after the next round says what it was about', async () => {
    const round = (n: number) => interview({ seq: n }, { round: n, questions: [{ id: `q${n}`, title: `Question ${n}`, kind: 'text' }] });
    const show = async (n: number) => {
      surfaces.changed({ sessionId: 'sm', surface: round(n) });
      await vi.waitFor(async () => { await settle(); expect(popup()!.querySelector(`section[data-question="q${n}"]`)).not.toBeNull(); });
    };
    const refusal = (message: string) => ({ ok: false, error: { message, payload: {} } });
    const alerts = () => [...popup()!.querySelectorAll('[role="alert"]')].map((e) => e.textContent);
    surfaces.changed({ sessionId: 'sm', surface: round(1) });
    await render();
    chip()!.click();
    await show(1);
    mockTryRequest.mockResolvedValueOnce(refusal('Not now.'));
    inPanel('End interview')!.click();
    await settle();
    expect(alerts()).toEqual(['Not now.']);
    await show(2);
    expect(alerts()).toEqual([]);

    let answer!: (outcome: unknown) => void;
    mockTryRequest.mockReturnValueOnce(new Promise((r) => (answer = r)));
    inPanel('End interview')!.click();
    await show(3);
    answer(refusal('Too late.'));
    await settle();
    expect(alerts()).toEqual(['About the step before this one: Too late.']);
    expect(inPanel('End interview')!.disabled).toBe(false);
    // Silence is not a refusal: nobody knows whether that step arrived.
    mockTryRequest.mockReturnValueOnce(new Promise((r) => (answer = r)));
    inPanel('End interview')!.click();
    await show(4);
    answer({ ok: false, error: { code: 'timeout', message: 'timed out', payload: undefined } });
    await settle();
    expect(alerts()).toEqual(['About the step before this one: Its computer has not confirmed it, so it may or may not have arrived']);
  });

  it("the Inbox's Answer opens the panel directly", async () => {
    surfaces.changed({ sessionId: 'sm', surface: interview() });
    await render();
    performInboxAct({ act: 'answer-interview', ownerProcessId: 'p1', surfaceId: 'iv-1' });
    await settle();
    expect(popup()).not.toBeNull();
    expect(popup()!.dataset.itemKey).toBe(surfaceItemKey({ ownerProcessId: 'p1', id: 'iv-1' }));
  });

  it('a Review row for an interview opens the panel too', async () => {
    surfaces.changed({ sessionId: 'sm', surface: interview() });
    await render();
    performInboxAct({ act: 'open-review', ref: null, ownerProcessId: 'p1', surfaceId: 'iv-1' });
    await settle();
    expect(popup()).not.toBeNull();
  });

  it('closes when the agent takes the interview away', async () => {
    surfaces.changed({ sessionId: 'sm', surface: interview() });
    await render();
    chip()!.click();
    await settle();
    surfaces.removed({ sessionId: 'sm', ownerProcessId: 'p1', id: 'iv-1' });
    await settle();
    expect(popup()).toBeNull();
    expect(noticeColumn.isOpen).toBe(false);
  });
});

/**
 * Two interviews of one agent at the same round, and a panel that moved on while the answer to the first was on its
 * way: whatever comes back belongs to the interview it was sent from, never to the one on screen by then.
 */
describe('an answer that comes back after the panel moved on', () => {
  const ask = (id: string, seq: number, data: Record<string, unknown> = {}) =>
    interview({ id, seq, title: id }, { title: id, ...data });
  const key = (id: string) => surfaceItemKey({ ownerProcessId: 'p1', id });
  const q = (name: string) => popup()?.querySelector<HTMLTextAreaElement>(`section[data-question="${name}"] textarea`);
  const button = (label: string) =>
    [...popup()!.querySelectorAll<HTMLButtonElement>('button')].find((b) => b.textContent?.trim() === label);
  const banner = () => popup()!.querySelector('[data-testid="interview"] [role="status"]')?.textContent?.trim() ?? '';
  const alerts = () => [...popup()!.querySelectorAll('[role="alert"]')].map((e) => e.textContent);
  const actions = () => mockTryRequest.mock.calls.filter((c) => c[0] === 'surface:action')
    .map((c) => c[1] as { id: string; actionId: string });

  async function on(id: string, question = 'name') {
    noticeColumn.openOther(key(id));
    await vi.waitFor(async () => {
      await settle();
      expect(popup()!.dataset.itemKey).toBe(key(id));
      expect(q(question)).not.toBeNull();
    });
  }

  /** Both posted, the panel on the first, its answer pressed and not yet back. */
  async function pressed(data: Record<string, unknown> = {}) {
    surfaces.changed({ sessionId: 'sm', surface: ask('upload-case', 1, data) });
    surfaces.changed({ sessionId: 'sm', surface: ask('bifrost-split', 2) });
    await render();
    await on('upload-case');
    let settleSend!: (outcome: unknown) => void;
    const held = new Promise((r) => (settleSend = r));
    mockTryRequest.mockImplementationOnce(() => held);
    await type(q('name')!, 'Beagle');
    await type(q('why')!, 'Because');
    return async (outcome: unknown = { ok: true, value: {} }) => { settleSend(outcome); await settle(); };
  }

  const send = async () => { button('Send answers')!.click(); await settle(); };
  /** Untouched: nothing says sent, and its own answer can be written and sent. */
  async function expectAnswerable(id: string) {
    expect(popup()!.dataset.itemKey).toBe(key(id));
    expect(banner()).toBe('');
    expect(alerts()).toEqual([]);
    expect(q('name')!.disabled).toBe(false);
    await type(q('name')!, 'Bifrost');
    await type(q('why')!, 'Split');
    expect(button('Send answers')!.disabled).toBe(false);
  }

  it('marks the interview it was sent from, not the one on screen', async () => {
    const reply = await pressed();
    await send();
    await on('bifrost-split');
    await reply();
    await expectAnswerable('bifrost-split');
    await on('upload-case');
    expect(banner()).toContain('Sent. Waiting for the agent');
  });

  it('an interview opened again while its answer is on the way takes no second one', async () => {
    const reply = await pressed();
    await send();
    await on('bifrost-split');
    await expectAnswerable('bifrost-split');
    await on('upload-case');
    expect(button('Send answers')!.disabled).toBe(true);
    await reply();
    expect(banner()).toContain('Sent. Waiting for the agent');
    expect(actions()).toHaveLength(1);
  });

  it('marks nothing when the interview was asked anew meanwhile', async () => {
    const reply = await pressed();
    await send();
    await on('bifrost-split');
    const again = { round: 1, questions: [{ id: 'name', title: 'And now?', kind: 'text' }] };
    surfaces.changed({ sessionId: 'sm', surface: ask('upload-case', 3, again) });
    await on('upload-case');
    await reply();
    expect(banner()).toBe('');
    expect(q('name')!.disabled).toBe(false);
  });

  it('a refusal is said at once, and waits on its own interview', async () => {
    const reply = await pressed();
    await send();
    await on('bifrost-split');
    await reply({ ok: false, error: { message: 'Not now.', payload: {} } });
    await vi.waitFor(() => expect(mockToast).toHaveBeenCalled());
    expect(mockToast).toHaveBeenCalledWith('About: upload-case', 'Not now.', 'warning');
    await expectAnswerable('bifrost-split');
    await on('upload-case');
    expect(alerts()).toEqual(['Not now.']);
    expect(button('Send answers')!.disabled).toBe(false);
  });

  it('a drawing still going up does not send the answer to the interview on screen', async () => {
    const sketch = { questions: [
      { id: 'name', title: 'What is it called?', kind: 'text' },
      { id: 'why', title: 'Why?', kind: 'text' },
      { id: 'draw', title: 'Draw it', kind: 'sketch' }
    ] };
    const reply = await pressed(sketch);
    const drafts = interviewState.get(surfaceKey('sm', 'p1', 'upload-case'))!.drafts;
    drafts.draw = { ...drafts.draw, strokes: [{ color: '#000', width: 2, pts: [0, 0, 1, 1] }], touched: true };
    await settle();
    await send(); // the upload of the drawing is what is held
    await on('bifrost-split');
    await reply();
    await vi.waitFor(() => expect(actions().map((a) => a.actionId)).toEqual(['upload', 'answer']));
    expect(actions().map((a) => a.id)).toEqual(['upload-case', 'upload-case']);
    await expectAnswerable('bifrost-split');
  });
});
