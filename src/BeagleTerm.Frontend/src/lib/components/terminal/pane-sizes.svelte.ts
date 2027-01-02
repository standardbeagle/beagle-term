/** A pane layout as drawn: each pane's state, header, size and glance, its borders, and the way from pane to pane. */
import { activityClock } from '$lib/stores/activity-clock.svelte';
import { chatActivityState } from '$lib/stores/ai-chat.svelte';
import { centerFocus } from '$lib/stores/center-focus.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { interruptions } from '$lib/stores/interruptions.svelte';
import { paneHeaderFacts, type PaneHeaderFacts } from '$lib/stores/pane-header';
import { closeCliTab, cliCanLeave } from '$lib/stores/pane-tab-peel';
import { panelsOfPane } from '$lib/stores/panel-views.svelte';
import { processActivity } from '$lib/stores/process-activity.svelte';
import { closeActFor, type CloseAct } from '$lib/stores/process-close';
import { processDrag } from '$lib/stores/process-drag-live';
import { processSuspension } from '$lib/stores/process-suspension.svelte';
import { isViewProcess } from '$lib/types/desktop';
import type { ActivityState } from '$lib/utils/activity-state';
import { lastOutputLine } from '$lib/utils/live-shelf';
import { handles, neighbor, rects, splitSizesAt, type Direction, type PaneHandle } from '$lib/utils/pane-layout';
import { autoSizeLayout, paneModes, type PaneMode } from '$lib/utils/pane-sizing';
import { processActivityState } from '$lib/utils/process-activity-state';
import type { TerminalView } from './terminal-view.svelte';

