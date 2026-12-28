// @vitest-environment happy-dom
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const openPage = vi.fn((_req: unknown) => Promise.resolve());
const openInSystemApp = vi.fn((_url: string) => Promise.resolve());
vi.mock('./browser-open', () => ({ openPage: (req: unknown) => openPage(req), openInSystemApp: (url: string) => openInSystemApp(url) }));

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
  (window as unknown as { happyDOM: { setURL(url: string): void } }).happyDOM.setURL('https://app.test/index.html');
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

  it('goes to a place in this page, saves a file the page made, and leaves mail to the system', () => {
    const root = mount('<a href="#section">in page</a><a download="k.csv" href="blob:https://app.test/1">file</a><a href="mailto:a@example.com">mail</a>');
    for (const a of root.querySelectorAll('a')) {
      expect(fire(a, 'click').defaultPrevented).toBe(false);
      expect(fire(a, 'contextmenu').defaultPrevented).toBe(false);
    }
    expect(openPage).not.toHaveBeenCalled();
    expect(linkMenu.current).toBeNull();
  });

  it('hands mail and telephone links to the backend in the WebKit window, where the engine would show an error page', () => {
    (window as unknown as { happyDOM: { setURL(url: string): void } }).happyDOM.setURL('beagle://app/index.html');
    const root = mount('<a href="mailto:a@example.com?subject=x">mail</a><a href="tel:+15550100">call</a>');
    for (const a of root.querySelectorAll('a')) expect(fire(a, 'click').defaultPrevented).toBe(true);
    expect(openInSystemApp.mock.calls).toEqual([['mailto:a@example.com?subject=x'], ['tel:+15550100']]);
    expect(openPage).not.toHaveBeenCalled();
  });

  it('opens an address without a scheme as the web page it is, never in the window', () => {
    for (const html of ['<a href="//host.example/y">x</a>', '<a data-link-native href="//host.example/y">x</a>',
      '<svg><a xlink:href="//host.example/y"><text>x</text></a></svg>', '<map><area href="//host.example/y"></map>']) {
      openPage.mockClear();
      const a = mount(html).querySelector('a, area')!;
      expect(fire(a, 'click').defaultPrevented, html).toBe(true);
      expect(openPage, html).toHaveBeenCalledWith({ url: 'https://host.example/y' });
      expect(fire(a, 'auxclick', { button: 1 }).defaultPrevented, html).toBe(true);
    }
  });

  it('and so in the WebKit window, whose own scheme is not a web one', () => {
    (window as unknown as { happyDOM: { setURL(url: string): void } }).happyDOM.setURL('beagle://app/index.html');
    const root = mount('<a href="//host.example/y">x</a><a href="beagle://host.example/y">y</a><a href="/other.html">z</a>');
    for (const a of root.querySelectorAll('a')) expect(fire(a, 'click').defaultPrevented).toBe(true);
    expect(openPage.mock.calls).toEqual([[{ url: 'https://host.example/y' }]]);
  });

  it('does nothing for a link that could only replace the window\'s page', () => {
    for (const href of ['file:///etc/hosts', '/session-file?path=x', 'other.html', '', 'data:text/html,x', 'blob:https://app.test/1', 'http://']) {
      const a = mount('<a>x</a>').querySelector('a')!;
      a.setAttribute('href', href);
      expect(fire(a, 'click').defaultPrevented, href).toBe(true);
      expect(fire(a, 'auxclick', { button: 1 }).defaultPrevented, href).toBe(true);
    }
    expect(openPage).not.toHaveBeenCalled();
  });

  it('sees a link inside a shadow root', () => {
    const host = mount('<div></div>').firstElementChild!;
    host.attachShadow({ mode: 'open' }).innerHTML = '<a href="//host.example/y">x</a>';
    const event = fire(host.shadowRoot!.querySelector('a')!, 'click', { composed: true });
    expect(event.defaultPrevented).toBe(true);
    expect(openPage).toHaveBeenCalledWith({ url: 'https://host.example/y' });
  });

  it('a form never takes the window anywhere', () => {
    const form = mount('<form action="https://example.com/"><button>go</button></form>').querySelector('form')!;
    const event = new Event('submit', { bubbles: true, cancelable: true });
    form.dispatchEvent(event);
    expect(event.defaultPrevented).toBe(true);
  });

  it('nor does a form in a shadow root, which is met by the click or key that submits it', () => {
    for (const cause of ['click', 'keydown']) {
      const host = mount('<div></div>').firstElementChild!;
      const shadow = host.attachShadow({ mode: 'open' });
      shadow.innerHTML = '<form action="https://example.com/"><input><button type="button">go</button></form>';
      const at = shadow.querySelector(cause === 'click' ? 'button' : 'input')!;
      at.addEventListener(cause, (e) => e.stopPropagation());
      at.dispatchEvent(new Event(cause, { bubbles: true, composed: true, cancelable: true }));
      const event = new Event('submit', { bubbles: true, cancelable: true });
      shadow.querySelector('form')!.dispatchEvent(event);
      expect(event.defaultPrevented, cause).toBe(true);
    }
  });

  it('a drop nobody took opens nothing; text into a field and a drop that was taken are left alone', () => {
    const drop = (el: Element, type: string, types: string[]) => {
      const event = new Event(type, { bubbles: true, cancelable: true }) as Event & { dataTransfer: unknown };
      event.dataTransfer = { types, dropEffect: 'copy' };
      el.dispatchEvent(event);
      return event;
    };
    const root = mount('<p>x</p><textarea></textarea><input type="file">');
    const [text, area, file] = [...root.children];
    for (const type of ['dragover', 'drop']) {
      expect(drop(text, type, ['Files']).defaultPrevented).toBe(true);
      expect(drop(text, type, ['text/uri-list']).defaultPrevented).toBe(true);
      expect(drop(area, type, ['Files']).defaultPrevented).toBe(true);
      expect(drop(area, type, ['text/plain']).defaultPrevented).toBe(false);
      expect(drop(file, type, ['Files']).defaultPrevented).toBe(false);
    }
    expect((drop(text, 'dragover', ['Files']).dataTransfer as { dropEffect: string }).dropEffect).toBe('none');
    text.addEventListener('dragover', (e) => e.preventDefault());
    expect((drop(text, 'dragover', ['Files']).dataTransfer as { dropEffect: string }).dropEffect).toBe('copy');
  });

  it('where the engine tells of navigations, cancels the ones that would replace the page', () => {
    uninstall();
    const navigation = new EventTarget();
    vi.stubGlobal('navigation', navigation);
    uninstall = installLinkHandling(document);
    const go = (props: object) => {
      const event = Object.assign(new Event('navigate', { cancelable: true }), { downloadRequest: null, navigationType: 'push' }, props);
      navigation.dispatchEvent(event);
      return event.defaultPrevented;
    };
    expect(go({ destination: { url: 'https://example.com/', sameDocument: false } })).toBe(true);
    expect(go({ destination: { url: `${location.origin}/session-file`, sameDocument: false } })).toBe(true);
    expect(go({ destination: { url: location.href, sameDocument: false } })).toBe(false);
    expect(go({ navigationType: 'reload', destination: { url: 'https://example.com/' } })).toBe(false);
    expect(go({ hashChange: true, destination: { url: 'https://example.com/#a' } })).toBe(false);
    expect(go({ downloadRequest: 'k.csv', destination: { url: 'blob:x' } })).toBe(false);
    uninstall();
    expect(go({ destination: { url: 'https://example.com/', sameDocument: false } })).toBe(false);
    vi.unstubAllGlobals();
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
