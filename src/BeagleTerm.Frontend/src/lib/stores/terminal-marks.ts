/**
 * The facts behind a terminal's marks — questions waiting for the user, messages its agent has not read, its CPU and
 * memory — from the stores that hold them, for every view that draws one. The rules are elsewhere and each has one
 * owner: what still asks is `surfaceWaits` / `askingPostsOf`, what is unread is the daemon's count.
 */
import type { DesktopProcess } from '$lib/types/desktop';
import type { ContextMenuItem } from '$lib/components/ContextMenu.svelte';
import { desktopStore } from './desktop.svelte';
import { messagesPopover, type MessagesOwner } from './messages-popover.svelte';
import { posts, type Post } from './posts.svelte';
import { processActivity } from './process-activity.svelte';
import { processMessages } from './process-messages.svelte';
import { projectSummaryStore } from './project-summary.svelte';
import { surfaces, type Surface } from './surfaces.svelte';
import { surfaceWaits } from './interview-popup.svelte';
import { noticeColumn, surfaceItemKey } from './notice-column.svelte';
import { isTakenOut } from './pane-tab-peel';
import { anyNew, askingPostsOf } from '$lib/utils/post-placement';
import { openSurfaceInPanel, openPostInColumn, surfaceRoute } from '$lib/utils/post-open';
import { unreadWords } from '$lib/utils/unread-messages';

/** The daemon process ids one desktop process stands for: its own terminal, and the live ones inside its transcript. */
export function terminalIdsOf(process: Pick<DesktopProcess, 'id' | 'daemonProcessId'>): string[] {
  return [...new Set([process.daemonProcessId, ...desktopStore.liveInlineDaemonIds(process.id)].filter((x): x is string => !!x))];
}

export interface WaitingAsks {
  /** Posts that still take an answer, oldest first. */
  posts: Post[];
  /** Questions on a host from before posts: its surfaces. */
  surfaces: Surface[];
  count: number;
  /** One of them was not seen yet: the marks may move. */
  fresh: boolean;
}

/** What a process asks that the user has not answered yet. One question is one, whichever form it has. */
export function asksWaiting(process: Pick<DesktopProcess, 'id' | 'daemonProcessId'>): WaitingAsks {
  const asking = askingPostsOf(posts.all, [process.daemonProcessId]);
  const old = surfaces.forProcess(process.id, undefined, process.daemonProcessId)
    .filter((s) => surfaceWaits(s) && surfaceRoute(s) !== 'post');
  return { posts: asking, surfaces: old, count: asking.length + old.length, fresh: old.length > 0 || anyNew(asking) };
}

/**
 * The user pressed the way to a terminal (its rail row, its Inbox card, its dock card): what it asks opens beside it.
 * The terminal came forward alone, and a question posted while it was already on screen was never seen: the press that
 * looked like the way to it changed nothing.
 *
 * The oldest question of these terminals (daemon process ids) opens; one of theirs that is open already stays. The
 * keyboard goes where the press sent it, so nothing typed for the terminal lands in the question. One the user has in a pane of its
 * own stays there: going to it would lead away from the terminal that was pressed.
 */
export function revealAskOf(owners: readonly string[]): void {
  const asking = askingPostsOf(posts.all, owners);
  if (asking.length > 0) {
    const next = asking.find((p) => !isTakenOut(p));
    if (next && !asking.some((p) => noticeColumn.isShown(p))) openPostInColumn(next, { focus: false });
    return;
  }
  // A host from before posts: its question is a surface.
  const old = surfaces.all.find((s) => owners.includes(s.ownerProcessId) && surfaceWaits(s) && surfaceRoute(s) !== 'post' && !isTakenOut(surfaceItemKey(s)));
  if (old) openSurfaceInPanel(old, { focus: false });
}

/** A terminal's own CPU and memory from its project's summary (the daemon measured its process tree). */
export function usageOf(daemonProcessId: string | undefined): { cpuPercent?: number | null; rssBytes?: number | null } | undefined {
  if (!daemonProcessId) return undefined;
  for (const h of projectSummaryStore.hosts)
    for (const p of h.summary?.projects ?? []) {
      const t = p.terminals?.find((x) => x.processId === daemonProcessId);
      if (t) return t;
    }
  return undefined;
}

/** Opens what waits for these terminals, from the mark (or row) that was pressed. */
export function openMessages(ids: readonly string[], title: string, from: HTMLElement | null): void {
  // Only the ones with something unread: a desktop of twenty terminals is not twenty questions to its daemon.
  const owners: MessagesOwner[] = ids.filter((id) => processMessages.unread(id) > 0)
    .map((processId) => ({ processId, name: processActivity.nameOf(processId)?.name ?? title }));
  messagesPopover.open(owners, title, from);
}

/** The menu line that offers the same from the keyboard; none when nothing waits. */
export function messagesMenuItem(ids: readonly string[], title: string, from: () => HTMLElement | null): ContextMenuItem[] {
  const n = processMessages.unread(ids);
  return n === 0 ? [] : [{ label: `Show ${unreadWords(n)}`, testId: 'show-messages', action: () => openMessages(ids, title, from()) }];
}
