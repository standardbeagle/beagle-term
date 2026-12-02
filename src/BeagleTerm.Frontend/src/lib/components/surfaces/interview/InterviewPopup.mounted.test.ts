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

import { mount, unmount, tick, flushSync } from 'svelte';
import SurfaceStrip from '../SurfaceStrip.svelte';
import InterviewPopup from './InterviewPopup.svelte';
import { surfaces } from '$lib/stores/surfaces.svelte';
import { interviewPopup } from '$lib/stores/interview-popup.svelte';
import { interviewState } from './interview-state.svelte';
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
  mounts.push(mount(InterviewPopup, { target: layer }) as Record<string, unknown>);
  await settle();
  return host;
}

const $ = <T extends Element = HTMLElement>(sel: string) => document.querySelector<T>(sel);
const chip = () => $<HTMLButtonElement>('.pane [data-testid="interview-chip"]');
const popup = () => $('[data-testid="interview-popup"]');
const dismissCalls = () => mockTryRequest.mock.calls.filter((c) => c[0] === 'surface:dismiss');

async function type(el: Element | null, value: string) {
  if (!el) throw new Error('nothing to type in');
  (el as HTMLTextAreaElement).value = value;
  el.dispatchEvent(new Event('input', { bubbles: true }));
  await settle();
}

beforeEach(() => {
  surfaces.reset();
  interviewPopup.reset();
  interviewState.reset();
  mockTryRequest.mockReset();
  mockTryRequest.mockResolvedValue({ ok: true, value: {} });
});

afterEach(() => {
  while (mounts.length) unmount(mounts.pop()!);
  host?.remove();
  host = null;
});

describe('interview popup', () => {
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

  it('the button opens the popup, focus moves in, and Esc closes it without dismissing; focus returns', async () => {
    surfaces.changed({ sessionId: 'sm', surface: interview() });
    await render();
    chip()!.focus();
    chip()!.click();
    await settle();
    expect(popup()).not.toBeNull();
    expect(popup()!.getAttribute('role')).toBe('dialog');
    expect(popup()!.getAttribute('aria-modal')).toBe('true');
    expect(chip()!.getAttribute('aria-expanded')).toBe('true');
    await vi.waitFor(() => expect(popup()!.querySelector('section[data-question="name"] textarea')).not.toBeNull());
    await settle();
    expect(popup()!.contains(document.activeElement)).toBe(true);

    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await settle();
    expect(popup()).toBeNull();
    expect(dismissCalls()).toHaveLength(0);
    expect(surfaces.all).toHaveLength(1);
    expect(document.activeElement).toBe(chip());
  });

  it('the backdrop and the × close it too, and neither dismisses', async () => {
    surfaces.changed({ sessionId: 'sm', surface: interview() });
    await render();
    chip()!.click();
    await settle();
    $<HTMLElement>('[data-testid="interview-popup-backdrop"]')!.click();
    await settle();
    expect(popup()).toBeNull();
    chip()!.click();
    await settle();
    $<HTMLButtonElement>('[data-testid="interview-popup-close"]')!.click();
    await settle();
    expect(popup()).toBeNull();
    expect(dismissCalls()).toHaveLength(0);
  });

  it('a click inside the dialog does not close it', async () => {
    surfaces.changed({ sessionId: 'sm', surface: interview() });
    await render();
    chip()!.click();
    await settle();
    popup()!.click();
    await settle();
    expect(popup()).not.toBeNull();
  });

  it('what was typed survives closing and reopening, and the button counts it', async () => {
    surfaces.changed({ sessionId: 'sm', surface: interview() });
    await render();
    chip()!.click();
    await settle();
    await vi.waitFor(() => expect(popup()!.querySelector('section[data-question="name"] textarea')).not.toBeNull());
    await type(popup()!.querySelector('section[data-question="name"] textarea'), 'Beagle');
    $<HTMLButtonElement>('[data-testid="interview-popup-close"]')!.click();
    await settle();
    expect(chip()!.textContent).toContain('1 to answer');
    chip()!.click();
    await settle();
    await vi.waitFor(() => expect(popup()!.querySelector('section[data-question="name"] textarea')).not.toBeNull());
    expect(popup()!.querySelector<HTMLTextAreaElement>('section[data-question="name"] textarea')!.value).toBe('Beagle');
  });

  it('Dismiss is the explicit removal: the emitter is told and the popup goes with the surface', async () => {
    surfaces.changed({ sessionId: 'sm', surface: interview() });
    await render();
    chip()!.click();
    await settle();
    $<HTMLButtonElement>('[data-testid="interview-popup-dismiss"]')!.click();
    await settle();
    expect(dismissCalls()).toHaveLength(1);
    expect(popup()).toBeNull();
    expect(interviewPopup.target).toBeNull();
  });

  it('a new round changes the button and never opens the popup by itself', async () => {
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

  it("the Inbox's Answer opens the popup directly", async () => {
    surfaces.changed({ sessionId: 'sm', surface: interview() });
    await render();
    performInboxAct({ act: 'answer-interview', ownerProcessId: 'p1', surfaceId: 'iv-1' });
    await settle();
    expect(popup()).not.toBeNull();
    expect(popup()!.dataset.surfaceId).toBe('iv-1');
  });

  it('a Review row for an interview opens the popup instead of looking for a card', async () => {
    surfaces.changed({ sessionId: 'sm', surface: interview() });
    await render();
    performInboxAct({ act: 'open-review', ref: null, ownerProcessId: 'p1', surfaceId: 'iv-1' });
    await settle();
    expect(popup()).not.toBeNull();
    expect(surfaces.focusRequest).toBeNull();
  });

  it('closes when the agent takes the interview away', async () => {
    surfaces.changed({ sessionId: 'sm', surface: interview() });
    await render();
    chip()!.click();
    await settle();
    surfaces.removed({ sessionId: 'sm', ownerProcessId: 'p1', id: 'iv-1' });
    await settle();
    expect(popup()).toBeNull();
    expect(interviewPopup.target).toBeNull();
  });
});
