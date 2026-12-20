// @vitest-environment jsdom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/**
 * The question panel moving between the side of the desktop's tiles and the top, over the REAL frame, panel,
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
import { notices } from '$lib/stores/posts.svelte';
import { noticeColumn, NOTICE_COLUMN_MAX_WIDTH, NOTICE_COLUMN_MIN_HEIGHT, NOTICE_COLUMN_MIN_WIDTH } from '$lib/stores/notice-column.svelte';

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
/** How high the layout would draw the panel on top. */
let panelHeight = 300;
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
      : this.matches('[data-testid="notice-column"]') ? { width: area.width, height: noticeColumn.height ?? panelHeight } : { width: 0, height: 0 };
    return { ...box, x: 0, y: 0, top: 0, left: 0, right: box.width, bottom: box.height, toJSON: () => box } as DOMRect;
  });
  area = { width: 1500, height: 900 };
  panelHeight = 300;
  notices.reset();
  noticeColumn.reset();
  mockTryRequest.mockReset();
  mockTryRequest.mockResolvedValue({ ok: true, value: {} });
  mockTryRequest.mockResolvedValueOnce({ ok: true, value: { notices: [question] } });
  await notices.refresh('sm1', null);
  host = document.body.appendChild(document.createElement('div'));
  mounted = mount(NoticeFrame, {
    target: host,
    props: { desktopId: 'dA', children: createRawSnippet(() => ({ render: () => '<div data-testid="tiles"></div>' })) }
  });
  noticeColumn.open('dA', notices.find('local', 'q1')!);
  await settle();
  mockSend.mockClear();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host.remove();
  observers.clear();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

describe('the question panel beside the tiles or above them', () => {
  it('moves with the area, and a half-written answer, focus and the tiles stay', async () => {
    expect(panel().dataset.placement).toBe('side');
    const before = { panel: panel(), reply: reply(), tiles: q('[data-testid="tiles"]') };
    option('b').click();
    reply().focus();
    reply().value = 'because it is';
    reply().dispatchEvent(new Event('input', { bubbles: true }));
    reply().setSelectionRange(3, 3);
    await settle();

    for (const [width, height, placement] of [[700, 900, 'top'], [1500, 900, 'side'], [1200, 1800, 'top']] as const) {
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
    expect(panel().style.maxHeight).toBe('');
    key('ArrowLeft');
    expect(noticeColumn.width).toBe(476);
    key('ArrowRight', true);
    expect(noticeColumn.width).toBe(412);
    key('ArrowDown');
    expect(noticeColumn.width).toBe(412);
    key('Home');
    expect(noticeColumn.width).toBe(NOTICE_COLUMN_MAX_WIDTH);
    key('End');
    expect(noticeColumn.width).toBe(NOTICE_COLUMN_MIN_WIDTH);
    expect(noticeColumn.height).toBeNull();
    down(900, 100);
    move(860, 300);
    up(860, 300);
    expect(noticeColumn.width).toBe(NOTICE_COLUMN_MIN_WIDTH + 40);
  });

  it('on top: a horizontal separator, as high as its content until the user sizes it, arrows up and down', async () => {
    await size(700, 1000);
    expect(handle().getAttribute('aria-orientation')).toBe('horizontal');
    expect(handle().getAttribute('aria-valuenow')).toBe('300');
    expect(handle().getAttribute('aria-valuemax')).toBe('700');
    expect(panel().style.width).toBe('');
    expect(panel().style.height).toBe('');
    expect(panel().style.maxHeight).toBe('450px');

    // A press that does not move chooses nothing.
    down(100, 300);
    up(100, 300);
    expect(noticeColumn.height).toBeNull();

    key('ArrowDown');
    await settle();
    expect(noticeColumn.height).toBe(316);
    expect(panel().style.height).toBe('316px');
    expect(panel().style.maxHeight).toBe('700px');
    key('ArrowUp', true);
    expect(noticeColumn.height).toBe(252);
    key('ArrowLeft');
    expect(noticeColumn.height).toBe(252);
    key('Home');
    expect(noticeColumn.height).toBe(700);
    key('End');
    expect(noticeColumn.height).toBe(NOTICE_COLUMN_MIN_HEIGHT);

    down(100, 140);
    move(400, 240);
    expect(prefs().at(-1)).toEqual({ key: 'noticeColumn.height', value: String(NOTICE_COLUMN_MIN_HEIGHT) });
    up(400, 240);
    expect(prefs().at(-1)).toEqual({ key: 'noticeColumn.height', value: String(NOTICE_COLUMN_MIN_HEIGHT + 100) });
    // The width is the side's, and is untouched.
    expect(noticeColumn.width).toBe(460);

    handle().dispatchEvent(new MouseEvent('dblclick', { bubbles: true }));
    await settle();
    expect(noticeColumn.height).toBeNull();
    expect(panel().style.height).toBe('');
  });

  it('stays while the handle is held, and moves when it is let go', async () => {
    down(1040, 100);
    move(1000, 100);
    await size(700, 900);
    expect(panel().dataset.placement).toBe('side');
    move(980, 100);
    expect(noticeColumn.width).toBe(520);
    up(980, 100);
    await settle();
    expect(panel().dataset.placement).toBe('top');
    expect(noticeColumn.width).toBe(520);
    expect(noticeColumn.height).toBeNull();
  });

  it('Esc abandons a drag: the size goes back and the panel stays open', async () => {
    down(1040, 100);
    move(900, 100);
    expect(noticeColumn.width).toBe(600);
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', cancelable: true }));
    await settle();
    expect(noticeColumn.width).toBe(460);
    expect(prefs()).toEqual([]);
    expect(panel()).toBeTruthy();
  });

  it('closed during a drag, the next one opens where the area puts it', async () => {
    down(1040, 100);
    await size(700, 900);
    noticeColumn.close('dA');
    await settle();
    noticeColumn.open('dA', notices.find('local', 'q1')!);
    await settle();
    expect(panel().dataset.placement).toBe('top');
  });

  it('closed where the margin held it, the next one opens where the area puts it, without a new measurement', async () => {
    await size(1010, 900);
    expect(panel().dataset.placement).toBe('side');
    noticeColumn.close('dA');
    await settle();
    noticeColumn.open('dA', notices.find('local', 'q1')!);
    await settle();
    expect(panel().dataset.placement).toBe('top');
  });

  it('says it is all caught up in both places', async () => {
    for (const h of handlers.get('notice:removed') ?? []) h({ sessionManagerId: 'sm1', ids: ['q1'], reason: 'withdrawn' });
    await settle();
    for (const [width, placement] of [[1500, 'side'], [700, 'top']] as const) {
      await size(width, 900);
      expect(panel().dataset.placement).toBe(placement);
      expect(q('[data-testid="notice-column-caught-up"]').textContent).toContain('All caught up');
    }
  });

  it('scrolls as a whole where its fixed rows would leave the question no room', async () => {
    await size(500, 400);
    expect(panel().dataset.tight).toBeUndefined();
    await size(500, 180);
    expect(panel().style.maxHeight).toBe('180px');
    expect(panel().dataset.tight).toBe('true');
  });
});
