/**
 * Program Edit rounds the user has opened in a desktop's editor overlay (docs/protocols/program-edit.md, The edit):
 * which round the editor answers, and whether it was saved. Closing the editor ends the round — `saved` when it was
 * saved at least once, else `cancelled` — reported to the daemon through `post:answer`, which re-reads the file
 * itself for what the program hears. The editor is never opened on its own: only from the round's card.
 */
// Types only: the overlay manager imports this module, and must not pull the posts store (and its wire
// subscriptions) in with it. The card that opens a round hands over how to answer it.
import type { Post, PostAnswerInput } from './posts.svelte';
import { desktopStore } from './desktop.svelte';
import type { OverlayManager } from './overlay-manager.svelte';

type Answer = (post: Post, input: PostAnswerInput) => Promise<string | null>;

interface OpenRound {
  post: Post;
  answer: Answer;
  path: string;
  saved: boolean;
}

const byDesktop = new Map<string, OpenRound>();

export type EditRoundHost = Pick<OverlayManager, 'getOrCreateOverlay' | 'openEditor' | 'openViewer'>;

export const editRounds = {
  /**
   * The user opens an edit round (or an offer) from its card: the editor (an offer of a file: the viewer, at its
   * line) over the asking terminal's desktop, bound to that terminal's host. Null when it opened; else why not.
   */
  open(post: Post, overlays: EditRoundHost | undefined, answer: Answer): string | null {
    const round = post.round;
    if (!round?.path) return 'Nothing to open.';
    const pane = post.from.processId ? desktopStore.locateDaemonProcessPane(post.from.processId) : undefined;
    if (!pane || !overlays) return 'Its terminal is not on an open desktop, so the file cannot be opened here.';
    const overlay = overlays.getOrCreateOverlay(pane.desktopId);
    if (round.protocol === 'offer') {
      overlays.openViewer(overlay, round.path, { ownerProcessId: pane.processId });
      void answer(post, { edit: { outcome: 'opened' } });
      return null;
    }
    overlays.openEditor(overlay, round.path, {
      ownerProcessId: pane.processId, line: round.line ?? undefined, column: round.column ?? undefined, focus: true
    });
    byDesktop.set(pane.desktopId, { post, answer, path: round.path, saved: false });
    return null;
  },

  /** The editor on a desktop saved a file: if it is the round's, the round has been saved. */
  saved(desktopId: string | null | undefined, path: string): void {
    const r = desktopId ? byDesktop.get(desktopId) : undefined;
    if (r && r.path === path) r.saved = true;
  },

  /** The editor on a desktop closed (or moved to another file): the round it answered ends. */
  closed(desktopId: string | null | undefined, path: string | null): void {
    const r = desktopId ? byDesktop.get(desktopId) : undefined;
    if (!r || (path !== null && r.path !== path)) return;
    byDesktop.delete(desktopId!);
    void r.answer(r.post, { edit: { outcome: r.saved ? 'saved' : 'cancelled' } });
  },

  /** Test seam. */
  reset(): void {
    byDesktop.clear();
  }
};
