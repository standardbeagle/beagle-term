/**
 * The large pages a surface or a notice shows, fetched from their host in parts (`page:read`; docs/features/surfaces.md,
 * Pages). A page is named by its SHA-256, so a copy already here is the page, whichever post or surface names it.
 *
 * The window and the phone share it: each gives its own `request`.
 */
import type { RpcOutcome } from './rpc';

/** A page the wire names instead of carrying. */
export interface PageRef {
  hash: string;
  bytes: number;
}

export type PageRequest = (method: string, payload: Record<string, unknown>) => Promise<RpcOutcome<unknown>>;
/** `none`: there is no page to read after all. */
export type PageResult = { html: string } | { error: string } | { none: true };
export type PageProgress = (received: number, bytes: number) => void;

export const MAX_PAGE_BYTES = 16 * 1024 * 1024;
/** What one window keeps of pages it has shown. */
export const MAX_KEPT_BYTES = 48 * 1024 * 1024;

export function parsePageRef(v: unknown): PageRef | null {
  if (!v || typeof v !== 'object') return null;
  const { hash, bytes } = v as { hash?: unknown; bytes?: unknown };
  return typeof hash === 'string' && /^[0-9a-f]{64}$/.test(hash) && typeof bytes === 'number' && bytes > 0 && bytes <= MAX_PAGE_BYTES
    ? { hash, bytes }
    : null;
}

/** A lost connection is waited for this long, counted from the last part that came: a page half here is not begun again. */
export const RETRY_EVERY_MS = 1_500;
const RETRIES = 20;

export function createPages(limits = { kept: MAX_KEPT_BYTES }, pause = (ms: number) => new Promise<void>((r) => setTimeout(r, ms))) {
  /** Oldest use first. */
  const kept = new Map<string, { html: string; bytes: number }>();
  const fetching = new Map<string, { result: Promise<PageResult>; progress: Set<PageProgress> }>();

  function keep(ref: PageRef, html: string) {
    kept.delete(ref.hash);
    kept.set(ref.hash, { html, bytes: ref.bytes });
    let total = 0;
    for (const p of kept.values()) total += p.bytes;
    for (const [hash, p] of kept) {
      if (total <= limits.kept || hash === ref.hash) break;
      kept.delete(hash);
      total -= p.bytes;
    }
  }

  async function fetchPage(ref: PageRef, route: string | null, request: PageRequest, progress: Set<PageProgress>): Promise<PageResult> {
    const whole = new Uint8Array(ref.bytes);
    let at = 0;
    let lost = 0;
    while (at < ref.bytes) {
      const outcome = await request('page:read', { ...(route ? { sessionManagerId: route } : {}), hash: ref.hash, offset: at });
      if (!outcome.ok) {
        if (outcome.error.code !== 'disconnected' || ++lost > RETRIES) return { error: outcome.error.message };
        await pause(RETRY_EVERY_MS);
        continue;
      }
      lost = 0;
      const { data, offset } = (outcome.value ?? {}) as { data?: unknown; offset?: unknown };
      const part = typeof data === 'string' ? Uint8Array.from(atob(data), (c) => c.charCodeAt(0)) : new Uint8Array();
      if (offset !== at || !part.length || at + part.length > ref.bytes) return { error: 'The page did not arrive whole.' };
      whole.set(part, at);
      at += part.length;
      for (const tell of progress) tell(at, ref.bytes);
    }
    return { html: new TextDecoder().decode(whole) };
  }

  return {
    /** The page, from here or from its host. `route`: a session manager on that host (null: this computer's). */
    async load(ref: PageRef, route: string | null, request: PageRequest, onProgress?: PageProgress): Promise<PageResult> {
      const have = kept.get(ref.hash);
      if (have) {
        keep(ref, have.html);
        return { html: have.html };
      }
      let going = fetching.get(ref.hash);
      if (!going) {
        const progress = new Set<PageProgress>();
        going = {
          progress,
          result: fetchPage(ref, route, request, progress)
            .catch((): PageResult => ({ error: 'The page could not be read.' }))
            .then((r) => {
              fetching.delete(ref.hash);
              if ('html' in r) keep(ref, r.html);
              return r;
            })
        };
        fetching.set(ref.hash, going);
      }
      if (onProgress) going.progress.add(onProgress);
      return going.result;
    },
    /** Test seam. */
    get size() {
      return kept.size;
    }
  };
}

export const pages = createPages();

/** What a post says of its page: a notice's own (`hasHtml`), or the one its surface showed. */
export interface PostWithPage {
  id: string;
  hasHtml: boolean;
  page: PageRef | null;
  updatedAt: string;
  surface: { hasPage: boolean; page: PageRef | null; data: Record<string, unknown> | null } | null;
}

/** A surface the window draws itself sends a page for the builds that cannot: that one is not to be read, a report beside it is. */
const isStandIn = (data: Record<string, unknown> | null | undefined): boolean => typeof data?.app === 'string' && data.report !== true;

/** Names a post's page, so what is up is fetched again when it is another one; null for a post without one to read. */
export function postPageKey(p: PostWithPage): string | null {
  const s = p.surface;
  if (s ? !s.hasPage || isStandIn(s.data) : !p.hasHtml) return null;
  return (s ? s.page : p.page)?.hash ?? `${p.id}\u0000${p.updatedAt}`;
}

/** Fetches a post's page: by the name the post gives it, or with the whole post, which an older host sends with the page in it. */
export async function loadPostPage(
  p: PostWithPage, route: string | null, method: 'post:get' | 'notice:get', request: PageRequest, onProgress?: PageProgress
): Promise<PageResult> {
  // A closed post's list entry leaves out what its surface was.
  let ref = p.surface ? (p.surface.data ? p.surface.page : null) : p.page;
  if (!ref) {
    const outcome = await request(method, { ...(route ? { sessionManagerId: route } : {}), id: p.id });
    if (!outcome.ok) return { error: outcome.error.message };
    type Whole = { html?: unknown; page?: unknown; surface?: { page?: unknown; data?: Record<string, unknown> | null } | null };
    const reply = outcome.value as { post?: Whole; notice?: Whole } | null;
    const whole = reply?.notice ?? reply?.post;
    if (isStandIn(whole?.surface?.data)) return { none: true };
    const html = whole?.surface ? whole.surface.data?.html : whole?.html;
    if (typeof html === 'string') return { html };
    ref = parsePageRef(whole?.surface ? whole.surface.page : whole?.page);
  }
  return ref ? pages.load(ref, route, request, onProgress) : { error: 'That page is no longer on its host.' };
}
