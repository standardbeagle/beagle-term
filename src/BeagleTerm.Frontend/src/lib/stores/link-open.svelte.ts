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
import { openInSystemApp, openPage, type OpenTarget, type UrlRequestedPayload } from './browser-open';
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

const SYSTEM_APP = /^(mailto|tel):$/;
const XLINK = 'http://www.w3.org/1999/xlink';

/** What a followed link would do. `app` is the system's mail or phone app; `stay` is left to the engine; `none` is nothing this window may do. */
type Followed = { kind: 'open'; url: string } | { kind: 'app'; url: string } | { kind: 'stay' } | { kind: 'none' };

/**
 * The link an event is on, and what following it means. Read from the event's path, so a link in a shadow root counts.
 * Every link is judged, whatever its markup says: rendered content can write any attribute.
 */
function linkOf(e: Event): { el: Element; follows: Followed } | null {
  const from = e.composedPath()[0] ?? e.target;
  if (!(from instanceof Element)) return null;
  const el = from.closest('a, area');
  const href = el?.getAttribute('href') ?? el?.getAttributeNS(XLINK, 'href') ?? null;
  return el && href !== null ? { el, follows: followed(href, el.hasAttribute('download')) } : null;
}

function followed(href: string, download: boolean): Followed {
  const here = new URL(document.baseURI);
  let url: URL;
  try {
    // `//host/path` is a web page to whoever wrote it, also where this page's own scheme is not a web one.
    url = new URL(href, here.protocol === 'beagle:' && /^\s*\/\//.test(href) ? 'https://app.invalid/' : here);
  } catch {
    return { kind: 'none' };
  }
  if (download && url.protocol === 'blob:') return { kind: 'stay' }; // a file this page made
  if (isWebLink(href)) return { kind: 'open', url: url.href };
  // The system's mail or phone app. Other engines hand it over themselves; WebKit in our window (beagle:) would show an
  // error page instead, so there the backend does.
  if (SYSTEM_APP.test(url.protocol)) return here.protocol === 'beagle:' ? { kind: 'app', url: url.href } : { kind: 'stay' };
  if (url.hash && url.href.split('#')[0] === here.href.split('#')[0]) return { kind: 'stay' };
  // Another page of this origin is not a page to show: the window has one, and it is up.
  return isWebLink(url.href) && url.origin !== here.origin ? { kind: 'open', url: url.href } : { kind: 'none' };
}

/** A context-menu event from the keyboard has no pointer position; the menu then opens under the element. */
export function menuPoint(e: MouseEvent, el: Element): { x: number; y: number } {
  if (e.clientX !== 0 || e.clientY !== 0) return { x: e.clientX, y: e.clientY };
  const r = el.getBoundingClientRect();
  return { x: r.left, y: r.bottom };
}

/**
 * One listener for every HTML link in `root`, and the rule that nothing in it takes the window to another page: a web
 * link opens where links open, a place in this page is gone to, and any other link, a form, or a file or address
 * dropped where nothing takes it does nothing. (The backend does not listen to another page either: WindowPageKey.cs.)
 * Enter on a focused link reaches here as a click with the keyboard's modifiers; the Menu key and Shift+F10 reach here
 * as a `contextmenu` event. Returns the uninstaller.
 */
export function installLinkHandling(root: Document | HTMLElement = document): () => void {
  const follow = (e: MouseEvent, target: OpenTarget | undefined) => {
    const link = linkOf(e);
    if (!link || link.follows.kind === 'stay') return;
    e.preventDefault();
    if (link.follows.kind === 'open') void openLink(link.follows.url, originOf(link.el), target);
    if (link.follows.kind === 'app') void openInSystemApp(link.follows.url);
  };
  const onClick = (event: Event) => {
    const e = event as MouseEvent;
    if (!e.defaultPrevented && e.button === 0) follow(e, targetFromModifiers(e));
  };
  const onAuxClick = (event: Event) => {
    const e = event as MouseEvent;
    if (!e.defaultPrevented && e.button === 1) follow(e, 'panel');
  };
  // Middle-button down would start the WebView's autoscroll over a link.
  const onMouseDown = (event: Event) => {
    const e = event as MouseEvent;
    if (e.button === 1 && linkOf(e)) e.preventDefault();
  };
  const onContextMenu = (event: Event) => {
    const e = event as MouseEvent;
    if (e.defaultPrevented) return;
    const link = linkOf(e);
    if (link?.follows.kind !== 'open') return;
    e.preventDefault();
    linkMenu.show(link.follows.url, originOf(link.el), menuPoint(e, link.el), link.el as HTMLElement);
  };
  // The app's own forms act in their handlers; the engine's submit is only ever a navigation.
  const onSubmit = (event: Event) => event.preventDefault();
  // A submit does not leave a shadow root, but the click or key that causes it does, and comes first.
  const shadows = new AbortController();
  const onBeforeSubmit = (event: Event) => {
    // Adding the same listener again does nothing, so nothing here has to remember the roots it has seen.
    for (const at of event.composedPath()) if (at instanceof ShadowRoot) at.addEventListener('submit', onSubmit, { signal: shadows.signal });
  };
  // A drop nobody took would open the file or address in the window. Text into a field is the field's.
  const onDrag = (event: Event) => {
    const e = event as DragEvent;
    if (e.defaultPrevented) return;
    const over = e.composedPath()[0];
    const field = over instanceof Element ? over.closest('input, textarea, [contenteditable]') : null;
    if (field && (field.matches('input[type="file"]') || !e.dataTransfer?.types.includes('Files'))) return;
    e.preventDefault();
    // A field still gets its drop event: an editor may read the file itself.
    if (!field && e.type === 'dragover' && e.dataTransfer) e.dataTransfer.dropEffect = 'none';
  };
  // Where the engine has the Navigation API, what the listeners above did not see (a handler that stopped the event).
  const navigation = (globalThis as { navigation?: EventTarget }).navigation;
  const onNavigate = (event: Event) => {
    const e = event as Event & { hashChange?: boolean; downloadRequest?: string | null; navigationType?: string;
      destination?: { sameDocument?: boolean; url?: string } };
    const to = e.destination?.url ?? '';
    if (e.hashChange || e.destination?.sameDocument || e.navigationType === 'reload' || typeof e.downloadRequest === 'string'
      || SYSTEM_APP.test(/^[a-z]+:/i.exec(to)?.[0] ?? '') || to.split('#')[0] === location.href.split('#')[0]) return;
    if (e.cancelable) e.preventDefault();
  };
  const listeners: [EventTarget, string, (e: Event) => void][] = [
    [root, 'click', onClick], [root, 'auxclick', onAuxClick], [root, 'mousedown', onMouseDown],
    [root, 'contextmenu', onContextMenu], [root, 'submit', onSubmit], [root, 'dragover', onDrag], [root, 'drop', onDrag],
    ...(navigation ? [[navigation, 'navigate', onNavigate] as [EventTarget, string, (e: Event) => void]] : [])
  ];
  for (const [on, type, listener] of listeners) on.addEventListener(type, listener);
  for (const type of ['click', 'keydown']) root.addEventListener(type, onBeforeSubmit, true);
  return () => {
    for (const [on, type, listener] of listeners) on.removeEventListener(type, listener);
    for (const type of ['click', 'keydown']) root.removeEventListener(type, onBeforeSubmit, true);
    shadows.abort();
  };
}
