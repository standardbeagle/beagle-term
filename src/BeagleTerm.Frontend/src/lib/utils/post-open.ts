/**
 * Opening a post: always in the post column (the desktop's notice column) — the one place posts live —
 * on the desktop the user is looking at. Called by a terminal's marker, the Inbox, the rail and the
 * interview button, each a click: nothing here runs on its own, so nothing here takes focus from a
 * terminal the user is typing in. Where a post may show is post-placement.ts's decision.
 *
 * The desktop store is loaded only when a post is opened: this module sits under every terminal's strip
 * (the marker), and the strip must not pull the whole desktop store into everything that draws one.
 */
import { tick } from 'svelte';
import { posts, type Post } from '$lib/stores/posts.svelte';
import { surfaces, type Surface } from '$lib/stores/surfaces.svelte';
import { noticeColumn } from '$lib/stores/notice-column.svelte';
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

/**
 * Opens a post in the active desktop's column, read, and — the user asked for it — moves focus to its card.
 * False when no desktop is open to show it beside.
 */
export async function openPostInColumn(p: Post, opts: { focus?: boolean } = {}): Promise<boolean> {
  const { desktopStore } = await import('$lib/stores/desktop.svelte');
  const desktopId = desktopStore.activeDesktopId;
  if (!desktopId) return false;
  // The column stands on the desktop, which a planning page hides.
  planView.close();
  noticeColumn.open(desktopId, p);
  if (!p.readAt) void posts.markRead([p]);
  if (opts.focus !== false) {
    void tick().then(() => {
      const card = [...document.querySelectorAll<HTMLElement>('[data-testid="notice-column"] [data-testid="post-card"]')]
        .find((el) => el.dataset.postId === p.id);
      card?.focus({ preventScroll: false });
      card?.scrollIntoView?.({ block: 'nearest' });
    });
  }
  return true;
}

/**
 * Opens the post a surface is (its owner, its id), in the column. False when the surface is not a post on
 * this window — an old host, or not posted yet — so the caller keeps the old placement.
 */
export function openSurfacePost(ownerProcessId: string, surfaceId: string): boolean {
  const s = surfaces.all.find((x) => x.ownerProcessId === ownerProcessId && x.id === surfaceId);
  const host = s ? surfaceHostKey(s) : null;
  if (s && surfaceRoute(s) !== 'post') return false;
  const p = host
    ? postOfSurface([...posts.all, ...posts.closed], host, ownerProcessId, surfaceId)
    : [...posts.all, ...posts.closed].find((x) => x.from.processId === ownerProcessId && x.surface?.id === surfaceId);
  if (!p) return false;
  void openPostInColumn(p);
  return true;
}
