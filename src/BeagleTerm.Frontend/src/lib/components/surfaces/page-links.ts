/**
 * A link in a page a program posted (SurfaceFrame.svelte). The page cannot open anything itself: its frame has no address to go to,
 * no popups and no navigation of the window. So the frame hands a link the user followed to the window, which opens
 * it like any other link (link-open.svelte.ts): the "Open web pages in" setting, the modifiers, a host's localhost port forwarded.
 * A middle click opens it in the user's own browser; on the window's own links it opens a browser panel.
 * What was opened, or why nothing was, is said under the page: following a link never does nothing.
 */
import { isWebLink, openLink, targetFromModifiers, type LinkOrigin } from '$lib/stores/link-open.svelte';
import { openInSystemApp } from '$lib/stores/browser-open';
import { count } from '$lib/utils/formats.svelte';

export const MAX_HREF = 8192;

/** A link followed in a page, as its frame reports it. */
export interface PageLink {
  href: string;
  middle: boolean;
  shiftKey: boolean;
  ctrlKey: boolean;
  metaKey: boolean;
}

export interface LinkOutcome {
  opened: boolean;
  /** The address, or the start of a long one. */
  address: string;
  /** Why it did not open. */
  why?: string;
}

/** Where a page's link leads. The page has no address of its own, so a relative one leads nowhere. */
export function pageLinkTarget(href: string): { kind: 'web' | 'app'; url: string } | { kind: 'none'; why: string } {
  const raw = href.trim();
  if (raw.length > MAX_HREF) return { kind: 'none', why: `The address is longer than ${count(MAX_HREF)} characters.` };
  let url: URL;
  try {
    url = new URL(raw.startsWith('//') ? `https:${raw}` : raw);
  } catch {
    return { kind: 'none', why: 'It is not a full web address, and this page has none of its own to complete it with.' };
  }
  if (isWebLink(url.href)) return { kind: 'web', url: url.href };
  if (url.protocol === 'javascript:') return { kind: 'none', why: 'A script in a link does not run in a page shown here. A button in the page can do this.' };
  if (url.protocol === 'mailto:' || url.protocol === 'tel:') return { kind: 'app', url: url.href };
  return { kind: 'none', why: `Links that start with "${url.protocol}" are not opened from a page.` };
}

/** Opens an address; resolves to why it did not, or null. False: the user is being asked what to do with it, so nothing is said under the page. */
export type OpenPageLink = (to: { kind: 'web' | 'app'; url: string }, link: PageLink) => Promise<string | null | false>;

/** Opens a followed link: the window's way for the host it came from, or `via` another. `userActive`: the browser's own word that the user just acted in this window. Null: the user is asked elsewhere. */
export async function followPageLink(link: PageLink, via: LinkOrigin | OpenPageLink,
  userActive: boolean = navigator.userActivation?.isActive ?? true): Promise<LinkOutcome | null> {
  if (!userActive) return notNow(link);
  const to = pageLinkTarget(link.href);
  const address = short(to.kind === 'none' ? link.href.trim() : to.url);
  if (to.kind === 'none') return { opened: false, address, why: to.why };
  const why = typeof via === 'function' ? await via(to, link)
    : to.kind === 'app' ? await openInSystemApp(to.url)
    : await openLink(to.url, via, link.middle ? 'system' : targetFromModifiers(link));
  if (why === false) return null;
  return why ? { opened: false, address, why } : { opened: true, address };
}

/** Not taken as the user's own act, or too many at once. */
export function notNow(link: PageLink): LinkOutcome {
  return { opened: false, address: short(link.href.trim()), why: 'Press it once more to open it.' };
}

function short(address: string): string {
  return address.length > 300 ? `${address.slice(0, 300)}\u2026` : address;
}
