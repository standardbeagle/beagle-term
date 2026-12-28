// @vitest-environment jsdom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/**
 * The question panel beside the desktop's tiles or as a sheet over them, over the REAL frame, panel,
 * card and stores. jsdom has no layout, so the area is what `size` says it is; the browser's own layout is
 * tests/playwright/tests/question-panel-placement.spec.ts.
 */

// Force Svelte's client build (the server build's flushSync never runs its callback, and nothing re-renders).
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

const { handlers, mockSend, mockTryRequest } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  mockTryRequest: vi.fn()
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {},
  getConnectionStatus: () => 'connected'
}));
vi.mock('$lib/stores/rpc', async (orig) => ({
  ...(await orig<typeof import('$lib/stores/rpc')>()),
  tryRequest: (...a: unknown[]) => mockTryRequest(...a)
}));

import { mount, unmount, tick, flushSync, createRawSnippet } from 'svelte';
import NoticeFrame from './NoticeFrame.svelte';
import QuestionsPill from './QuestionsPill.svelte';
import { notices } from '$lib/stores/posts.svelte';
import { questionsStore } from '$lib/stores/questions.svelte';
import { noticeColumn, NOTICE_COLUMN_MIN_WIDTH } from '$lib/stores/notice-column.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { postTabKey } from '$lib/utils/pane-tabs';

const PROJECT = 'origin:github.com/acme/app';
const question = {
  id: 'q1', projectKey: PROJECT, projectName: 'app', kind: 'action', severity: 'info', key: 'ask',
  title: 'Which database?', body: 'Pick one.', actions: [],
  from: { processId: 'p-agent', name: 'claude', agent: 'claude' },
  createdAt: '2026-12-01T09:00:00Z', updatedAt: '2026-12-01T09:00:00Z', readAt: null,
  answerable: true,
  question: { options: [{ id: 'a', label: 'Alpha' }, { id: 'b', label: 'Bravo' }], multiple: false, freeText: true }
};

let area = { width: 1500, height: 900 };
const observers = new Set<() => void>();
let mounted: Record<string, unknown> | null = null;
let host: HTMLElement;

const q = <T extends HTMLElement = HTMLElement>(selector: string) => host.querySelector<T>(selector)!;
const frame = () => q('[data-testid="notice-frame"]');
const panel = () => q('[data-testid="notice-column"]');
const handle = () => q('[role="separator"]');
const reply = () => q<HTMLTextAreaElement>('[data-testid="post-reply"]');
const option = (id: string) => q<HTMLButtonElement>(`button[data-option="${id}"]`);
const prefs = () => mockSend.mock.calls.filter(([t]) => t === 'ui:pref:set').map(([, p]) => p);

async function settle() {
  for (let i = 0; i < 3; i++) {
    flushSync();
    await tick();
    await Promise.resolve();
  }
}

async function size(width: number, height: number) {
  area = { width, height };
  for (const notify of [...observers]) notify();
  await settle();
}

const pointer = (type: string, x: number, y: number) => new PointerEvent(type, { bubbles: true, cancelable: true, pointerId: 1, button: 0, clientX: x, clientY: y });
const down = (x: number, y: number) => handle().dispatchEvent(pointer('pointerdown', x, y));
const move = (x: number, y: number) => window.dispatchEvent(pointer('pointermove', x, y));
const up = (x: number, y: number) => window.dispatchEvent(pointer('pointerup', x, y));
const key = (k: string, shiftKey = false) => handle().dispatchEvent(new KeyboardEvent('keydown', { key: k, shiftKey, bubbles: true, cancelable: true }));

beforeEach(async () => {
  vi.stubGlobal('ResizeObserver', class {
    constructor(private cb: () => void) {}
    observe() { observers.add(this.cb); }
    disconnect() { observers.delete(this.cb); }
  });
  Element.prototype.scrollIntoView = vi.fn();
  vi.spyOn(Element.prototype, 'getBoundingClientRect').mockImplementation(function (this: Element) {
    const box = this.matches('[data-testid="notice-frame"]') ? area
      : this.matches('[data-testid="notice-column"]') ? { width: area.width, height: area.height } : { width: 0, height: 0 };
    return { ...box, x: 0, y: 0, top: 0, left: 0, right: box.width, bottom: box.height, toJSON: () => box } as DOMRect;
  });
  area = { width: 1500, height: 900 };
  notices.reset();
  noticeColumn.reset();
  mockTryRequest.mockReset();
  mockTryRequest.mockResolvedValue({ ok: true, value: {} });
  mockTryRequest.mockResolvedValueOnce({ ok: true, value: { notices: [question] } });
  await notices.refresh('sm1', null);
  host = document.body.appendChild(document.createElement('div'));
  mounted = mount(NoticeFrame, {
    target: host,
    props: { children: createRawSnippet(() => ({ render: () => '<div class="desktop-content" data-testid="tiles"></div>' })) }
  });
  noticeColumn.open(notices.find('local', 'q1')!);
  await settle();
  mockSend.mockClear();
});

