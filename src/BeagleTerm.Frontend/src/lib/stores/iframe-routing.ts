/**
 * Routes a PTY's request to show (or release) an embedded page to the overlay of the desktop the
 * PTY is on — `pty:iframe:request` / `pty:iframe:release`.
 *
 * Moved out of App.svelte's onMount (`.claude/rules/god-objects`) so the routing is a function of
 * its inputs and testable without mounting the app.
 */
import { flushSync } from 'svelte';
import { on } from '$lib/stores/messages';
import type { Desktop } from '$lib/types/desktop';
import type { IframeRequestPayload } from '$lib/types';

export interface IframeOverlay {
  iframeState: IframeRequestPayload | null;
}

export interface IframeOverlays {
  readonly overlayStates: Map<string, IframeOverlay>;
  readonly activeOverlay: IframeOverlay | null;
}

/**
 * The overlay a request belongs on: the desktop holding the PTY that asked, else the active one
 * (a request whose PTY this page does not know still has to show somewhere the user can see).
 */
export function overlayForIframeRequest(
  desktops: readonly Desktop[],
  overlays: IframeOverlays,
  sessionId: string
): IframeOverlay | null {
  for (const desktop of desktops) {
    const proc = desktop.processes.find((p) => p.sessionId === sessionId && p.type === 'pty');
    if (!proc) continue;
    const overlay = overlays.overlayStates.get(desktop.id);
    if (overlay) return overlay;
  }
  return overlays.activeOverlay;
}

/** Subscribes the two bus handlers. Returns the unsubscribes. */
export function subscribeIframeRouting(
  getDesktops: () => readonly Desktop[],
  overlays: IframeOverlays
): (() => void)[] {
  return [
    on<IframeRequestPayload>('pty:iframe:request', (payload) => {
      const overlay = overlayForIframeRequest(getDesktops(), overlays, payload.sessionId);
      if (!overlay) return;
      // A WS handler: mutate, then flush (flush-sync rule).
      overlay.iframeState = payload;
      flushSync();
    }),
    on<IframeRequestPayload>('pty:iframe:release', (payload) => {
      for (const [, overlay] of overlays.overlayStates) {
        if (overlay.iframeState?.sessionId === payload.sessionId) {
          overlay.iframeState = null;
          flushSync();
          return;
        }
      }
    })
  ];
}
