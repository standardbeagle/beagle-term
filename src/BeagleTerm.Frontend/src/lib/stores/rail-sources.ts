/**
 * The registration seam between the stores the rail reads and the rail itself (spec §2.5, §8).
 *
 * `rail-graph` reads `desktopStore`, so `desktopStore` cannot import it: membership, closes and the
 * chat slots that live in the overlay manager's per-desktop state reach the rail through here
 * instead. Every hook is a plain call into whatever is registered — nothing here derives anything.
 *
 * - `syncDesktops(ids)` is called from `setDesktops` and the two resets. The ids are remembered, so
 *   a graph registered after the desktops loaded starts from them.
 * - Chat slots are registered per desktop by the overlay manager, with a disposer. The getters
 *   are a plain Map, read synchronously; membership is MARKED in a `SvelteMap`, so a reader of one
 *   desktop's slots wakes when THAT desktop's registration comes or goes, and not for any other
 *   (`slotsOf(desktopId)`); the slot list itself is the overlay state's own per-desktop
 *   `$state.raw`. The mark is published in a microtask, never in the registering call: the
 *   overlay manager creates an overlay lazily from wherever it is first asked for one — App.svelte
 *   does it in a template `{@const}` — and a state write there throws `state_unsafe_mutation`,
 *   which took down every page load.
 * - `closeSummaryOf(id)` and `noteClosed(...)` let `desktopStore.closeDesktop` carry what was
 *   running into `desktop:close` (B6a) and tell the rail to show its Undo toast, whichever path
 *   closed the desktop (the row, a key, the menu, the window command).
 */
import { SvelteMap } from 'svelte/reactivity';
import type { AgentChatSlot } from './desktop-overlay.svelte';
import type { DesktopCloseSummary } from './desktop-shared';

export interface ClosedDesktopNote {
  id: string;
  name: string;
  summary: DesktopCloseSummary | null;
}

type SlotsGetter = () => readonly AgentChatSlot[];

const NO_SLOTS: readonly AgentChatSlot[] = Object.freeze([]);

function createRailSources() {
  let lastIds: readonly string[] = [];
  let syncHandler: ((ids: readonly string[]) => void) | null = null;
  let summaryHandler: ((desktopId: string) => DesktopCloseSummary | null) | null = null;
  const closedListeners = new Set<(note: ClosedDesktopNote) => void>();
  const chatGetters = new Map<string, SlotsGetter>();
  /** Reactive membership marks; written only from `publish`, outside any derived or template. */
  const chatMarks = new SvelteMap<string, number>();
  let markSeq = 0;
  const pending = new Set<string>();

  function publish(desktopId: string): void {
    if (pending.has(desktopId)) return;
    pending.add(desktopId);
    queueMicrotask(() => {
      if (!pending.delete(desktopId)) return; // reset() dropped it
      if (chatGetters.has(desktopId)) chatMarks.set(desktopId, ++markSeq);
      else chatMarks.delete(desktopId);
    });
  }

  return {
    /** Desktop membership changed. Remembered for a graph registered later. */
    syncDesktops(ids: readonly string[]): void {
      lastIds = [...ids];
      syncHandler?.(lastIds);
    },

    /** The graph's membership hook; called at once with the ids already known. Returns a disposer. */
    onSync(handler: (ids: readonly string[]) => void): () => void {
      syncHandler = handler;
      handler(lastIds);
      return () => {
        if (syncHandler === handler) syncHandler = null;
      };
    },

    get desktopIds(): readonly string[] {
      return lastIds;
    },

    /** The overlay manager registers one desktop's chat slots. Returns the disposer. */
    registerChats(desktopId: string, getter: SlotsGetter): () => void {
      chatGetters.set(desktopId, getter);
      publish(desktopId);
      return () => {
        if (chatGetters.get(desktopId) !== getter) return;
        chatGetters.delete(desktopId);
        publish(desktopId);
      };
    },

    /** Every registered desktop's open chats, for the rail's chat relay. */
    *allSlots(): Iterable<readonly [string, readonly AgentChatSlot[]]> {
      for (const _ of chatMarks.keys()) void _; // depend on membership
      for (const [desktopId, getter] of chatGetters) yield [desktopId, getter()];
    },

    /** One desktop's open chats. Reactive per desktop: registration and the slot list itself. */
    slotsOf(desktopId: string): readonly AgentChatSlot[] {
      chatMarks.get(desktopId); // depend on this desktop's registration
      return chatGetters.get(desktopId)?.() ?? NO_SLOTS;
    },

    provideCloseSummary(handler: (desktopId: string) => DesktopCloseSummary | null): () => void {
      summaryHandler = handler;
      return () => {
        if (summaryHandler === handler) summaryHandler = null;
      };
    },

    /** What was live and blocked on a desktop, by node kind; null when the rail cannot say. */
    closeSummaryOf(desktopId: string): DesktopCloseSummary | null {
      return summaryHandler?.(desktopId) ?? null;
    },

    onClosed(listener: (note: ClosedDesktopNote) => void): () => void {
      closedListeners.add(listener);
      return () => closedListeners.delete(listener);
    },

    noteClosed(note: ClosedDesktopNote): void {
      for (const l of closedListeners) l(note);
    },

    /** Test seam. */
    reset(): void {
      lastIds = [];
      syncHandler = null;
      summaryHandler = null;
      closedListeners.clear();
      chatGetters.clear();
      pending.clear();
      chatMarks.clear();
    }
  };
}

export const railSources = createRailSources();
