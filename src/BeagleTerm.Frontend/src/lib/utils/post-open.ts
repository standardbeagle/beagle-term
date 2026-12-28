/**
 * Opening a post: always in the window's one panel (NoticeColumn). Called by a terminal's marker, the Inbox, the rail and the
 * interview button, each a click: what opens the panel without one is NoticeFrame's, which never moves the keyboard. Where a post
 * may show is post-placement.ts's decision.
 */
import { posts, type Post } from '$lib/stores/posts.svelte';
import { surfaces, type Surface } from '$lib/stores/surfaces.svelte';
import { noticeColumn, surfaceItemKey } from '$lib/stores/notice-column.svelte';
import { planView } from '$lib/stores/plan-view.svelte';
import { hostKeyOfRoute } from '$lib/stores/host-links.svelte';
import { postOfSurface, routeSurface, type SurfaceRoute } from './post-placement';

/** The host a surface lives on (its connection key). */
export function surfaceHostKey(s: Pick<Surface, 'sessionManagerId'>): string {
  return hostKeyOfRoute(s.sessionManagerId) ?? 'local';
}

/** Where a surface goes on this window (post-placement.ts, with the host's fact filled in). */
export function surfaceRoute(s: Surface): SurfaceRoute {
  return routeSurface(s, posts.keepsPosts(surfaceHostKey(s)));
}

/** Opens a post in the panel, read, and — the user asked for it — moves the keyboard into it. `from`: the control pressed, to come back to. */
export function openPostInColumn(p: Post, opts: { focus?: boolean; from?: HTMLElement | null } = {}): void {
  // The panel stands beside the desktops, which a planning page hides.
  planView.close();
  const here = noticeColumn.open(p);
  void posts.markRead([p]);
  if (here && opts.focus !== false) noticeColumn.enter(opts.from);
}

/**
 * Opens the post a surface is (its owner, its id), in the column. False when the surface is not a post on
 * this window: an old host, or not posted yet.
 */
export function openSurfacePost(ownerProcessId: string, surfaceId: string, from?: HTMLElement | null): boolean {
  const s = surfaces.all.find((x) => x.ownerProcessId === ownerProcessId && x.id === surfaceId);
  const host = s ? surfaceHostKey(s) : null;
  if (s && surfaceRoute(s) !== 'post') return false;
  const p = host
    ? postOfSurface([...posts.all, ...posts.closed], host, ownerProcessId, surfaceId)
    : [...posts.all, ...posts.closed].find((x) => x.from.processId === ownerProcessId && x.surface?.id === surfaceId);
  if (!p) return false;
  openPostInColumn(p, { from });
  return true;
}

/** Opens a surface that asks (an interview, a review) in the panel: its post, or on a host from before posts the surface itself. */
export function openSurfaceInPanel(s: Pick<Surface, 'ownerProcessId' | 'id'>, opts: { focus?: boolean; from?: HTMLElement | null } = {}): void {
  if (openSurfacePost(s.ownerProcessId, s.id, opts.from)) return;
  planView.close();
  if (noticeColumn.openOther(surfaceItemKey(s)) && opts.focus !== false) noticeColumn.enter(opts.from);
}
