/**
 * A terminal process brought up from the dock takes the whole content area.
 *
 * The dock card is a glance at a terminal nobody is looking at; clicking it undocks it and means
 * "show me that terminal", and a tile in front rendered as one inline block among the transcript, sized for
 * a transcript. Full screen is owned by the desktop's Terminal (it is a view of ONE block, and the
 * Terminal is the one that knows which blocks are mounted), so the dock does not set it: it asks,
 * and the Terminal of that desktop answers once it has the process's live terminal on screen.
 *
 * One pending request at most. A second activation replaces the first — the user asked for the
 * later one — and a request no Terminal can answer (the process has no live terminal) is dropped
 * by the Terminal that looked, so it cannot fire later out of nowhere.
 */
export interface PtyFillRequest {
  desktopId: string;
  processId: string;
}

let pending = $state<PtyFillRequest | null>(null);

export const ptyFillRequest = {
  /** The request waiting for a Terminal to answer it, if any. */
  get current(): PtyFillRequest | null {
    return pending;
  },
  request(desktopId: string, processId: string): void {
    pending = { desktopId, processId };
  },
  /** Clears the request, if it is still the one given (a newer one is left alone). */
  settle(request: PtyFillRequest): void {
    if (pending === request) pending = null;
  }
};