afterEach(async () => {
  if (mounted) unmount(mounted);
  mounted = null;
  host.remove();
  // A drag swallows the click that ends it until the next task (pointer-drag.ts): not the next test's.
  await new Promise((resolve) => setTimeout(resolve, 0));
  observers.clear();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

describe('the question panel beside the tiles or over them', () => {
  it('moves with the area, and a half-written answer, focus and the tiles stay', async () => {
    expect(panel().dataset.placement).toBe('side');
    const before = { panel: panel(), reply: reply(), tiles: q('[data-testid="tiles"]') };
    option('b').click();
    reply().focus();
    reply().value = 'because it is';
    reply().dispatchEvent(new Event('input', { bubbles: true }));
    reply().setSelectionRange(3, 3);
    await settle();

    for (const [width, height, placement] of [[500, 900, 'sheet'], [1500, 900, 'side'], [390, 1800, 'sheet']] as const) {
      await size(width, height);
      expect(frame().dataset.placement).toBe(placement);
      expect(panel().dataset.placement).toBe(placement);
      expect({ panel: panel(), reply: reply(), tiles: q('[data-testid="tiles"]') }).toEqual(before);
      expect(panel()).toBe(before.panel);
      expect(reply()).toBe(before.reply);
      expect(q('[data-testid="tiles"]')).toBe(before.tiles);
      expect(reply().value).toBe('because it is');
      expect(reply().selectionStart).toBe(3);
      expect(document.activeElement).toBe(reply());
      expect(option('b').getAttribute('aria-pressed')).toBe('true');
    }
    expect(reply().scrollIntoView).toHaveBeenCalledTimes(3);
    // A switch is not the user's choice of a size.
    expect(prefs()).toEqual([]);
  });

  it('at the side: a vertical separator, its width, arrows left and right', async () => {
    expect(handle().getAttribute('aria-orientation')).toBe('vertical');
    expect(handle().getAttribute('aria-valuenow')).toBe('460');
    expect(panel().style.width).toBe('460px');
    key('ArrowLeft');
    expect(noticeColumn.width).toBe(476);
    key('ArrowRight', true);
    expect(noticeColumn.width).toBe(412);
    key('ArrowDown');
    expect(noticeColumn.width).toBe(412);
    key('Home');
    expect(noticeColumn.width).toBe(1340);
    key('End');
    expect(noticeColumn.width).toBe(NOTICE_COLUMN_MIN_WIDTH);
    down(900, 100);
    move(860, 300);
    up(860, 300);
    expect(noticeColumn.width).toBe(NOTICE_COLUMN_MIN_WIDTH + 40);
  });

  it('fits its content until the user sizes it, and again after a double click', async () => {
    // A press that does not move chooses nothing.
    down(1040, 100);
    up(1040, 100);
    expect(noticeColumn.width).toBeNull();
    down(1040, 100);
    move(940, 100);
    expect(prefs()).toEqual([]);
    up(940, 100);
    expect(prefs()).toEqual([{ key: 'noticeColumn.width', value: '560' }]);
    handle().dispatchEvent(new MouseEvent('dblclick', { bubbles: true }));
    await settle();
    expect(noticeColumn.width).toBeNull();
    expect(panel().style.width).toBe('460px');
  });

  it('while its edge is dragged the tiles keep their width, and have the rest once it is let go', async () => {
    expect(frame().dataset.held).toBeUndefined();
    down(1040, 100);
    move(900, 100);
    await settle();
    expect(frame().dataset.held).toBe('true');
    expect(panel().style.width).toBe('600px');
    up(900, 100);
    await settle();
    expect(frame().dataset.held).toBeUndefined();
  });

  it('as a sheet it covers the area and has no edge to drag', async () => {
    await size(390, 844);
    expect(panel().dataset.placement).toBe('sheet');
    expect(panel().style.width).toBe('');
    expect(handle().hidden).toBe(true);
  });

  it('stays while the handle is held, and moves when it is let go', async () => {
    down(1040, 100);
    move(1000, 100);
    await size(500, 900);
    expect(panel().dataset.placement).toBe('side');
    up(1000, 100);
    await settle();
    expect(panel().dataset.placement).toBe('sheet');
  });

  it('Esc abandons a drag: the size goes back and the panel stays open', async () => {
    down(1040, 100);
    move(900, 100);
    expect(noticeColumn.width).toBe(600);
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', cancelable: true }));
    await settle();
    expect(noticeColumn.width).toBeNull();
    expect(prefs()).toEqual([]);
    expect(panel()).toBeTruthy();
  });

  it('closed during a drag, the next one opens where the area puts it', async () => {
    down(1040, 100);
    await size(500, 900);
    noticeColumn.close();
    await settle();
    noticeColumn.open(notices.find('local', 'q1')!);
    await settle();
    expect(panel().dataset.placement).toBe('sheet');
  });

  it('closed where the margin held it, the next one opens where the area puts it, without a new measurement', async () => {
    await size(620, 900);
    expect(panel().dataset.placement).toBe('side');
    noticeColumn.close();
    await settle();
    noticeColumn.open(notices.find('local', 'q1')!);
    await settle();
    expect(panel().dataset.placement).toBe('sheet');
  });

  it('says it is all caught up in both places', async () => {
    for (const h of handlers.get('notice:removed') ?? []) h({ sessionManagerId: 'sm1', ids: ['q1'], reason: 'withdrawn' });
    await settle();
    for (const [width, placement] of [[1500, 'side'], [500, 'sheet']] as const) {
      await size(width, 900);
      expect(panel().dataset.placement).toBe(placement);
      expect(q('[data-testid="notice-column-caught-up"]').textContent).toContain('All caught up');
    }
  });

  it('scrolls as a whole where its fixed rows would leave the question no room', async () => {
    await size(500, 400);
    expect(panel().dataset.tight).toBeUndefined();
    await size(500, 180);
    expect(panel().dataset.tight).toBe('true');
  });
});

/** A question from another terminal, a minute later. */
const second = { ...question, id: 'q2', key: 'ask2', title: 'Which port?', from: { processId: 'p-other', name: 'codex', agent: 'codex' }, createdAt: '2026-12-01T09:01:00Z', updatedAt: '2026-12-01T09:01:00Z' };
const news = (post: unknown) => { for (const h of [...(handlers.get('post:changed') ?? [])]) h({ sessionManagerId: 'sm1', post }); };
/** The count in the status bar: the way back to a closed panel. */
const count = () => host.querySelector<HTMLButtonElement>('[data-testid="questions-pill"]')!;

describe('something new opens the panel by itself, and only that (model one-panel)', () => {
  let typing: HTMLTextAreaElement;
  let bar: Record<string, unknown>;
  afterEach(() => { unmount(bar); });
  beforeEach(async () => {
    bar = mount(QuestionsPill, { target: host });
    typing = host.appendChild(document.createElement('textarea'));
    q<HTMLButtonElement>('[data-testid="notice-column-close"]').click();
    await settle();
    typing.focus();
  });

  it('closed, it opens at the new question; the keyboard stays where it was, and nothing is marked read', async () => {
    expect(host.querySelector('[data-testid="notice-column"]')).toBeNull();
    mockTryRequest.mockClear();
    news(second);
    await settle();
    expect(panel().dataset.noticeId).toBe('q2');
    expect(document.activeElement).toBe(typing);
    expect(mockTryRequest).not.toHaveBeenCalled();
  });

  it('where it would cover the terminal it stays closed, and the status bar says that something waits', async () => {
    await size(390, 844);
    news(second);
    await settle();
    expect(host.querySelector('[data-testid="notice-column"]')).toBeNull();
    expect(count().textContent).toContain('2 need you');
    expect(frame().querySelector('button'), 'something lies over the terminal').toBeNull();
  });

  it('leaves the side panel when another window takes it out as a pane', async () => {
    noticeColumn.open(notices.find('local', 'q1')!);
    await settle();
    expect(panel()).not.toBeNull();
    const desktop = desktopStore.createDesktop();
    desktopStore.remote.addPanel(desktop, { id: 'panel-q1', command: postTabKey('local', 'q1') });
    await settle();
    expect(host.querySelector('[data-testid="notice-column"]')).toBeNull();
    desktopStore.remote.removePanel('panel-q1');
  });

  it('open, what is shown stays; the new one is in the list, marked', async () => {
    count().click();
    await settle();
    typing.focus();
    news(second);
    await settle();
    expect(panel().dataset.noticeId).toBe('q1');
    expect(document.activeElement).toBe(typing);
    const row = q('[data-testid="notice-column-row"][data-new]');
    expect(row.textContent).toContain('Which port?');
    row.click();
    await settle();
    expect(panel().dataset.noticeId).toBe('q2');
    expect(panel().contains(document.activeElement)).toBe(true);
    expect(host.querySelector('[data-new]')).toBeNull();
  });

  it('closed by the user it stays closed for what was already there; the status bar says how many wait and opens them in one press', async () => {
    news({ ...question, title: 'Which database, again?' });
    await settle();
    expect(host.querySelector('[data-testid="notice-column"]')).toBeNull();
    expect(count().textContent).toContain('1 needs you');
    count().click();
    await settle();
    expect(panel().dataset.noticeId).toBe('q1');
    expect(panel().contains(document.activeElement)).toBe(true);
    q<HTMLButtonElement>('[data-testid="notice-column-close"]').click();
    await settle();
    expect(document.activeElement, 'closing gives the keyboard back to the count').toBe(count());
  });

  it('closing gives the keyboard back to what opened it', async () => {
    typing.focus();
    questionsStore().show('post:local:q1', typing);
    await settle();
    expect(panel().contains(document.activeElement)).toBe(true);
    q<HTMLButtonElement>('[data-testid="notice-column-close"]').click();
    await settle();
    expect(document.activeElement).toBe(typing);
  });

  it('an update to read is listed and opens nothing', async () => {
    news({ ...second, id: 'u1', key: 'u', kind: 'update', answerable: false, question: undefined, title: 'Tests passed' });
    await settle();
    expect(host.querySelector('[data-testid="notice-column"]')).toBeNull();
    count().click();
    await settle();
    expect(q('[data-testid="notice-column-list"]').textContent).toContain('Tests passed');
    expect(q('[data-testid="notice-column-count"]').textContent).toContain('1 of 2');
  });
});

describe('popped out over the window', () => {
  const pop = () => q<HTMLButtonElement>('[data-testid="notice-column-pop"]');
  const at = () => ['left', 'top', 'width', 'height'].map((k) => parseFloat(panel().style.getPropertyValue(k)));
  const arrow = (id: string, k: string) => q(`[data-testid="${id}"]`).dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true }));

  beforeEach(async () => {
    vi.stubGlobal('innerWidth', 1600);
    vi.stubGlobal('innerHeight', 1000);
    window.dispatchEvent(new Event('resize'));
    await settle();
  });

  it('is the same panel with the same half-written answer, and goes back where it was', async () => {
    const same = panel();
    reply().value = 'half';
    reply().dispatchEvent(new Event('input', { bubbles: true }));
    pop().click();
    await settle();
    expect(panel()).toBe(same);
    expect(panel().dataset.placement).toBe('popped');
    expect(reply().value).toBe('half');
    expect(pop().getAttribute('aria-label')).toBe('Put back');
    pop().click();
    await settle();
    expect(panel()).toBe(same);
    expect(panel().dataset.placement).toBe('side');
    expect(panel().style.left).toBe('');
    expect(reply().value).toBe('half');
  });

  it('moves and resizes by pointer and by arrow keys, never leaves the window, and remembers its place', async () => {
    pop().click();
    await settle();
    const [left, top, width, height] = at();
    arrow('notice-column-grip', 'ArrowLeft');
    await settle();
    expect(at()).toEqual([left - 16, top, width, height]);
    arrow('notice-column-corner', 'ArrowUp');
    await settle();
    expect(at()).toEqual([left - 16, top, width, height - 16]);

    q('.notice-column > header').dispatchEvent(pointer('pointerdown', 500, 100));
    move(-9000, -9000);
    up(-9000, -9000);
    await settle();
    const [l, t] = at();
    expect(l).toBeGreaterThanOrEqual(0);
    expect(t).toBeGreaterThanOrEqual(0);
    expect(l).toBeLessThan(20);
    expect(prefs().some((p) => (p as { key: string }).key === 'noticeColumn.rect')).toBe(true);

    // A smaller window moves it in, and forgets nothing.
    vi.stubGlobal('innerWidth', 500);
    vi.stubGlobal('innerHeight', 400);
    window.dispatchEvent(new Event('resize'));
    await settle();
    const small = at();
    expect(small[0] + small[2]).toBeLessThanOrEqual(500);
    expect(small[1] + small[3]).toBeLessThanOrEqual(400);
    vi.stubGlobal('innerWidth', 1600);
    vi.stubGlobal('innerHeight', 1000);
    window.dispatchEvent(new Event('resize'));
    await settle();
    expect(at()).toEqual([l, t, width, height - 16]);
  });
});
