// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { flushSync, mount, tick, unmount } from 'svelte';
import PageReader from './PageReader.svelte';
import { MAX_PLACES, pagePlaces } from './page-places';
import { LAST_WORD_MS, OPENS_WITHIN_MS, STILL_THERE_MS } from './frame-life';
import { helloFrom, pageIn, shownIn } from '../../../test-setup/program-page';

const REPORT = '<!doctype html><title>Report</title><h1>Slim</h1>';
let host: HTMLElement;
let mounted: Record<string, unknown> | null = null;

async function render(props: Record<string, unknown>) {
  mounted = mount(PageReader as never, { target: host, props: { title: 'A report: part 1/2', ...props } } as never) as Record<string, unknown>;
  await settle();
}
async function settle() {
  for (let i = 0; i < 4; i++) {
    flushSync();
    await tick();
  }
}
const button = (name: string) => [...host.querySelectorAll('button')].find((b) => b.textContent?.trim() === name || b.getAttribute('aria-label') === name);
const frame = () => host.querySelector('iframe')!;
/** As the user: a page is given the focus on their own act only (frame-focus.ts). */
const goIn = () => host.querySelector<HTMLButtonElement>('[data-testid="frame-go-in"]')!.click();
const fromPage = (message: Record<string, unknown>) => pageIn(frame()).say(message);

beforeEach(() => {
  pagePlaces.reload(); // writes what a scroll of the test before left waiting
  localStorage.clear();
  pagePlaces.reload();
  host = document.body.appendChild(document.createElement('div'));
});
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host.remove();
});

describe('PageReader', () => {
  it('gives a whole document its tools, and a piece of a page none', async () => {
    await render({ html: REPORT, save: vi.fn() });
    for (const name of ['Find', 'Smaller text', 'Larger text', 'Save', 'Full size']) expect(button(name), name).toBeTruthy();
    unmount(mounted!);
    await render({ html: '<p>rows</p>' });
    expect(host.querySelector('[role="toolbar"]')).toBeNull();
    expect(frame().getAttribute('sandbox')).toBe('allow-scripts');
  });

  it('says that the page is coming, then shows it', async () => {
    let arrive!: (r: { html: string }) => void;
    const load = vi.fn((_onProgress: unknown) => new Promise<{ html: string }>((r) => { arrive = r; }));
    await render({ pageKey: 'one', load });
    expect(host.querySelector('[role="status"]')?.textContent).toContain('Loading');
    arrive({ html: REPORT });
    await settle();
    expect(shownIn(frame())).toContain('Slim');
    expect(host.querySelector('[role="status"]')).toBeNull();
  });

  it('says why a page did not come, and asks again', async () => {
    const load = vi.fn().mockResolvedValueOnce({ error: 'That page is no longer on this host' }).mockResolvedValue({ html: REPORT });
    await render({ pageKey: 'one', load });
    expect(host.querySelector('[role="alert"]')?.textContent).toContain('no longer on this host');
    button('Try again')!.click();
    await settle();
    expect(shownIn(frame())).toContain('Slim');
  });

  it('takes the whole window and gives it back with Escape, the frame never moved or loaded again', async () => {
    await render({ html: REPORT });
    const before = frame();
    button('Full size')!.click();
    await settle();
    expect(host.querySelector('.reader')!.classList.contains('full')).toBe(true);
    expect(frame()).toBe(before);
    // Said while the user is elsewhere, it is the page's own idea.
    (document.activeElement as HTMLElement | null)?.blur();
    fromPage({ type: 'key', key: 'escape' });
    await settle();
    expect(host.querySelector('.reader')!.classList.contains('full')).toBe(true);
    // Pressed inside the page, which tells of it.
    goIn();
    fromPage({ type: 'key', key: 'escape' });
    await settle();
    expect(host.querySelector('.reader')!.classList.contains('full')).toBe(false);
    expect(frame()).toBe(before);
  });

  it('opens a link followed in the page and says which, and none the page only speaks of', async () => {
    const openLink = vi.fn(async () => null);
    await render({ html: REPORT, openLink });
    const said = () => host.querySelector('[data-testid="frame-link"]')?.textContent;
    fromPage({ type: 'link', href: 'https://example.com/unasked' });
    await settle();
    expect(openLink).not.toHaveBeenCalled();
    expect(said()).toContain('Not opened: https://example.com/unasked');
    goIn();
    fromPage({ type: 'link', href: 'https://example.com/x' });
    await settle();
    expect(openLink).toHaveBeenCalledExactlyOnceWith({ kind: 'web', url: 'https://example.com/x' }, expect.anything());
    expect(said()).toContain('Opened https://example.com/x');
  });

  it('shown over the whole phone, takes the focus and gives it back', async () => {
    const opener = document.body.appendChild(document.createElement('button'));
    opener.focus();
    const onback = vi.fn();
    await render({ html: REPORT, onback });
    const reader = host.querySelector('.reader')!;
    expect(reader.getAttribute('role')).toBe('dialog');
    expect(document.activeElement).toBe(button('Back'));
    button('Back')!.click();
    await settle();
    expect(onback).toHaveBeenCalledOnce();
    expect(document.activeElement).toBe(opener);
    opener.remove();
  });

  it('saves the page as its agent sent it, under a name a file system takes', async () => {
    const save = vi.fn();
    await render({ html: REPORT, save });
    button('Save')!.click();
    expect(save).toHaveBeenCalledExactlyOnceWith(REPORT, 'A report part 1 2.html');
  });

  it('without anyone to answer, a press in the page goes nowhere', async () => {
    await render({ html: REPORT });
    fromPage({ type: 'action', actionId: 'approve' });
    await settle();
    expect(pageIn(frame()).port.onmessage).not.toBeNull();
    expect(host.querySelector('[role="alert"]')).toBeNull();
  });
});

