/**
 * Program Edit rounds the user has opened in a desktop's editor overlay (docs/protocols/program-edit.md, The edit):
 * which round the editor answers, whether it was saved, and whether a conflict is standing. Closing the editor ends
 * the round — `conflict` when the file changed underneath and the user did not overwrite it, else `saved` when it was
 * saved at least once, else `cancelled` — reported to the daemon through `post:answer`, which re-reads the file
 * itself for what the program hears. The editor is never opened on its own: only from the round's card.
 *
 * The link is a binding, persisted with the editor's attachment row (`payload.round`, recorded by the overlay manager
 * through {@link editRounds.linkFor}), so a reload reopens the editor still answering its round — the round lives on
 * in the daemon while the window reloads, and an editor that came back unbound would end it as nobody's.
 */
// Types only: the overlay manager imports this module, and must not pull the posts store (and its wire
// subscriptions) in with it. The posts store hands over how to answer a round (useAnswerer) when it loads.
import type { Post, PostAnswerInput } from './posts.svelte';
import { desktopStore } from './desktop.svelte';
import type { OverlayManager } from './overlay-manager.svelte';

/** An editor's link to the edit round it answers: what is persisted, and all that closing it needs. */
export interface EditRoundLink {
  /** The round's post, on its host (post ids are per host). */
  postId: string;
  hostKey: string;
  /** The protocol id (`e_…`), for the record. */
  roundId: string;
  path: string;
  saved: boolean;
  /** A conflict is standing: the file changed underneath and the user has not overwritten or reloaded. */
  conflict: boolean;
}

export type EditOutcome = 'saved' | 'cancelled' | 'conflict';

/** Answers a round by its link. Resolves to a refusal, or null. */
export type EditRoundAnswerer = (link: EditRoundLink, input: PostAnswerInput) => Promise<string | null>;

let answerer: EditRoundAnswerer | null = null;
const byDesktop = new Map<string, EditRoundLink>();
const listeners = new Set<(desktopId: string) => void>();
/** Bumped on every link change: what makes `answers` reactive for the editor's conflict choices. */
let version = $state(0);

function changed(desktopId: string): void {
  version += 1;
  for (const l of listeners) l(desktopId);
}

/** The outcome closing the editor reports: a standing conflict outranks an earlier save (the file is not theirs now). */
export function outcomeOf(link: Pick<EditRoundLink, 'saved' | 'conflict'>): EditOutcome {
  return link.conflict ? 'conflict' : link.saved ? 'saved' : 'cancelled';
}

/** The link a persisted editor payload carries (`payload.round`), or null. */
export function linkFromPayload(raw: unknown, path: string): EditRoundLink | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  if (typeof r.postId !== 'string' || typeof r.hostKey !== 'string' || typeof r.roundId !== 'string') return null;
  // A link is to ONE file: a payload whose path moved on (save-as) answers nothing.
  if (typeof r.path === 'string' && r.path !== path) return null;
  return { postId: r.postId, hostKey: r.hostKey, roundId: r.roundId, path, saved: r.saved === true, conflict: r.conflict === true };
}

export type EditRoundHost = Pick<OverlayManager, 'getOrCreateOverlay' | 'openEditor' | 'openViewer'>;

function paneOf(post: Post, overlays: EditRoundHost | undefined) {
  const pane = post.from.processId ? desktopStore.locateDaemonProcessPane(post.from.processId) : undefined;
  return pane && overlays ? pane : undefined;
}

const NOT_ON_A_DESKTOP = 'Its terminal is not on an open desktop, so the file cannot be opened here.';

function answer(link: EditRoundLink, outcome: EditOutcome | 'opened'): void {
  if (!answerer) return;
  void answerer(link, { edit: { outcome } }).catch(() => {});
}

