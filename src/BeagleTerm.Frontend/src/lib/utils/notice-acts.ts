/**
 * What a notice's controls do, wherever the notice is shown — the rail's queue (ProjectNotices) and
 * the desktop's notice column (NoticeColumn). One copy, so the two cannot disagree on what pressing
 * an action or opening a page does.
 */
import type { Notice } from '$lib/stores/posts.svelte';
import { notices } from '$lib/stores/posts.svelte';
import { noticeHeadline } from '$lib/stores/post-model';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { goToTerminal } from './post-owner';
import type { OverlayManager } from '$lib/stores/overlay-manager.svelte';

const OPEN_TERMINAL = 'open-terminal:';

/** What the window does itself when an action is pressed; the press is reported to the poster either way. */
export type WindowEffect = { open: 'file'; path: string; line: number | null } | { open: 'terminal'; processId: string } | null;

/**
 * The window performs two: `open-file:<path>[:<line>]` (it opens the file in the viewer, through the posting
 * terminal's host) and `open-terminal:<process id>` (it goes to that terminal; the daemon settled which when it was posted). `command:` is never run by the window — the poster hears the
 * press and runs it — and `open-panel:` / `event` are reported only.
 */
export function windowEffectOf(effect: string): WindowEffect {
  if (effect.startsWith(OPEN_TERMINAL)) return { open: 'terminal', processId: effect.slice(OPEN_TERMINAL.length) };
  if (!effect.startsWith('open-file:')) return null;
  const rest = effect.slice('open-file:'.length);
  const m = /^(.*):(\d+)$/.exec(rest);
  // A Windows drive letter ("C:\x") is a path, not a line.
  if (m && m[1].length > 1) return { open: 'file', path: m[1], line: Number(m[2]) };
  return rest ? { open: 'file', path: rest, line: null } : null;
}

export { noticeHeadline };

/**
 * The TL;DR line under a headline in a narrow place (the rail's queue): the poster's summary when the
 * notice also has a title it differs from. Null otherwise — the row then shows the headline alone,
 * never the body, which is read in the notice column.
 */
export function noticeTldr(n: Notice): string | null {
  const s = n.summary?.trim();
  return s && n.title && s !== n.title.trim() ? s : null;
}

export const KIND_WORD: Record<Notice['kind'], string> = { update: 'Update', answer: 'Answer', action: 'Needs you' };

/** Whether a notice calls for the user to act: the daemon ends that by resolving it (pressed, answered, its poster gone). */
export const callsToAct = (n: Pick<Notice, 'kind' | 'resolved'>): boolean => n.kind === 'action' && !n.resolved;

/** The word for what a notice is now: a call to act that was handled needs nobody. */
export const kindWord = (n: Pick<Notice, 'kind' | 'resolved'>): string =>
  n.kind === 'action' && n.resolved ? 'Notice' : KIND_WORD[n.kind];

/** The overlay manager's two calls a notice uses to open a file in the viewer. */
export type NoticeViewerHost = Pick<OverlayManager, 'getOrCreateOverlay' | 'openViewer'>;

/**
 * Opens a path in the viewer through the posting terminal's host: its terminal must be on an open
 * desktop, since that is the only session that can read that host's files. False when it is not.
 */
export function openOnNoticeHost(n: Notice, path: string, overlays: NoticeViewerHost | undefined): boolean {
  const pane = n.from.processId ? desktopStore.locateDaemonProcessPane(n.from.processId) : undefined;
  if (!pane || !overlays) return false;
  overlays.openViewer(overlays.getOrCreateOverlay(pane.desktopId), path, { ownerProcessId: pane.processId });
  return true;
}

/** Presses an action: reported to the poster, then the window's own effect. Resolves to an error text or null. */
export async function pressNoticeAction(n: Notice, actionId: string, effect: string, overlays: NoticeViewerHost | undefined): Promise<string | null> {
  const refused = await notices.press(n, actionId);
  if (refused) return refused;
  const fx = windowEffectOf(effect);
  if (fx?.open === 'terminal')
    return goToTerminal({ processId: fx.processId, name: n.terminal?.processId === fx.processId ? n.terminal.name : null });
  if (fx?.open === 'file' && !openOnNoticeHost(n, fx.path, overlays)) return 'Its terminal is not on an open desktop, so the file cannot be opened here.';
  return null;
}

/**
 * A notice's HTML page: in the viewer when its host's terminal is on screen (resolves to `viewer`),
 * otherwise fetched to be shown sandboxed in place (resolves to the HTML), or null when it could not
 * be loaded.
 */
export async function openNoticePage(n: Notice, overlays: NoticeViewerHost | undefined): Promise<{ viewer: true } | { html: string } | null> {
  if (n.htmlPath && openOnNoticeHost(n, n.htmlPath, overlays)) return { viewer: true };
  const got = await notices.get(n);
  return got?.html ? { html: got.html } : null;
}

/** The word a notice's meta line says about its state: `handled` once resolved, `read` once read, else nothing. */
export function noticeStateWord(n: Pick<Notice, 'readAt' | 'resolved'>): 'handled' | 'read' | null {
  if (n.resolved) return 'handled';
  return n.readAt ? 'read' : null;
}