export function createPaneSizes(term: TerminalView) {
  // --- Sizes follow focus and state (pane-sizing.ts) ------------------------------------------
  // The stored tree says where each pane is; what it is drawn at is decided here, each render, from
  // the focused pane and every pane's activity state. A split the user dragged is pinned in the
  // tree (persisted with the layout) and keeps its sizes. The panes area's size is a measurement,
  // not state: it is re-read on every mount.
  let panesWidth = $state(0);
  let panesHeight = $state(0);
  const paneArea = $derived(panesWidth > 0 && panesHeight > 0 ? { w: panesWidth, h: panesHeight } : null);

  /**
   * A tile's × when its pane holds panels: the same act as its CLI tab's × (pane-tab-peel closeCliTab) — the
   * panels stay on screen in its place, the command keeps running on the dock. One ×, one meaning.
   */
  function tileCloseAct(tile: string): CloseAct | undefined {
    if (!term.desktopId || !cliCanLeave(tile)) return undefined;
    const base = closeActFor(term.desktopId, tile);
    if (!base) return undefined;
    const keys = panelsOfPane(term.desktopId, tile, term.surfaceOwnersOf(tile, term.splitActive ? tile : 'main'), desktopStore.desktops)
      .map((v) => v.key);
    if (keys.length === 0) return undefined;
    const d = term.desktopId;
    return { ...base, title: `${base.title}. Its panels stay here.`, run: () => { closeCliTab(d, tile, keys); } };
  }

  /** A pane's own header (not a tile's): the same row, from the same accessors (pane-header.ts). */
  function paneHeaderOf(processId: string): PaneHeaderFacts | null {
    const p = term.processById.get(processId);
    if (!p) return null;
    const live = p.type !== 'pty' && !isViewProcess(p) ? term.newestLivePty(processId) : undefined;
    return paneHeaderFacts({
      process: p,
      chat: p.type === 'agent' ? term.overlay?.chatForProcess(processId) : undefined,
      fronted: !!live && !!term.liveSessionOf(live.id),
      state: paneStateOf(processId),
      homeHost: term.homeHost,
      besidePanels: desktopStore.desktops.some((d) => d.processes.some((x) => x.type === 'panel' && x.panelHostProcessId === processId))
    });
  }

  /**
   * A pane's state: the dock card's rule (process-activity-state.ts). A console running a live
   * terminal (claude or htop from the prompt) is what that terminal is doing, as the daemon reads
   * its screen; unknown to the daemon, it is busy.
   */
  function paneStateOf(processId: string): ActivityState | undefined {
    const p = term.processById.get(processId);
    // A web page has no activity of its own: no ring, and never shrunk to a strip as "ready" — a
    // page drawn as a 200px strip showed only its title and address, its own bar parked with it.
    if (!p || p.type === 'browser' || p.type === 'viewer' || p.type === 'panel') return undefined;
    let daemon = processActivity.get(p.daemonProcessId ?? p.id)?.state;
    let executing = desktopStore.isProcessExecuting(processId);
    if (p.type !== 'pty' && !isViewProcess(p)) {
      const live = term.newestLivePty(processId);
      if (live) {
        daemon = processActivity.get(term.liveSessionOf(live.id))?.state;
        executing = !daemon || daemon === 'unknown';
      }
    }
    const slot = p.type === 'agent' ? term.overlay?.chatForProcess(processId) : undefined;
    return processActivityState({
      isAgent: p.type === 'agent',
      chat: slot ? chatActivityState(slot.session, activityClock.now) : null,
      exited: p.state === 'exited',
      interruption: interruptions.forOwner(processId),
      daemon,
      suspended: p.state !== 'exited' && processSuspension.isSuspended(p.daemonProcessId),
      executing
    });
  }

  /**
   * The pane holding focus. A pane whose program asks a question lights its ring only while the
   * user is elsewhere (question-placement.ts): nothing moves them, and once there the alarm is off.
   */
  let paneWithFocus = $state<string | null>(null);
  const paneStates = $derived.by(() => {
    const out = new Map<string, ActivityState>();
    for (const id of term.paneIds) {
      const state = paneStateOf(id);
      if (state) out.set(id, state);
    }
    return out;
  });
  /** Pages and panels keep a live size (pane-sizing): a page's glance shows only its address, a panel's only its name. */
  const livePanes = $derived(new Set(term.paneIds.filter((id) => term.isBrowser(id) || term.isPanel(id))));
  /** Commands beside a panel peeled out of them (pane-tabs): they keep their output, not a strip's "Idle". */
  const besidePanels = $derived(new Set(desktopStore.desktops.flatMap((d) => d.processes)
    .flatMap((p) => (p.type === 'panel' && p.panelHostProcessId ? [p.panelHostProcessId] : []))));
  const sizingFocus = $derived(term.pressFocus ? term.pressFocus.focus : term.foregroundId);
  // Released after the input's whole sequence (pointerup, mouseup, click) has been dispatched: a resize between them
  // would move the click's target just the same.
  const releasePress = () => { term.pressFocus = null; };
  /** The layout as drawn: unpinned splits sized from focus and states. */
  const drawnLayout = $derived(autoSizeLayout(term.paneLayout, { focus: sizingFocus, states: paneStates, area: paneArea, live: livePanes, keep: besidePanels }));
  const paneBoxes = $derived(new Map(rects(drawnLayout).map((r) => [r.id, r])));
  const paneHandles = $derived(handles(drawnLayout));
  /** Live xterm, the daemon's screen as text, or a strip — by the size each pane is drawn at. */
  const paneModeOf = $derived(paneModes(drawnLayout, paneArea, sizingFocus));
  const modeOf = (processId: string): PaneMode => paneModeOf.get(processId) ?? 'live';

  /** What a glance shows: a terminal's daemon screen, else the transcript's or the chat's last line. */
  function glanceOf(processId: string): { screenId?: string; sessionManagerId?: string; fallback: string } {
    const p = term.processById.get(processId);
    if (!p) return { fallback: '' };
    if (p.type === 'agent') return { fallback: term.overlay?.chatForProcess(processId)?.session.lastResponse ?? '' };
    if (p.type === 'browser' || p.type === 'viewer') return { fallback: p.command };
    if (p.type === 'panel') return { fallback: p.name };
    if (p.type === 'pty') return { screenId: p.daemonProcessId, sessionManagerId: p.sessionManagerId, fallback: '' };
    const live = term.newestLivePty(processId);
    if (live) return { screenId: term.liveSessionOf(live.id), sessionManagerId: p.sessionManagerId, fallback: live.command };
    const last = (term.paneLists.get(processId) ?? []).at(-1);
    return { fallback: last ? lastOutputLine(last.outputs) || last.command : '' };
  }

  // --- Drops from a pane drag (process-drag.svelte.ts) -----------------------------------------
  // This desktop's panes as drawn, measured at the moment of the drag (never stored): each layout
  // pane's column, or the whole output for a process shown alone. Covered by an overlay, none.
  $effect(() => {
    const id = term.desktopId;
    if (!id) return;
    return processDrag.registerPanes({
      desktopId: id,
      isPane: (processId) => term.paneIds.includes(processId),
      paneAt: (x, y) => {
        if (term.layerHidden) return null;
        const inside = (r: DOMRect) => r.width > 0 && r.height > 0 && x >= r.left && x < r.right && y >= r.top && y < r.bottom;
        const boxOf = (r: DOMRect) => ({ left: r.left, top: r.top, width: r.width, height: r.height });
        if (term.splitActive) {
          for (const el of term.panesEl?.querySelectorAll<HTMLElement>(':scope > [data-testid="layout-pane"]') ?? []) {
            const r = el.getBoundingClientRect();
            if (inside(r) && el.dataset.processId) return { processId: el.dataset.processId, box: boxOf(r), inLayout: true };
          }
          return null;
        }
        const r = term.outputContainer?.getBoundingClientRect();
        return r && term.foregroundId && inside(r) ? { processId: term.foregroundId, box: boxOf(r), inLayout: false } : null;
      }
    });
  });

  /** A border drag is under way: boxes follow the pointer without animating. */
  let draggingBorder = $state(false);

  /** A drag begins: pin the split at what is on screen, so the drag starts from there. */
  function pinForDrag(id: string, handle: PaneHandle) {
    if (!drawnLayout) return;
    const sizes = splitSizesAt(drawnLayout, handle.path);
    if (sizes) desktopStore.pinPaneSplit(id, handle.path, sizes);
  }

  /** A drag on a pane border: live while it moves, saved once on release. */
  function startBorderDrag(event: PointerEvent, handle: PaneHandle) {
    if (!term.desktopId || !term.panesEl) return;
    event.preventDefault();
    const id = term.desktopId;
    const box = term.panesEl.getBoundingClientRect();
    // Pointer capture keeps the gesture on the handle, so the listeners live and die with it: a
    // cancelled gesture or a desktop switch mid-drag (which destroys the handle) cannot leave
    // window-level listeners resizing the pane on every later mouse move.
    const el = event.currentTarget as HTMLElement;
    el.setPointerCapture?.(event.pointerId);
    pinForDrag(id, handle);
    draggingBorder = true;
    let last = -1;
    const move = (e: PointerEvent) => {
      last = handle.dir === 'h'
        ? ((e.clientX - box.left) / box.width - handle.parent.x) / handle.parent.w
        : ((e.clientY - box.top) / box.height - handle.parent.y) / handle.parent.h;
      desktopStore.dragPaneBorder(id, handle.path, handle.index, last, false);
    };
    const end = () => {
      el.removeEventListener('pointermove', move);
      el.removeEventListener('pointerup', end);
      el.removeEventListener('pointercancel', end);
      el.removeEventListener('lostpointercapture', end);
      draggingBorder = false;
      if (last >= 0) desktopStore.dragPaneBorder(id, handle.path, handle.index, last, true); // persist once
    };
    el.addEventListener('pointermove', move);
    el.addEventListener('pointerup', end);
    el.addEventListener('pointercancel', end);
    el.addEventListener('lostpointercapture', end);
  }

  /** The border's position inside its split, for the keyboard and aria-valuenow. */
  const borderAt = (h: PaneHandle) => (h.dir === 'h' ? (h.x - h.parent.x) / h.parent.w : (h.y - h.parent.y) / h.parent.h);

  function nudgeBorder(e: KeyboardEvent, h: PaneHandle) {
    if (!term.desktopId) return;
    const back = h.dir === 'h' ? 'ArrowLeft' : 'ArrowUp';
    const forward = h.dir === 'h' ? 'ArrowRight' : 'ArrowDown';
    if (e.key !== back && e.key !== forward) return;
    e.preventDefault();
    pinForDrag(term.desktopId, h);
    desktopStore.dragPaneBorder(term.desktopId, h.path, h.index, borderAt(h) + (e.key === back ? -0.05 : 0.05), true);
  }

  /** Double-click on a border: the split follows focus and activity again. */
  function unpinBorder(h: PaneHandle) {
    if (term.desktopId) desktopStore.unpinPaneSplit(term.desktopId, h.path);
  }

  const ARROW_DIRECTION: Record<string, Direction> = { ArrowLeft: 'L', ArrowRight: 'R', ArrowUp: 'U', ArrowDown: 'D' };

  /**
   * Alt+Arrow: the keyboard moves to the pane beside the focused one, by the geometry on screen
   * (the drawn sizes, wrapping at the edges as tmux select-pane does), and lands in that pane's
   * input through the one focus owner (center-focus.svelte.ts). True when it handled the key.
   */
  function movePaneFocus(event: KeyboardEvent): boolean {
    return movePaneFocusToward(event.key);
  }

  /**
   * The same move by arrow key name (`ArrowLeft`…), for the leader's arrows (App.svelte).
   * True when there was a pane that way.
   */
  function movePaneFocusToward(arrowKey: string): boolean {
    if (!term.desktopId || !drawnLayout || !term.foregroundId || drawnLayout.zoomed) return false;
    const direction = ARROW_DIRECTION[arrowKey];
    const next = direction ? neighbor(drawnLayout, term.foregroundId, direction) : null;
    if (!next || next === term.foregroundId) return false;
    term.focusPane(next);
    centerFocus.request(term.desktopId);
    return true;
  }

  /** The test id a pane has: the first two keep the two-way split's names. */
  const paneTestId = (i: number) => (i === 0 ? 'pane-main' : i === 1 ? 'pane-split' : `pane-${i}`);

  return {
    get paneStates() { return paneStates; },
    get besidePanels() { return besidePanels; },
    get paneBoxes() { return paneBoxes; },
    get paneHandles() { return paneHandles; },
    get draggingBorder() { return draggingBorder; },
    get panesWidth() { return panesWidth; },
    set panesWidth(value: number) { panesWidth = value; },
    get panesHeight() { return panesHeight; },
    set panesHeight(value: number) { panesHeight = value; },
    get paneWithFocus() { return paneWithFocus; },
    set paneWithFocus(value: string | null) { paneWithFocus = value; },
    tileCloseAct, paneHeaderOf, releasePress, modeOf, glanceOf, paneTestId,
    startBorderDrag, borderAt, nudgeBorder, unpinBorder, movePaneFocus, movePaneFocusToward
  };
}

export type PaneSizes = ReturnType<typeof createPaneSizes>;
