/**
 * A link in the window — in a terminal, in markdown, in an agent's reply, anywhere — opens the same
 * way however it is reached, and always offers both places a page can go:
 *
 * | Gesture                                    | Opens in                                   |
 * |--------------------------------------------|--------------------------------------------|
 * | click · Enter                              | the "Open web pages in" setting            |
 * | Shift+click · Shift+Enter · middle click   | a BeagleTerm browser panel                 |
 * | Ctrl/⌘+click · Ctrl/⌘+Enter                | the system browser                         |
 * | right click · Menu key · Shift+F10         | a menu: both, plus "Copy link address"     |
 * | Ctrl+Shift+L or Menu key in a terminal     | a list of the screen's links, then the menu |
 * | the ⋯ links button (touch-first displays)  | the same list                               |
 *
 * A file path a terminal printed gets the same menu with its own actions (`link-actions.ts`, the
 * model the phone's link sheet shares): open in the viewer or editor, open it or its folder as a
 * panel beside the terminal, save to this computer, copy, insert at the prompt, reveal in the file
 * tree. The terminal performs them (`PathMenuContext`). A click opens the viewer over the desktop;
 * Shift+click or a middle click opens it as a panel beside the terminal (viewer-panels.ts).
 *
 * Where a page opens is still decided in one place (`browser-open.ts`): a plain gesture names no
 * target, so the setting applies; a modifier or a menu choice names one. Forwarding a host's
 * localhost port happens there for every gesture alike.
 *
 * HTML links are handled by one delegated listener (`installLinkHandling`), so a renderer only has
 * to emit `<a href>`; nothing per component. Without it a click on a link made the window's WebView
 * open a bare window of its own, with none of the user's sign-ins — not the system browser.
 * Terminal links are canvas, not elements, and come through `pty-setup.ts` instead.
 */

import { flushSync } from 'svelte';
import { openPage, type OpenTarget, type UrlRequestedPayload } from './browser-open';
import type { LinkActionId, LinkSurface, MenuLink } from '$lib/utils/link-actions';

/** What a link knows of where it came from: lets a host's localhost address be forwarded first. */
export type LinkOrigin = Omit<UrlRequestedPayload, 'url' | 'target'>;

/** The menu's anchor: a point on screen, and the element to give focus back to when it closes. */
export interface LinkMenuState {
  kind: 'link';
  url: string;
  origin: LinkOrigin;
  x: number;
  y: number;
  returnFocus: HTMLElement | null;
}

/** What the terminal a path is on can do with it, and how: the menu offers, the terminal performs. */
export interface PathMenuContext {
  surface: LinkSurface;
  perform: (action: LinkActionId, link: Extract<MenuLink, { kind: 'path' }>) => void | Promise<void>;
}

/** A file path's menu. */
export interface PathMenuState {
  kind: 'path';
  link: Extract<MenuLink, { kind: 'path' }>;
  context: PathMenuContext;
  x: number;
  y: number;
  returnFocus: HTMLElement | null;
}

/** Several links to choose from first (a terminal screen, reached from the keyboard or the links button). */
export interface LinkPickerState {
  kind: 'picker';
  /** The web addresses among them, for a caller that lists addresses only. */
  urls: string[];
  links: MenuLink[];
  paths?: PathMenuContext;
  origin: LinkOrigin;
  x: number;
  y: number;
  returnFocus: HTMLElement | null;
}

export type LinkMenu = LinkMenuState | PathMenuState | LinkPickerState;

export function isWebLink(href: string | null | undefined): href is string {
  if (!href) return false;
  try {
    const u = new URL(href);
    return u.protocol === 'http:' || u.protocol === 'https:';
  } catch {
    return false;
  }
}

/** A modifier names a place; none leaves it to the setting. */
export function targetFromModifiers(e: { shiftKey?: boolean; ctrlKey?: boolean; metaKey?: boolean }): OpenTarget | undefined {
  if (e.ctrlKey || e.metaKey) return 'system';
  if (e.shiftKey) return 'panel';
  return undefined;
}

export function openLink(url: string, origin: LinkOrigin = {}, target?: OpenTarget): Promise<string | null> {
  return openPage({ ...origin, url, ...(target ? { target } : {}) });
}

let menu = $state<LinkMenu | null>(null);

