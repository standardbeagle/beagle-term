/**
 * What a restore leaves for the OverlayManager, which owns the panels a chat or an editor opens in: it takes each entry
 * once, from an `$effect`.
 */
import type { PendingAgentRestore, PendingOverlayRestore } from './desktop-shared';

/**
 * Agent chats that survived a reload, keyed by the desktop that owned them, waiting for that
 * desktop's overlay to reopen them. See DesktopContext.setPendingAgentRestore.
 *
 * REACTIVE, and replaced rather than mutated on every write. It is filled asynchronously — the
 * restore first asks the host which recorded sessions are still alive — so it lands well after
 * the desktop list has settled. The OverlayManager consumes it from an `$effect`; with a plain
 * Map that effect had nothing to re-run on, and the chats stayed queued forever while the panel
 * never reappeared. In-place `set`/`delete` on a $state Map would have the same problem.
 */
let pendingAgentRestores = $state<Map<string, PendingAgentRestore[]>>(new Map());
/** See DesktopContext.noteAgentEnded. Taken by the OverlayManager, like the restores. */
let endedAgents = $state<string[]>([]);
/** See DesktopContext.noteOwnerBack. Taken by the OverlayManager too. */
let ownersBack = $state<{ processId: string; sessionManagerId: string }[]>([]);

/**
 * Editor/viewer overlays recorded against a desktop, waiting for its overlay state to reopen
 * them. Reactive for the same reason as pendingAgentRestores — the OverlayManager consumes from
 * an `$effect` — but filled synchronously during restore: a binding needs no liveness check.
 */
let pendingOverlayRestores = $state<Map<string, PendingOverlayRestore[]>>(new Map());

export const pendingRestores = {
  /** See DesktopContext.setPendingAgentRestore. */
  addAgent(desktopId: string, restore: PendingAgentRestore): void {
    const existing = pendingAgentRestores.get(desktopId) ?? [];
    pendingAgentRestores = new Map(pendingAgentRestores).set(desktopId, [...existing, restore]);
  },
  noteAgentEnded(sessionId: string): void { endedAgents = [...endedAgents, sessionId]; },
  noteOwnerBack(processId: string, sessionManagerId: string): void { ownersBack = [...ownersBack, { processId, sessionManagerId }]; },
  setOverlays(desktopId: string, restores: PendingOverlayRestore[]): void {
    pendingOverlayRestores = new Map(pendingOverlayRestores).set(desktopId, restores);
  },
  takeAgents(desktopId: string): PendingAgentRestore[] {
    // The `get` is what subscribes the OverlayManager's effect to this map, so a restore that
    // arrives later still wakes it. The write clears the entry, so each chat reopens once.
    const restores = pendingAgentRestores.get(desktopId);
    if (restores) {
      const next = new Map(pendingAgentRestores);
      next.delete(desktopId);
      pendingAgentRestores = next;
    }
    return restores ?? [];
  },
  takeOwnersBack(): { processId: string; sessionManagerId: string }[] {
    const back = ownersBack;
    if (back.length > 0) ownersBack = [];
    return back;
  },
  takeEndedAgents(): string[] {
    const ended = endedAgents;
    if (ended.length > 0) endedAgents = [];
    return ended;
  },
  takeOverlays(desktopId: string): PendingOverlayRestore[] {
    // The `get` subscribes the OverlayManager's effect; the write clears the entry so each
    // overlay reopens once. Same contract as takePendingAgentRestores.
    const restores = pendingOverlayRestores.get(desktopId);
    if (restores) {
      const next = new Map(pendingOverlayRestores);
      next.delete(desktopId);
      pendingOverlayRestores = next;
    }
    return restores ?? [];
  },
  reset(): void {
    pendingAgentRestores = new Map();
    endedAgents = [];
    ownersBack = [];
    pendingOverlayRestores = new Map();
  }
};