export const editRounds = {
  /** The posts store: how a round is answered by its link. */
  useAnswerer(fn: EditRoundAnswerer | null): void {
    answerer = fn;
  },

  /** Called with the desktop whose link changed (opened, saved, conflict, ended), so its attachment is re-recorded. */
  onChange(fn: (desktopId: string) => void): () => void {
    listeners.add(fn);
    return () => { listeners.delete(fn); };
  },

  /**
   * The user opens an edit round (or a file offer) from its card: the editor (an offer of a file: the viewer, at its
   * line) over the asking terminal's desktop, bound to that terminal's host. Null when it opened; else why not.
   */
  open(post: Post, overlays: EditRoundHost | undefined): string | null {
    const round = post.round;
    if (!round?.path) return 'Nothing to open.';
    const pane = paneOf(post, overlays);
    if (!pane || !overlays) return NOT_ON_A_DESKTOP;
    const overlay = overlays.getOrCreateOverlay(pane.desktopId);
    const link: EditRoundLink = {
      postId: post.id, hostKey: post.hostKey, roundId: round.id, path: round.path, saved: false, conflict: false
    };
    if (round.protocol === 'offer') {
      overlays.openViewer(overlay, round.path, { ownerProcessId: pane.processId });
      answer(link, 'opened');
      return null;
    }
    // One editor per desktop: a round it was answering ends as closing it would have ended it.
    const prev = byDesktop.get(pane.desktopId);
    if (prev && !(prev.postId === link.postId && prev.hostKey === link.hostKey)) answer(prev, outcomeOf(prev));
    // Linked BEFORE the editor opens, so the attachment it records carries the round.
    if (prev?.postId !== link.postId || prev.hostKey !== link.hostKey) {
      byDesktop.set(pane.desktopId, link);
      version += 1;
    }
    overlays.openEditor(overlay, round.path, {
      ownerProcessId: pane.processId, line: round.line ?? undefined, column: round.column ?? undefined, focus: true, forRound: true
    });
    return null;
  },

  /** Opens the offer's file in the viewer (from a diff), answering nothing. */
  view(post: Post, overlays: EditRoundHost | undefined): string | null {
    const round = post.round;
    if (!round?.path) return 'Nothing to open.';
    const pane = paneOf(post, overlays);
    if (!pane || !overlays) return NOT_ON_A_DESKTOP;
    overlays.openViewer(overlays.getOrCreateOverlay(pane.desktopId), round.path, { ownerProcessId: pane.processId });
    return null;
  },

  /** The link the editor on a desktop answers, for its attachment row (`payload.round`); undefined when none. */
  linkFor(desktopId: string | null | undefined, path: string | null): EditRoundLink | undefined {
    const r = desktopId ? byDesktop.get(desktopId) : undefined;
    return r && r.path === path ? { ...r } : undefined;
  },

  /** A reload reopened a recorded editor whose payload carried a round: the editor answers it again. */
  restore(desktopId: string, path: string, raw: unknown): void {
    const link = linkFromPayload(raw, path);
    if (!link) return;
    byDesktop.set(desktopId, link);
    version += 1;
  },

  /** The editor on a desktop saved a file: if it is the round's, the round has been saved, and any conflict is over. */
  saved(desktopId: string | null | undefined, path: string): void {
    const r = desktopId ? byDesktop.get(desktopId) : undefined;
    if (!r || r.path !== path) return;
    r.saved = true;
    r.conflict = false;
    changed(desktopId!);
  },

  /** The editor on a desktop raised (or settled — reloaded, overwrote) a conflict on the round's file. */
  conflict(desktopId: string | null | undefined, path: string, standing: boolean): void {
    const r = desktopId ? byDesktop.get(desktopId) : undefined;
    if (!r || r.path !== path || r.conflict === standing) return;
    r.conflict = standing;
    changed(desktopId!);
  },

  /** Whether the editor on a desktop answers a round (it then offers to end the round on a conflict). */
  answers(desktopId: string | null | undefined, path: string | null): boolean {
    void version;
    return editRounds.linkFor(desktopId, path) !== undefined;
  },

  /**
   * The user ends the round from the conflict instead of overwriting or reloading: the program hears `conflict`, and
   * the editor stays open over their draft (spec: their text stays a draft), no longer answering anything.
   */
  endInConflict(desktopId: string | null | undefined, path: string): void {
    const r = desktopId ? byDesktop.get(desktopId) : undefined;
    if (!r || r.path !== path) return;
    byDesktop.delete(desktopId!);
    answer(r, 'conflict');
    changed(desktopId!);
  },

  /** The editor on a desktop closed (or moved to another file): the round it answered ends. */
  closed(desktopId: string | null | undefined, path: string | null): void {
    const r = desktopId ? byDesktop.get(desktopId) : undefined;
    if (!r || (path !== null && r.path !== path)) return;
    byDesktop.delete(desktopId!);
    version += 1;
    answer(r, outcomeOf(r));
  },

  /** Test seam. */
  reset(): void {
    byDesktop.clear();
    listeners.clear();
    answerer = null;
  }
};
