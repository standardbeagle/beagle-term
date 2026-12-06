/**
 * Where the terminal that asked a post is: what a card's "Show terminal" link brings forward. Kept apart
 * from post-open.ts, which every terminal's strip loads, because it reads the desktop store.
 */
import type { Post } from '$lib/stores/posts.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';

/** The desktop and pane holding the post's owner, or undefined when it is not on a desktop. */
export function locateOwner(p: Pick<Post, 'from'>): { desktopId: string; processId: string } | undefined {
  return p.from.processId ? desktopStore.locateDaemonProcessPane(p.from.processId) : undefined;
}