describe('the frame of a page', () => {
  it('has no address of the page, and gets it only from the frame drawn for it', async () => {
    await render({ html: REPORT });
    expect(frame().getAttribute('src')).toBe('/frame.html');
    expect(frame().hasAttribute('srcdoc')).toBe(false);
    const page = pageIn(frame());
    expect(page.told[0]).toMatchObject({ type: 'page', reader: true });
    expect(page.html).toContain('Slim');
  });

  it('is put back with the page in a new frame when the page leaves, and closed with a way back when it leaves again', async () => {
    await render({ html: REPORT });
    const first = frame();
    fromPage({ type: 'gone' });
    await settle();
    expect(frame()).not.toBe(first);
    expect(shownIn(frame())).toContain('Slim');
    fromPage({ type: 'gone' });
    await settle();
    expect(host.querySelector('iframe')).toBeNull();
    expect(host.querySelector('[data-testid="frame-left"]')?.textContent).toContain('twice');
    button('Show the page again')!.click();
    await settle();
    expect(shownIn(frame())).toContain('Slim');
  });
});

describe('who the window speaks with', () => {
  const other = () => ({ onmessage: null, postMessage: vi.fn(), close: vi.fn(), addEventListener: vi.fn() });

  it('only the frame it drew', async () => {
    await render({ html: REPORT });
    const port = other();
    Object.defineProperty(frame(), 'contentWindow', { value: {}, configurable: true });
    helloFrom({}, port);
    expect(port.postMessage).not.toHaveBeenCalled();
    expect(port.onmessage).toBeNull();
  });

  it('not the frame of an earlier load, while the next is on its way', async () => {
    await render({ html: REPORT });
    const page = pageIn(frame());
    const earlier = frame().contentWindow;
    page.say({ type: 'gone' });
    const port = other();
    helloFrom(earlier, port);
    expect(port.close).toHaveBeenCalled();
    expect(port.postMessage).not.toHaveBeenCalled();
    await settle();
    expect(shownIn(frame())).toContain('Slim');
  });

  it('not a page that left, whatever it still had to say', async () => {
    await render({ html: REPORT });
    const earlier = pageIn(frame());
    earlier.say({ type: 'gone' });
    await settle();
    const now = frame();
    expect(shownIn(now)).toContain('Slim');
    earlier.say({ type: 'gone' });
    await settle();
    expect(frame()).toBe(now);
  });
});

describe('a frame in doubt or late', () => {
  beforeEach(() => void vi.useFakeTimers());
  afterEach(() => void vi.useRealTimers());
  const pass = async (ms: number) => { vi.advanceTimersByTime(ms); await settle(); };
  const loads = (n: number) => { for (let i = 0; i < n; i++) frame().dispatchEvent(new Event('load')); };

  it('takes only the answer to its last question', async () => {
    await render({ html: REPORT });
    const page = pageIn(frame());
    const first = frame();
    loads(3); // the empty page's, and two nobody spoke of
    const asked = page.told.filter((m) => m.type === 'there').map((m) => m.n);
    expect(asked).toHaveLength(2);
    page.say({ type: 'here', n: asked[1] });
    await pass(STILL_THERE_MS + LAST_WORD_MS);
    expect(frame()).toBe(first);
    loads(1);
    page.say({ type: 'here', n: asked[1] });
    await pass(STILL_THERE_MS);
    await pass(LAST_WORD_MS);
    expect(frame()).not.toBe(first);
  });

  it('says so when the page is slow, and still shows it when it comes', async () => {
    await render({ html: REPORT });
    const first = frame();
    await pass(OPENS_WITHIN_MS);
    expect(host.querySelector('[data-testid="frame-left"]')?.textContent).toContain('taking long');
    expect(frame()).toBe(first);
    expect(shownIn(first)).toContain('Slim');
    await settle();
    expect(host.querySelector('[data-testid="frame-left"]')).toBeNull();
    expect(frame()).toBe(first);
  });
});

describe('pagePlaces', () => {
  it('keeps where the reader was and their text size over a reload, for the last pages read', () => {
    for (let i = 0; i <= MAX_PLACES; i++) pagePlaces.set(`p${i}`, i + 1);
    pagePlaces.textSize = 1.3;
    pagePlaces.reload();
    expect(pagePlaces.get('p0')).toBe(0);
    expect(pagePlaces.get(`p${MAX_PLACES}`)).toBe(MAX_PLACES + 1);
    expect(pagePlaces.textSize).toBe(1.3);
  });

  it('starts over from something unreadable', () => {
    localStorage.setItem('beagle.pages.v1', '{"size":99,"places":[["a",-1],5]}');
    pagePlaces.reload();
    expect([pagePlaces.textSize, pagePlaces.get('a')]).toEqual([1, 0]);
  });
});
