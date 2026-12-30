/**
 * The live panes of each desktop: which processes show at once, and where (pane-layout.ts).
 *
 * A desktop's `paneLayout` is a tree over its process ids. It is SHOWN while the foreground process
 * is one of its panes and it holds two or more; foregrounding a process outside it shows that
 * process alone and keeps the layout, so coming back to any pane brings the whole arrangement back
 * (a tmux window, in effect). The foreground is the focused pane — the one the command input and
 * the keyboard address.
 *
 * Persisted with the desktop, on the host that owns it: one attachment row per desktop, kind
 * `panes`, payload `{ layout }` (LayoutService stores a kind's payload verbatim and verifies only
 * session kinds, so this needs no schema of its own). A layout from before (`beagle.split.<id>` in
 * this browser profile, the two-way split) is read once as a fallback.
 *
 * The two-way split API (splitWith / splitPairFor / splitRatio …) is kept for its callers and
 * expressed on the tree: a "split" is a layout of two.
 */
import type { Desktop } from '$lib/types/desktop';
import {
  applyPreset, hasPane, heirOf, leaves, MAX_PANES, moveBorder, neighbor, parsePaneLayout, pinSplit, prunePanes, removePane,
  replacePane, resizePane, setPaneShare, splitPane, swapPanes, toggleZoom, unpinSplit,
  type Direction, type LayoutPreset, type PaneLayout, type SplitDir, type SplitOptions
} from '$lib/utils/pane-layout';

export const PANES_ATTACHMENT_KIND = 'panes';
export const panesAttachmentId = (desktopId: string) => `panes:${desktopId}`;

export interface DesktopPanesDeps {
  getDesktops(): Desktop[];
  updateDesktop(id: string, updater: (d: Desktop) => Desktop): void;
  send(type: string, payload: Record<string, unknown>): void;
  storage?: Pick<Storage, 'getItem' | 'removeItem'> | null;
  /**
   * A docked process is never a pane (dock.svelte.ts): it is pruned from what is drawn even before
   * the tree that still names it is next written.
   */
  isDocked?(desktopId: string, processId: string): boolean;
}

const LEGACY_SPLIT_KEY = 'beagle.split.';