export const linkMenu = {
  get current(): LinkMenu | null {
    return menu;
  },
  show(url: string, origin: LinkOrigin, at: { x: number; y: number }, returnFocus: HTMLElement | null = activeElement()) {
    menu = { kind: 'link', url, origin, x: at.x, y: at.y, returnFocus };
    flushSync();
  },
  /** A file path's menu; the terminal it is on performs what is chosen. */
  showPath(link: Extract<MenuLink, { kind: 'path' }>, context: PathMenuContext, at: { x: number; y: number },
    returnFocus: HTMLElement | null = activeElement()) {
    menu = { kind: 'path', link, context, x: at.x, y: at.y, returnFocus };
    flushSync();
  },
  /** A list of links (addresses, or links of either kind); one goes straight to its menu. */
  pick(links: readonly (string | MenuLink)[], origin: LinkOrigin, at: { x: number; y: number },
    returnFocus: HTMLElement | null = activeElement(), paths?: PathMenuContext) {
    const all: MenuLink[] = links
      .map((l): MenuLink => (typeof l === 'string' ? { kind: 'url', url: l } : l))
      .filter((l) => l.kind === 'url' || !!paths);
    if (all.length === 1) {
      this.open(all[0], origin, at, returnFocus, paths);
      return;
    }
    const urls = all.flatMap((l) => (l.kind === 'url' ? [l.url] : []));
    menu = { kind: 'picker', urls, links: all, ...(paths ? { paths } : {}), origin, x: at.x, y: at.y, returnFocus };
    flushSync();
  },
  /** One link's menu, whichever kind. */
  open(link: MenuLink, origin: LinkOrigin, at: { x: number; y: number }, returnFocus: HTMLElement | null = activeElement(), paths?: PathMenuContext) {
    if (link.kind === 'url') this.show(link.url, origin, at, returnFocus);
    else if (paths) this.showPath(link, paths, at, returnFocus);
  },
  close(restoreFocus = true) {
    const previous = menu;
    menu = null;
    flushSync();
    if (restoreFocus && previous?.returnFocus?.isConnected) previous.returnFocus.focus();
  }
};

function activeElement(): HTMLElement | null {
  return typeof document !== 'undefined' && document.activeElement instanceof HTMLElement ? document.activeElement : null;
}

/**
 * Where a link was rendered: the nearest ancestor that says which session it belongs to
 * (`data-session-manager-id`, `data-process-id`, `data-source-id`). None is an address on this machine.
 */
export function originOf(el: Element): LinkOrigin {
  const holder = el.closest<HTMLElement>('[data-session-manager-id],[data-process-id],[data-source-id]');
  if (!holder) return {};
  const { sessionManagerId, processId, sourceId } = holder.dataset;
  return {
    ...(sessionManagerId ? { sessionManagerId } : {}),
    ...(processId ? { processId } : {}),
    ...(sourceId ? { sourceId } : {})
  };
}

function webAnchorOf(target: EventTarget | null): HTMLAnchorElement | null {
  if (!(target instanceof Element)) return null;
  const a = target.closest<HTMLAnchorElement>('a[href]');
  if (!a || a.hasAttribute('data-link-native')) return null;
  return isWebLink(a.getAttribute('href')) ? a : null;
}

/** A context-menu event from the keyboard has no pointer position; the menu then opens under the element. */
export function menuPoint(e: MouseEvent, el: Element): { x: number; y: number } {
  if (e.clientX !== 0 || e.clientY !== 0) return { x: e.clientX, y: e.clientY };
  const r = el.getBoundingClientRect();
  return { x: r.left, y: r.bottom };
}

/**
 * One listener for every HTML link in `root`. Enter on a focused link reaches here as a click with
 * the keyboard's modifiers; the Menu key and Shift+F10 reach here as a `contextmenu` event.
 * Returns the uninstaller.
 */
export function installLinkHandling(root: Document | HTMLElement = document): () => void {
  const onClick = (event: Event) => {
    const e = event as MouseEvent;
    if (e.defaultPrevented || e.button !== 0) return;
    const a = webAnchorOf(e.target);
    if (!a) return;
    e.preventDefault();
    void openLink(a.href, originOf(a), targetFromModifiers(e));
  };
  const onAuxClick = (event: Event) => {
    const e = event as MouseEvent;
    if (e.defaultPrevented || e.button !== 1) return;
    const a = webAnchorOf(e.target);
    if (!a) return;
    e.preventDefault();
    void openLink(a.href, originOf(a), 'panel');
  };
  // Middle-button down would start the WebView's autoscroll over a link.
  const onMouseDown = (event: Event) => {
    const e = event as MouseEvent;
    if (e.button === 1 && webAnchorOf(e.target)) e.preventDefault();
  };
  const onContextMenu = (event: Event) => {
    const e = event as MouseEvent;
    if (e.defaultPrevented) return;
    const a = webAnchorOf(e.target);
    if (!a) return;
    e.preventDefault();
    linkMenu.show(a.href, originOf(a), menuPoint(e, a), a);
  };
  root.addEventListener('click', onClick);
  root.addEventListener('auxclick', onAuxClick);
  root.addEventListener('mousedown', onMouseDown);
  root.addEventListener('contextmenu', onContextMenu);
  return () => {
    root.removeEventListener('click', onClick);
    root.removeEventListener('auxclick', onAuxClick);
    root.removeEventListener('mousedown', onMouseDown);
    root.removeEventListener('contextmenu', onContextMenu);
  };
}
