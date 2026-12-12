// @vitest-environment happy-dom
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const openPage = vi.fn((_req: unknown) => Promise.resolve());
vi.mock('./browser-open', () => ({ openPage: (req: unknown) => openPage(req) }));

import { installLinkHandling, linkMenu, targetFromModifiers, originOf, menuPoint } from './link-open.svelte';

let uninstall: () => void;

function mount(html: string): HTMLElement {
  const root = document.createElement('div');
  root.innerHTML = html;
  document.body.appendChild(root);
  return root;
}

function fire(el: Element, type: string, init: MouseEventInit = {}): MouseEvent {
  const event = new MouseEvent(type, { bubbles: true, cancelable: true, ...init });
  el.dispatchEvent(event);
  return event;
}

beforeEach(() => {
  openPage.mockClear();
  linkMenu.close(false);
  uninstall = installLinkHandling(document);
});

afterEach(() => {
  uninstall();
  document.body.innerHTML = '';
});

describe('targetFromModifiers', () => {
  it('names a place for a modifier and leaves a plain gesture to the setting', () => {
    expect(targetFromModifiers({})).toBeUndefined();
    expect(targetFromModifiers({ shiftKey: true })).toBe('panel');
    expect(targetFromModifiers({ ctrlKey: true })).toBe('system');
    expect(targetFromModifiers({ metaKey: true })).toBe('system');
  });
});

describe('installLinkHandling', () => {
  it('opens a plain click where the setting says, never in the WebView', () => {
    const a = mount('<a href="https://example.com/x">x</a>').querySelector('a')!;
    const event = fire(a, 'click');
    expect(event.defaultPrevented).toBe(true);
    expect(openPage).toHaveBeenCalledWith({ url: 'https://example.com/x' });
  });

  it('Shift opens a panel, Ctrl opens the system browser, the middle button a panel', () => {
    const a = mount('<a href="https://example.com/">x</a>').querySelector('a')!;
    fire(a, 'click', { shiftKey: true });
    fire(a, 'click', { ctrlKey: true });
    fire(a, 'auxclick', { button: 1 });
    expect(openPage.mock.calls.map((c) => (c[0] as { target?: string }).target)).toEqual(['panel', 'system', 'panel']);
  });

  it('carries the session the link was rendered in', () => {
    const a = mount('<div data-session-manager-id="sm-1"><p><a href="http://localhost:5173/">x</a></p></div>').querySelector('a')!;
    fire(a, 'click');
    expect(openPage).toHaveBeenCalledWith({ url: 'http://localhost:5173/', sessionManagerId: 'sm-1' });
  });

  it('a right click opens the link menu at the pointer', () => {
    const a = mount('<a href="https://example.com/m">x</a>').querySelector('a')!;
    const event = fire(a, 'contextmenu', { clientX: 40, clientY: 50 });
    expect(event.defaultPrevented).toBe(true);
    expect(linkMenu.current).toMatchObject({ kind: 'link', url: 'https://example.com/m', x: 40, y: 50 });
    expect(openPage).not.toHaveBeenCalled();
  });

  it('leaves alone what is not a web link, and a link that handles itself', () => {
    const root = mount('<a href="#section">in page</a><a href="file:///etc/hosts">file</a><a data-link-native href="https://e.x">own</a>');
    for (const a of root.querySelectorAll('a')) {
      expect(fire(a, 'click').defaultPrevented).toBe(false);
      expect(fire(a, 'contextmenu').defaultPrevented).toBe(false);
    }
    expect(openPage).not.toHaveBeenCalled();
    expect(linkMenu.current).toBeNull();
  });

  it('a click a component already handled is not opened twice', () => {
    const a = mount('<a href="https://example.com/">x</a>').querySelector('a')!;
    a.addEventListener('click', (e) => e.preventDefault());
    fire(a, 'click');
    expect(openPage).not.toHaveBeenCalled();
  });
});

describe('linkMenu', () => {
  it('goes straight to the menu for a single link, and lists several', () => {
    linkMenu.pick(['https://one.example'], {}, { x: 1, y: 2 });
    expect(linkMenu.current).toMatchObject({ kind: 'link', url: 'https://one.example' });
    linkMenu.pick(['https://a.example', 'https://b.example'], { sessionManagerId: 's' }, { x: 1, y: 2 });
    expect(linkMenu.current).toMatchObject({ kind: 'picker', urls: ['https://a.example', 'https://b.example'] });
  });

  it('opens a file path’s menu with what its terminal can do, and lists paths beside addresses', () => {
    const perform = vi.fn();
    const context = { surface: { surface: 'desktop' as const, canType: true, hasOverlays: true }, perform };
    linkMenu.showPath({ kind: 'path', path: 'src/a.ts', line: 3 }, context, { x: 5, y: 6 });
    expect(linkMenu.current).toMatchObject({ kind: 'path', link: { path: 'src/a.ts', line: 3 }, x: 5, y: 6 });

    const links = [{ kind: 'path' as const, path: 'src/a.ts' }, { kind: 'url' as const, url: 'https://a.example' }];
    linkMenu.pick(links, {}, { x: 1, y: 2 }, null, context);
    expect(linkMenu.current).toMatchObject({ kind: 'picker', links, urls: ['https://a.example'] });
    // Without a terminal to act on them, paths are not offered at all.
    linkMenu.pick(links, {}, { x: 1, y: 2 });
    expect(linkMenu.current).toMatchObject({ kind: 'link', url: 'https://a.example' });
  });

  it('gives focus back to where it was when it closes', () => {
    const button = mount('<button>here</button>').querySelector('button')!;
    button.focus();
    linkMenu.show('https://example.com', {}, { x: 0, y: 0 });
    (document.activeElement as HTMLElement | null)?.blur();
    linkMenu.close();
    expect(document.activeElement).toBe(button);
  });
});

describe('menuPoint and originOf', () => {
  it('opens a keyboard menu under the element, a pointer menu at the pointer', () => {
    const a = mount('<a href="https://e.x">x</a>').querySelector('a')!;
    a.getBoundingClientRect = () => ({ left: 10, bottom: 30, top: 20, right: 50, width: 40, height: 10, x: 10, y: 20, toJSON: () => ({}) });
    expect(menuPoint(new MouseEvent('contextmenu'), a)).toEqual({ x: 10, y: 30 });
    expect(menuPoint(new MouseEvent('contextmenu', { clientX: 5, clientY: 6 }), a)).toEqual({ x: 5, y: 6 });
  });

  it('is empty for a link outside any session', () => {
    expect(originOf(mount('<a href="https://e.x">x</a>').querySelector('a')!)).toEqual({});
  });
});