export function createDesktopPanes(deps: DesktopPanesDeps) {
  const storage = deps.storage === undefined ? safeLocalStorage() : deps.storage;
  const find = (id: string) => deps.getDesktops().find((d) => d.id === id);

  /** The two-way split this browser profile remembered for a desktop, as a layout. Read once. */
  function legacyLayout(d: Desktop): PaneLayout | null {
    try {
      const raw = storage?.getItem(LEGACY_SPLIT_KEY + d.id);
      if (!raw) return null;
      const v = JSON.parse(raw) as { partner?: unknown; anchor?: unknown; ratio?: unknown };
      const partner = typeof v.partner === 'string' ? v.partner : null;
      const anchor = typeof v.anchor === 'string' ? v.anchor : d.foregroundProcessId;
      if (!partner || !anchor || partner === anchor) return null;
      const ids = d.processes.map((p) => p.id);
      if (!ids.includes(partner) || !ids.includes(anchor)) return null;
      // Positional, as the two-way split was: the earlier process on the left.
      const [left, right] = ids.indexOf(anchor) <= ids.indexOf(partner) ? [anchor, partner] : [partner, anchor];
      const ratio = typeof v.ratio === 'number' && Number.isFinite(v.ratio) ? v.ratio : 0.5;
      return splitPane(null, left, right, { dir: 'h', share: 1 - ratio });
    } catch {
      return null;
    }
  }

  /** A desktop's layout, pruned to the processes it still has. */
  function layoutOf(d: Desktop): PaneLayout | null {
    const stored = d.paneLayout !== undefined ? d.paneLayout : legacyLayout(d);
    const ids = new Set(d.processes.map((p) => p.id));
    return prunePanes(stored, (id) => ids.has(id) && !deps.isDocked?.(d.id, id));
  }

  /** The layout to draw: two or more panes, the foreground among them. */
  function visibleLayout(desktopId: string): PaneLayout | null {
    const d = find(desktopId);
    if (!d?.foregroundProcessId) return null;
    const layout = layoutOf(d);
    if (!layout || leaves(layout.root).length < 2 || !hasPane(layout, d.foregroundProcessId)) return null;
    return layout;
  }

  function visiblePanes(desktopId: string): string[] {
    return leaves(visibleLayout(desktopId)?.root);
  }

  function persist(desktopId: string, layout: PaneLayout | null) {
    try { storage?.removeItem(LEGACY_SPLIT_KEY + desktopId); } catch { /* best effort */ }
    if (layout && leaves(layout.root).length >= 2) {
      deps.send('desktop:recordAttachment', {
        desktopId, id: panesAttachmentId(desktopId), kind: PANES_ATTACHMENT_KIND, payload: { layout }
      });
    } else {
      deps.send('desktop:forgetAttachment', { id: panesAttachmentId(desktopId) });
    }
  }

  /** Replaces a desktop's layout. A layout of fewer than two panes is no layout. */
  function setLayout(desktopId: string, layout: PaneLayout | null, save = true) {
    if (!find(desktopId)) return;
    const next = layout && leaves(layout.root).length >= 2 ? layout : null;
    deps.updateDesktop(desktopId, (d) => ({ ...d, paneLayout: next }));
    if (save) persist(desktopId, next);
  }

  function change(desktopId: string, update: (layout: PaneLayout) => PaneLayout | null, save = true): boolean {
    const d = find(desktopId);
    const layout = d ? layoutOf(d) : null;
    if (!layout) return false;
    const next = update(layout);
    if (next === layout) return false;
    setLayout(desktopId, next, save);
    return true;
  }

  /**
   * Shows `processId` as a pane by splitting `targetId` (tmux split-window). A desktop with no
   * layout starts one from the target. Refused — false, a taskbar tab instead — past MAX_PANES.
   */
  function addPane(desktopId: string, processId: string, targetId: string | null, opts: SplitOptions = {}): boolean {
    const d = find(desktopId);
    if (!d || !d.processes.some((p) => p.id === processId)) return false;
    const current = layoutOf(d);
    if (hasPane(current, processId)) return true;
    const count = leaves(current?.root).length;
    if (count >= MAX_PANES) return false;
    // Split the target if it is a pane; a target outside the layout joins it only when there is no
    // layout yet (then it is the first pane). Otherwise the newest pane goes beside the foreground.
    const fg = d.foregroundProcessId;
    let target = targetId && d.processes.some((p) => p.id === targetId) ? targetId : fg;
    if (!target || target === processId) return false;
    let base = current;
    if (base && !hasPane(base, target)) {
      if (target === fg && count + 2 <= MAX_PANES) {
        // The target is on screen ALONE — not one of the layout's panes (a terminal just out of the
        // dock, a tab in front). Splitting the layout's last pane instead put the new pane where
        // nothing showed it (visibleLayout needs the foreground among the panes). The target joins
        // the layout, and the new pane goes beside it.
        base = splitPane(base, leaves(base.root).at(-1)!, target, { dir: 'h' });
      } else {
        target = fg && hasPane(base, fg) ? fg : leaves(base.root).at(-1)!;
      }
    }
    setLayout(desktopId, splitPane(base, target, processId, opts));
    return true;
  }

  /**
   * Moves `processId` to split `targetId` (tmux join-pane, and a pane dropped on another by drag):
   * a pane already in the layout leaves its place first — its space to its neighbours — so a move
   * within the layout never adds a pane. A process not yet a pane is added as `addPane` would.
   */
  function movePane(desktopId: string, processId: string, targetId: string, opts: SplitOptions = {}): boolean {
    const d = find(desktopId);
    if (!d || processId === targetId || !d.processes.some((p) => p.id === processId)) return false;
    if (!d.processes.some((p) => p.id === targetId)) return false;
    const current = layoutOf(d);
    if (!hasPane(current, processId)) return addPane(desktopId, processId, targetId, opts);
    const without = removePane(current, processId);
    if (!without || hasPane(without, targetId)) {
      setLayout(desktopId, splitPane(without, targetId, processId, opts));
      return true;
    }
    // The target is not one of the panes (shown alone): the layout loses the pane, then gains it.
    deps.updateDesktop(desktopId, (x) => ({ ...x, paneLayout: without }));
    return addPane(desktopId, processId, targetId, opts);
  }

  /** A process left the desktop: its pane goes, and its space to its neighbours. */
  function forgetProcess(desktopId: string, processId: string) {
    const d = find(desktopId);
    if (!d || !d.paneLayout || !hasPane(d.paneLayout, processId)) return;
    setLayout(desktopId, removePane(d.paneLayout, processId));
  }

  /**
   * Who takes the focus when `processId` leaves the desktop: its pane's heir (pane-layout `heirOf`)
   * while it is one of the panes on screen, else null — the caller's own fallback then applies.
   */
  function heirOfProcess(desktopId: string, processId: string): string | null {
    return heirOf(visibleLayout(desktopId), processId);
  }

  function replaceProcess(desktopId: string, oldId: string, newId: string) {
    change(desktopId, (l) => replacePane(l, oldId, newId));
  }

  const selectLayout = (desktopId: string, preset: LayoutPreset, mainShare?: number) =>
    change(desktopId, (l) => applyPreset(l, preset, mainShare));
  const swap = (desktopId: string, a: string, b: string) => change(desktopId, (l) => swapPanes(l, a, b));
  const zoom = (desktopId: string, id: string) => change(desktopId, (l) => toggleZoom(l, id));
  const resize = (desktopId: string, id: string, direction: Direction, amount: number) =>
    change(desktopId, (l) => resizePane(l, id, direction, amount));
  const setShare = (desktopId: string, id: string, dir: SplitDir, share: number) =>
    change(desktopId, (l) => setPaneShare(l, id, dir, share));
  /** A drag on a border; `save` once, on release. */
  const dragBorder = (desktopId: string, path: number[], index: number, position: number, save: boolean) =>
    change(desktopId, (l) => moveBorder(l, path, index, position), save);
  /** A drag begins: the split keeps what is on screen (`sizes`) and stops following focus. */
  const pinSplitAt = (desktopId: string, path: number[], sizes: readonly number[]) =>
    change(desktopId, (l) => pinSplit(l, path, sizes), false);
  /** The split goes back to following focus and activity (double-click on its border). */
  const unpinSplitAt = (desktopId: string, path: number[]) => change(desktopId, (l) => unpinSplit(l, path));
  const neighborOf = (desktopId: string, id: string, direction: Direction): string | null => {
    const layout = visibleLayout(desktopId);
    return layout ? neighbor(layout, id, direction) : null;
  };

  /** The stored layout, from a restore (the desktop's `panes` attachment). */
  function restore(desktopId: string, payload: unknown) {
    const layout = parsePaneLayout((payload as { layout?: unknown } | undefined)?.layout);
    deps.updateDesktop(desktopId, (d) => ({ ...d, paneLayout: layout }));
  }

  // --- The two-way split, on the tree ---------------------------------------------------------

  /** Show `processId` beside the foreground: a layout of two, or one more pane in a bigger one. */
  function splitWith(desktopId: string, processId: string) {
    const d = find(desktopId);
    const fg = d?.foregroundProcessId;
    if (!d || !fg || fg === processId || !d.processes.some((p) => p.id === processId)) return;
    const current = layoutOf(d);
    const panes = leaves(current?.root);
    // A stored layout without the foreground is not on screen (visibleLayout), so a partner that is
    // one of ITS panes is no reason to refuse: that left Ctrl+Alt+S doing nothing on a desktop
    // whose earlier split had moved on. Only a split already showing both is done.
    if (hasPane(current, processId) && hasPane(current, fg)) return;
    if (panes.length > 2 && hasPane(current, fg)) {
      addPane(desktopId, processId, fg, { dir: 'h' });
      return;
    }
    const ids = d.processes.map((p) => p.id);
    const [left, right] = ids.indexOf(fg) <= ids.indexOf(processId) ? [fg, processId] : [processId, fg];
    const ratio = panes.length === 2 ? splitRatio(desktopId) : 0.5;
    setLayout(desktopId, splitPane(null, left, right, { dir: 'h', share: 1 - ratio }));
  }

  function closeSplit(desktopId: string) {
    setLayout(desktopId, null);
  }

  function toggleSplit(desktopId: string) {
    const d = find(desktopId);
    if (!d) return;
    if (visibleLayout(desktopId)) {
      closeSplit(desktopId);
      return;
    }
    const fgIndex = d.processes.findIndex((p) => p.id === d.foregroundProcessId);
    if (fgIndex < 0) return;
    // The next process after it that can be a pane: paired with a docked one, the split was stored and never drawn.
    const partner = [...d.processes.slice(fgIndex + 1), ...d.processes.slice(0, fgIndex)]
      .find((p) => !deps.isDocked?.(desktopId, p.id));
    if (partner) splitWith(desktopId, partner.id);
  }

  /** The two panes (left first) of a desktop showing exactly two; null otherwise. */
  function splitPairFor(desktopId: string): { main: string; split: string } | null {
    const panes = visiblePanes(desktopId);
    return panes.length === 2 ? { main: panes[0], split: panes[1] } : null;
  }

  /** The first pane's share of a top-level split. */
  function splitRatio(desktopId: string): number {
    const d = find(desktopId);
    const root = d ? layoutOf(d)?.root : null;
    return root?.kind === 'split' ? root.sizes[0] : 0.5;
  }

  function setSplitRatio(desktopId: string, ratio: number, save = true) {
    const clamped = Math.min(0.8, Math.max(0.2, ratio));
    dragBorder(desktopId, [], 0, clamped, save);
  }

  return {
    layoutOf, visibleLayout, visiblePanes, setLayout, addPane, movePane, forgetProcess, heirOfProcess, replaceProcess,
    selectLayout, swap, zoom, resize, setShare, dragBorder, pinSplitAt, unpinSplitAt, neighborOf, restore,
    splitWith, closeSplit, toggleSplit, splitPairFor, splitRatio, setSplitRatio
  };
}

export type DesktopPanes = ReturnType<typeof createDesktopPanes>;

function safeLocalStorage(): Storage | null {
  try {
    return typeof localStorage === 'undefined' ? null : localStorage;
  } catch {
    return null;
  }
}
